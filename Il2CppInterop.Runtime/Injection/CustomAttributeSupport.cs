using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Attributes;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection;

/// <summary>
///     Reports the <see cref="Il2CppMirroredAttribute" />s of injected classes to the engine. Unity reads class attributes
///     such as RequireComponent through the il2cpp custom attribute exports, which know nothing of injected classes.
///     Only the engine's pointers to those exports are swapped. <see cref="ReflectedAttributes" /> covers game code
/// </summary>
internal static unsafe class CustomAttributeSupport
{
    private const int FromClassIndex = 0;
    private const int HasAttrIndex = 1;
    private const int GetAttrIndex = 2;
    private const int ConstructIndex = 3;
    private const int ClassHasAttributeIndex = 4;

    private static readonly ConcurrentDictionary<IntPtr, ClassAttributes> s_ByClass = new();
    private static readonly ConcurrentDictionary<IntPtr, ClassAttributes> s_ByHandle = new();
    private static readonly ConcurrentDictionary<Type, bool> s_PendingComponents = new();
    private static readonly IntPtr[] s_Originals = new IntPtr[5];
    private static readonly object s_PatchLock = new();
    private static bool s_PatchAttempted;
    private static bool s_Patched;

    /// <summary>
    ///     Attributes of one injected class and the handle the engine is given for them
    /// </summary>
    private sealed class ClassAttributes(Type type, Il2CppMirroredAttribute[] mirrors) : MirroredAttributes(type.ToString(), mirrors)
    {
        public readonly IntPtr Handle = Marshal.AllocHGlobal(1);
    }

    /// <summary>
    ///     Record the mirrored attributes declared on a newly injected class
    /// </summary>
    /// <param name="type">Managed type that was injected</param>
    /// <param name="classPointer">Its il2cpp class</param>
    internal static void Register(Type type, IntPtr classPointer)
    {
        try
        {
            if (s_PendingComponents.TryRemove(type, out _))
                KeepScriptIfComponent(type);

            var mirrors = MirroredAttributes.Of(type);
            if (mirrors.Length == 0 || !EnsurePatched())
                return;

            var attributes = new ClassAttributes(type, mirrors);
            s_ByHandle[attributes.Handle] = attributes;
            s_ByClass[classPointer] = attributes;

            // A component named by RequireComponent needs a script before the engine looks for it
            foreach (var argument in mirrors.SelectMany(mirror => mirror.ConstructorArguments).OfType<Type>())
            {
                if (!typeof(InteropTypes.Il2CppObjectBase).IsAssignableFrom(argument))
                    continue;
                if (Il2CppClassPointerStore.GetNativeClassPointer(argument) == IntPtr.Zero)
                    s_PendingComponents.TryAdd(argument, true);
                else
                    KeepScriptIfComponent(argument);
            }
        }
        catch (Exception exception)
        {
            Logger.Instance.LogError("Could not register the il2cpp attributes of {Type}: {Exception}", type, exception);
        }
    }

    /// <summary>
    ///     Keep an engine script for an injected component, nothing for il2cpp classes or non components
    /// </summary>
    /// <param name="type">Type named by a mirrored attribute</param>
    private static void KeepScriptIfComponent(Type type)
    {
        var klass = Il2CppClassPointerStore.GetNativeClassPointer(type);
        var component = IL2CPP.GetIl2CppClass("UnityEngine.CoreModule.dll", "UnityEngine", "Component");
        if (klass == IntPtr.Zero || component == IntPtr.Zero || *(IntPtr*)klass != (IntPtr)InjectorHelpers.InjectedImage.ImagePointer
            || !IL2CPP.il2cpp_class_is_subclass_of(klass, component, false))
            return;

        InjectedScriptNames.KeepScript(type);
    }

    /// <summary>
    ///     Point the engine's custom attribute imports at the handlers below, once. The handle one handler gives out must
    ///     never reach an export that reads it as metadata, so the handle based imports are swapped together or not at all
    /// </summary>
    /// <returns>True when the engine now asks the handlers</returns>
    private static bool EnsurePatched()
    {
        lock (s_PatchLock)
        {
            if (s_PatchAttempted)
                return s_Patched;
            s_PatchAttempted = true;

            try
            {
                s_Patched = Patch();
            }
            catch (Exception exception)
            {
                Logger.Instance.LogError("Could not hook the engine's il2cpp attribute imports: {Exception}", exception);
            }

            if (!s_Patched)
                Logger.Instance.LogWarning("Il2cpp attributes on injected classes are not reported to the engine");
            return s_Patched;
        }
    }

