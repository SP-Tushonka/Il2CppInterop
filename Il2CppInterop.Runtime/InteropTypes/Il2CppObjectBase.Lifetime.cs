using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Runtime;

namespace Il2CppInterop.Runtime.InteropTypes;

public partial class Il2CppObjectBase
{
    private static readonly object ourLifetimeLock = new();
    private static readonly ConcurrentDictionary<IntPtr, bool> ourLeavableClasses = new();
    private static readonly ConcurrentQueue<Il2CppObjectBase> ourReclaimed = new();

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

        /// <summary>
        ///     il2cpp found an injected object unreachable once. A pointer handed out just before that may have reached
        ///     the game since, so it takes a second time without anyone asking for the pointer
        /// </summary>
        Unclaimed,

        /// <summary>Only managed code can still hold an injected object, its managed half holds the il2cpp object</summary>
        Kept,

        /// <summary>The pointer can be handed out. Every ordinary wrapper stays here</summary>
        Open,

        /// <summary>The pointer of a kept object was asked for. Both halves hold each other until <see cref="LeaveReclaimed"/></summary>
        Reclaimed,
    }

    /// <summary>
    ///     Let the il2cpp half of an injected object decide how long both live, once it holds its managed half
    /// </summary>
    internal void LeaveToGame()
    {
        // Without the finalizer nothing would tell when the object goes, so the strong handle stays then
        if (myGcHandle == 0 || !ourLeavableClasses.GetOrAdd(ObjectClass, static klass => CanLeave(klass)) || !Finalization.TryRegister(myPointer))
            return;

        // The finalizer can run as soon as the handle is gone and has to find the object without one
        var handle = myGcHandle;
        myGcHandle = 0;
        myLifetime = Lifetime.Open;
        IL2CPP.il2cpp_gchandle_free(handle);
    }

    /// <summary>
    ///     Leave the objects to the game whose pointer was asked for since the last call. Needs a thread il2cpp knows
    /// </summary>
    internal static void LeaveReclaimed()
    {
        while (ourReclaimed.TryDequeue(out var reclaimed))
            reclaimed.LeaveToGame();
    }

    /// <summary>
    ///     il2cpp finalizes everything an unreachable object references along with it. Managed code can still use an
    ///     object after that, so a class that references anything keeps the strong handle. Other game classes can also
    ///     copy themselves or switch off their finalizer, so only classes built directly on these three let go
    /// </summary>
    private static bool CanLeave(IntPtr klass)
    {
        for (; RuntimeSpecificsStore.IsInjected(klass); klass = IL2CPP.il2cpp_class_get_parent(klass))
        {
            if (DeclaresReference(klass))
                return false;
        }

        // The only reference MonoBehaviour has is the token source of destroyCancellationToken
        return klass == Il2CppClassPointerStore<Il2CppSystem.Object>.NativeClassPtr
               || klass == IL2CPP.GetIl2CppClass("UnityEngine.CoreModule.dll", "UnityEngine", "MonoBehaviour")
               || klass == IL2CPP.GetIl2CppClass("UnityEngine.CoreModule.dll", "UnityEngine", "ScriptableObject");
    }

    private static bool DeclaresReference(IntPtr klass)
    {
        const int fieldAttributeStatic = 0x10;

        var iterator = IntPtr.Zero;
        for (var field = IL2CPP.il2cpp_class_get_fields(klass, ref iterator); field != IntPtr.Zero; field = IL2CPP.il2cpp_class_get_fields(klass, ref iterator))
        {
            if ((IL2CPP.il2cpp_field_get_flags(field) & fieldAttributeStatic) != 0)
                continue;

            var type = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(field));
            if (!IL2CPP.il2cpp_class_is_valuetype(type) || IL2CPP.il2cpp_class_has_references(type))
                return true;
        }

        return false;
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

            if (myLifetime == Lifetime.Open)
            {
                myLifetime = Lifetime.Unclaimed;
            }
            else
            {
                myGcHandle = IL2CPP.il2cpp_gchandle_new(pointer, false);
                ReplaceManagedHandle(GCHandleType.Weak);
                myLifetime = Lifetime.Kept;
                return true;
            }
        }

        // Runs game code, so it must not hold the lock
        Finalization.TryRegister(pointer);
        return true;
    }

    private IntPtr ReopenPointer()
    {
        lock (ourLifetimeLock)
        {
            if (myLifetime == Lifetime.None)
                throw new ObjectCollectedException("Object was garbage collected in IL2CPP domain");

            if (myLifetime == Lifetime.Kept)
            {
                // il2cpp may not know this thread, so nothing here can call into the game
                ReplaceManagedHandle(GCHandleType.Normal);
                myLifetime = Lifetime.Reclaimed;
                ourReclaimed.Enqueue(this);
            }
            else if (myLifetime == Lifetime.Unclaimed)
            {
                myLifetime = Lifetime.Open;
            }

            return myPointer;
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
        if (myGcHandle == 0 || myLifetime == Lifetime.Reclaimed)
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
