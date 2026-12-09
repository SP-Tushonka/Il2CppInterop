using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.HarmonySupport;

// A detour on a shared body also receives the calls of every other method sharing it. Reading their arguments as
// the patched method's types hands il2cpp objects of the wrong class, or no object at all, and kills the process.
// The guard checks the object arguments first and sends calls that do not fit straight to the original code.
internal sealed unsafe class SharedBodyGuard
{
    private static readonly Lock RegistryLock = new();
    private static SharedBodyGuard[] _guards = [];

    private readonly string _method;
    private readonly ConcurrentDictionary<ClassPair, bool> _verdicts = new();

    private SharedBodyGuard(string method, int id, GuardedSlot[] slots)
    {
        _method = method;
        Id = id;
        Slots = slots;
    }

    public int Id { get; }

    public GuardedSlot[] Slots { get; }

    public IntPtr Original { get; set; }

    public string Patches { get; set; }

    // Null when no argument can be checked safely
    public static SharedBodyGuard Create(MethodBase original, IntPtr methodInfo, List<IntPtr> sharers)
    {
        // Only the Windows x64 convention puts each argument in the same register whatever the signature
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return null;

        var layout = SlotLayout(methodInfo);
        if (layout == null)
            return null;

        var candidates = new List<GuardedSlot>();
        for (var index = 0; index < layout.Length; index++)
        {
            if (IsCheckable(layout[index]))
                candidates.Add(new GuardedSlot(index, layout[index]));
        }

        var others = sharers.Where(sharer => sharer != methodInfo).ToList();
        var layouts = new Dictionary<int, IntPtr[]>();

        // The trampoline checks the slots in order and stops at the first mismatch, so a sharer only needs an
        // object in the slots it can reach. Dropping a slot lets more sharers reach the later ones, so repeat.
        var removed = true;
        while (removed && candidates.Count > 0)
        {
            removed = false;
            for (var i = 0; i < others.Count && candidates.Count > 0; i++)
            {
                if (!layouts.TryGetValue(i, out var other))
                    layouts[i] = other = SlotLayout(others[i]);

                foreach (var slot in candidates.ToList())
                {
                    if (other == null || slot.Index >= other.Length || other[slot.Index] == IntPtr.Zero)
                    {
                        candidates.Remove(slot);
                        removed = true;
                    }
                    else if (!CouldPass(slot.Class, other[slot.Index]))
                    {
                        break;
                    }
                }
            }
        }

        if (candidates.Count == 0)
            return null;

        lock (RegistryLock)
        {
            var guard = new SharedBodyGuard(original.FullDescription(), _guards.Length, [.. candidates]);
            Volatile.Write(ref _guards, [.. _guards, guard]);
            return guard;
        }
    }

    // The patch trampoline calls these two, it cannot hold a reference to the guard itself
    public static bool Accepts(int id, IntPtr obj, IntPtr expected) => Volatile.Read(ref _guards)[id].Accept(obj, expected);

    public static IntPtr OriginalOf(int id) => Volatile.Read(ref _guards)[id].Original;

    private bool Accept(IntPtr obj, IntPtr expected)
    {
        // Without the original's trampoline a rejected call has nowhere to go, so it runs the patch as before
        if (obj == IntPtr.Zero || Original == IntPtr.Zero)
            return true;

        var klass = IL2CPP.il2cpp_object_get_class(obj);
        if (klass == expected)
            return true;

        return _verdicts.TryGetValue(new ClassPair(expected, klass), out var accepted) ? accepted : Decide(expected, klass);
    }

    private bool Decide(IntPtr expected, IntPtr klass)
    {
        // This runs ahead of the trampoline's own catch, and an exception escaping it ends the process
        try
        {
            var accepted = IL2CPP.il2cpp_class_is_assignable_from(expected, klass);
            if (_verdicts.TryAdd(new ClassPair(expected, klass), accepted) && !accepted)
            {
                Logger.Instance.LogWarning(
                    "Skipped {Patches} on {Method} for a call that passed {Class} where the method takes {Expected}. Another method sharing the native body made it",
                    Patches, _method, ClassName(klass), ClassName(expected));
            }

            return accepted;
        }
        catch (Exception ex)
        {
            Logger.Instance.LogError(ex, "Checking a call to {Method} failed", _method);
            return true;
        }
    }

