using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.MethodInfo;

namespace Il2CppInterop.HarmonySupport;

// Hooks a method the game only calls through a vtable by replacing its pointer there. The native body is left alone,
// so the other methods sharing it are not affected.
internal sealed unsafe class VTableDetour : IDetour
{
    private static readonly Lazy<List<IntPtr>> ClassesWithVTable = new(FindClassesWithVTable);

    private readonly INativeMethodInfoStruct _method;

    public VTableDetour(INativeMethodInfoStruct method, Delegate target)
    {
        _method = method;
        Target = method.MethodPointer;
        Detour = Marshal.GetFunctionPointerForDelegate(target);
    }

    public nint Target { get; }

    public nint Detour { get; }

    // Nothing was written over the body, so it can be called as it is
    public nint OriginalTrampoline => Target;

    public static bool CanHook(INativeMethodInfoStruct method)
    {
        var klass = (IntPtr)method.Class;
        if (method.MethodPointer != method.VirtualMethodPointer || IL2CPP.il2cpp_class_is_generic(klass) || IL2CPP.il2cpp_class_is_inflated(klass))
            return false;

        // The instantiations of a generic class can't be listed, one that already has a vtable would be missed
        return !ClassesWithVTable.Value.Any(other => IL2CPP.il2cpp_class_is_generic(other) && !IL2CPP.il2cpp_class_is_abstract(other) &&
                                                     IL2CPP.il2cpp_class_is_subclass_of(other, klass, false));
    }

    public void Apply() => Replace(Detour);

    public void Dispose() => Replace(Target);

    public T GenerateTrampoline<T>() where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(OriginalTrampoline);

    private void Replace(IntPtr pointer)
    {
        // il2cpp fills the vtables of classes it has not set up yet from here
        _method.VirtualMethodPointer = pointer;
        _method.MethodPointer = pointer;

        foreach (var klass in ClassesWithVTable.Value.Concat(RuntimeSpecificsStore.GetInjectedClasses()))
        {
            var native = UnityVersionHandler.Wrap((Il2CppClass*)klass);
            var vTable = native.VTable;
            for (var i = 0; i < native.VTableCount; i++)
            {
                if (vTable[i].method == _method.MethodInfoPointer)
                    vTable[i].methodPtr = pointer;
            }
        }
    }

    private static List<IntPtr> FindClassesWithVTable()
    {
        var classes = new List<IntPtr>();
        foreach (var image in IL2CPP.GetIl2CppImages())
        {
            var count = IL2CPP.il2cpp_image_get_class_count(image);
            for (uint i = 0; i < count; i++)
            {
                var klass = IL2CPP.il2cpp_image_get_class(image, i);
                if (klass != IntPtr.Zero && UnityVersionHandler.Wrap((Il2CppClass*)klass).VTableCount > 0)
                    classes.Add(klass);
            }
        }

        return classes;
    }
}