    private static bool Patch()
    {
        // The engine frees handles from the handlers too, which is only harmless while the export does nothing
        var free = InjectorHelpers.GetIl2CppExport(nameof(IL2CPP.il2cpp_custom_attrs_free));
        if (*(byte*)free != 0xC3 && *(byte*)free != 0xC2)
        {
            Logger.Instance.LogWarning("il2cpp_custom_attrs_free is not empty in this build");
            return false;
        }

        var targets = new (string Name, IntPtr Handler, bool Required)[]
        {
            (nameof(IL2CPP.il2cpp_custom_attrs_from_class), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&FromClass, true),
            (nameof(IL2CPP.il2cpp_custom_attrs_has_attr), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&HasAttr, true),
            (nameof(IL2CPP.il2cpp_custom_attrs_get_attr), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&GetAttr, true),
            (nameof(IL2CPP.il2cpp_custom_attrs_construct), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&Construct, true),
            ("il2cpp_class_has_attribute", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)&ClassHasAttribute, false),
        };

        var slots = new IntPtr[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            if (EngineImports.TryFindSlot(targets[i].Name, out var slot, out var export))
            {
                slots[i] = slot;
                s_Originals[i] = export;
            }
            else if (targets[i].Required)
            {
                return false;
            }
        }

        for (var i = 0; i < targets.Length; i++)
        {
            if (slots[i] != IntPtr.Zero)
                EngineImports.Swap(targets[i].Name, slots[i], s_Originals[i], targets[i].Handler);
        }

        return true;
    }

    private static IntPtr Forward(int index, IntPtr a0, IntPtr a1, IntPtr a2, IntPtr a3) =>
        ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)s_Originals[index])(a0, a1, a2, a3);

    // The handlers take and forward four register arguments, so an export that grows a parameter keeps receiving it

    [UnmanagedCallersOnly]
    private static IntPtr FromClass(IntPtr klass, IntPtr a1, IntPtr a2, IntPtr a3)
    {
        if (klass != IntPtr.Zero && s_ByClass.TryGetValue(klass, out var attributes))
            return attributes.Handle;
        return Forward(FromClassIndex, klass, a1, a2, a3);
    }

    [UnmanagedCallersOnly]
    private static IntPtr HasAttr(IntPtr handle, IntPtr attributeClass, IntPtr a2, IntPtr a3)
    {
        if (s_ByHandle.TryGetValue(handle, out var attributes))
            return attributes.Find(attributeClass) != IntPtr.Zero ? 1 : 0;
        return Forward(HasAttrIndex, handle, attributeClass, a2, a3);
    }

    [UnmanagedCallersOnly]
    private static IntPtr GetAttr(IntPtr handle, IntPtr attributeClass, IntPtr a2, IntPtr a3)
    {
        if (s_ByHandle.TryGetValue(handle, out var attributes))
            return attributes.Find(attributeClass);
        return Forward(GetAttrIndex, handle, attributeClass, a2, a3);
    }

    [UnmanagedCallersOnly]
    private static IntPtr Construct(IntPtr handle, IntPtr a1, IntPtr a2, IntPtr a3)
    {
        if (s_ByHandle.TryGetValue(handle, out var attributes))
            return attributes.List(IntPtr.Zero);
        return Forward(ConstructIndex, handle, a1, a2, a3);
    }

    [UnmanagedCallersOnly]
    private static IntPtr ClassHasAttribute(IntPtr klass, IntPtr attributeClass, IntPtr a2, IntPtr a3)
    {
        if (klass != IntPtr.Zero && s_ByClass.TryGetValue(klass, out var attributes))
            return attributes.Find(attributeClass) != IntPtr.Zero ? 1 : 0;
        return Forward(ClassHasAttributeIndex, klass, attributeClass, a2, a3);
    }
}