    // The class of the object each argument register holds, zero where it holds anything else.
    // Null when a returned struct takes the first register and moves the rest along.
    private static IntPtr[] SlotLayout(IntPtr method)
    {
        if (UsesReturnBuffer(IL2CPP.il2cpp_method_get_return_type(method)))
            return null;

        var count = IL2CPP.il2cpp_method_get_param_count(method);
        var instance = IL2CPP.il2cpp_method_is_instance(method);
        var layout = new IntPtr[count + (instance ? 1 : 0)];
        var index = 0;
        if (instance)
        {
            // A struct method receives a pointer into the struct's data, not an object
            var klass = IL2CPP.il2cpp_method_get_class(method);
            layout[index++] = IL2CPP.il2cpp_class_is_valuetype(klass) ? IntPtr.Zero : klass;
        }

        for (uint i = 0; i < count; i++)
            layout[index++] = ObjectClass(IL2CPP.il2cpp_method_get_param(method, i));

        return layout;
    }

    private static IntPtr ObjectClass(IntPtr type)
    {
        if (type == IntPtr.Zero || IL2CPP.il2cpp_type_is_byref(type))
            return IntPtr.Zero;

        switch ((Il2CppTypeEnum)IL2CPP.il2cpp_type_get_type(type))
        {
            case Il2CppTypeEnum.IL2CPP_TYPE_CLASS:
            case Il2CppTypeEnum.IL2CPP_TYPE_STRING:
            case Il2CppTypeEnum.IL2CPP_TYPE_OBJECT:
            case Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY:
            case Il2CppTypeEnum.IL2CPP_TYPE_ARRAY:
                return IL2CPP.il2cpp_class_from_type(type);
            case Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST:
                var klass = IL2CPP.il2cpp_class_from_type(type);
                return klass != IntPtr.Zero && !IL2CPP.il2cpp_class_is_valuetype(klass) ? klass : IntPtr.Zero;
            default:
                return IntPtr.Zero;
        }
    }

    private static bool UsesReturnBuffer(IntPtr type)
    {
        if (type == IntPtr.Zero || IL2CPP.il2cpp_type_is_byref(type))
            return false;

        var kind = (Il2CppTypeEnum)IL2CPP.il2cpp_type_get_type(type);
        if (kind is not (Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE or Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST))
            return false;

        var klass = IL2CPP.il2cpp_class_from_type(type);
        if (klass == IntPtr.Zero || !IL2CPP.il2cpp_class_is_valuetype(klass))
            return false;

        uint align = 0;
        return IL2CPP.il2cpp_class_value_size(klass, ref align) is not (1 or 2 or 4 or 8);
    }

    // Whether an object declared as one class can turn out to be an instance of the other at runtime
    private static bool CouldPass(IntPtr expected, IntPtr declared) =>
        IL2CPP.il2cpp_class_is_assignable_from(expected, declared) ||
        IL2CPP.il2cpp_class_is_assignable_from(declared, expected) ||
        IL2CPP.il2cpp_class_is_interface(expected) ||
        IL2CPP.il2cpp_class_is_interface(declared);

    // Every object passes as System.Object, and a generic class differs between the instantiations sharing its code
    private static bool IsCheckable(IntPtr klass) =>
        klass != IntPtr.Zero &&
        klass != Il2CppClassPointerStore<Il2CppSystem.Object>.NativeClassPtr &&
        !IL2CPP.il2cpp_class_is_generic(klass) &&
        !IL2CPP.il2cpp_class_is_inflated(klass);

    private static string ClassName(IntPtr klass)
    {
        var ns = IL2CPP.il2cpp_class_get_namespace_(klass);
        var name = IL2CPP.il2cpp_class_get_name_(klass);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private readonly record struct ClassPair(IntPtr Expected, IntPtr Actual);
}

// Index counts this as the first argument
internal readonly record struct GuardedSlot(int Index, IntPtr Class);
