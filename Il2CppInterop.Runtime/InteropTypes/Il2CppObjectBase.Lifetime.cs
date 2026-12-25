using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Runtime;

namespace Il2CppInterop.Runtime.InteropTypes;

public partial class Il2CppObjectBase
{
    private static readonly object ourLifetimeLock = new();
    private static readonly ConcurrentDictionary<IntPtr, bool> ourLeavableClasses = new();

    private Lifetime myLifetime;

    /// <summary>
    ///     Which side keeps the pair of an injected object and its managed half alive. Neither garbage collector sees
    ///     the other's references, so two strong handles would never let go of the pair. The il2cpp object holds the
    ///     managed one first. il2cpp's finalizer tells when the game stopped using it, only then the managed half takes
    ///     over, until its pointer is asked for and can reach the game again
    /// </summary>
    private enum Lifetime : byte
    {
        /// <summary>No object yet, or finalized</summary>
        None,

        /// <summary>The pointer can be handed out. Every ordinary wrapper stays here</summary>
        Open,

        /// <summary>
        ///     il2cpp found an injected object unreachable once. A pointer handed out just before that may have reached
        ///     the game since, so it takes a second time without anyone asking for the pointer
        /// </summary>
        Unclaimed,

        /// <summary>Only managed code can still hold an injected object, its managed half holds the il2cpp object</summary>
        Kept,
    }

    /// <summary>
    ///     Let the il2cpp half of an injected object decide how long both live, once it holds its managed half
    /// </summary>
    internal void LeaveToGame()
    {
        // Without the finalizer nothing would tell when the object goes, so the strong handle stays then
        if (myGcHandle == 0 || !ourLeavableClasses.GetOrAdd(ObjectClass, static klass => CanLeave(klass)) || !Finalization.TryRegister(myPointer))
            return;

        IL2CPP.il2cpp_gchandle_free(myGcHandle);
        myGcHandle = 0;
    }

    /// <summary>
    ///     il2cpp finalizes everything an unreachable object references along with it. A class with reference fields
    ///     could lose an AnimationCurve or a GUIStyle that way while only managed code still uses the object, so those
    ///     keep the strong handle. The engine holds a component until it is destroyed
    /// </summary>
    private static bool CanLeave(IntPtr klass)
    {
        if (!IL2CPP.il2cpp_class_has_references(klass))
            return true;

        var component = IL2CPP.GetIl2CppClass("UnityEngine.CoreModule.dll", "UnityEngine", "Component");
        return component != IntPtr.Zero && IL2CPP.il2cpp_class_is_subclass_of(klass, component, false);
    }

    /// <summary>
    ///     Answer il2cpp's finalizer for an injected object this is the managed half of
    /// </summary>
    /// <param name="pointer">Object that is unreachable in il2cpp</param>
    /// <returns>True when the pair stays alive for now, false when the managed handle can be freed</returns>
    internal bool TryOutliveGame(IntPtr pointer)
    {
        lock (ourLifetimeLock)
        {
            // A MemberwiseClone copies the handle of the original, which still needs it
            if (pointer != myPointer)
                return true;
            if (myGcHandle != 0)
                return false;

            if (myLifetime == Lifetime.Open && Finalization.TryRegister(pointer))
            {
                myLifetime = Lifetime.Unclaimed;
                return true;
            }

            myGcHandle = IL2CPP.il2cpp_gchandle_new(pointer, false);
            ReplaceManagedHandle(GCHandleType.Weak);
            myLifetime = Lifetime.Kept;
            return true;
        }
    }

    private IntPtr ReopenPointer()
    {
        lock (ourLifetimeLock)
        {
            if (myLifetime == Lifetime.None)
                throw new ObjectCollectedException("Object was garbage collected in IL2CPP domain");

            var pointer = myPointer;
            if (myLifetime == Lifetime.Kept)
            {
                ReplaceManagedHandle(GCHandleType.Normal);
                LeaveToGame();
            }

            myLifetime = Lifetime.Open;
            return pointer;
        }
    }

    private unsafe void ReplaceManagedHandle(GCHandleType type)
    {
        var data = ClassInjectorBase.GetInjectedData(myPointer);
        var previous = GCHandle.FromIntPtr(data->managedGcHandle);
        data->managedGcHandle = GCHandle.ToIntPtr(GCHandle.Alloc(this, type));
        previous.Free();
    }

    ~Il2CppObjectBase()
    {
        if (myLifetime == Lifetime.None)
            return;

        // Another finalizer asked for the pointer first, so the game holds this object again
        if (myGcHandle == 0)
        {
            GC.ReRegisterForFinalize(this);
            return;
        }

        if (myLifetime == Lifetime.Kept)
            FreeManagedHandle();

        myLifetime = Lifetime.None;
        IL2CPP.il2cpp_gchandle_free(myGcHandle);

        if (poolEntry == null) return;
        Il2CppObjectPool.Remove(myPointer, poolEntry);
    }

    private unsafe void FreeManagedHandle()
    {
        var data = ClassInjectorBase.GetInjectedData(myPointer);
        GCHandle.FromIntPtr(data->managedGcHandle).Free();
        data->managedGcHandle = IntPtr.Zero;
    }

    private static unsafe class Finalization
    {
        private static readonly IntPtr ourRegister = FindRegister();

        private static IntPtr FindRegister()
        {
            var klass = IL2CPP.GetIl2CppClass("mscorlib.dll", "System", "GC");
            return klass == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_method_from_name(klass, "ReRegisterForFinalize", 1);
        }

        /// <summary>
        ///     Have il2cpp finalize an object the next time it is unreachable
        /// </summary>
        /// <returns>False when the game was built without the method for it</returns>
        public static bool TryRegister(IntPtr pointer)
        {
            if (ourRegister == IntPtr.Zero)
                return false;

            var arguments = stackalloc void*[1];
            arguments[0] = (void*)pointer;
            var exception = IntPtr.Zero;
            IL2CPP.il2cpp_runtime_invoke(ourRegister, IntPtr.Zero, arguments, ref exception);
            return exception == IntPtr.Zero;
        }
    }
}
