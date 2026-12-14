using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Iced.Intel;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;
using static Iced.Intel.AssemblerRegisters;

namespace Il2CppInterop.Runtime.Injection;

// Game code asks il2cpp reflection for attributes. It builds them from the game's metadata, which has no entry for
// injected classes and fields
internal static unsafe class ReflectedAttributes
{
    private const uint MemCommitReserve = 0x3000;
    private const uint PageExecuteReadWrite = 0x40;

    private static readonly ConcurrentDictionary<IntPtr, MirroredAttributes> s_ByMember = new();
    private static readonly List<Delegate> s_KeptAlive = new();
    private static readonly object s_PatchLock = new();
    private static bool s_PatchAttempted;
    private static bool s_Patched;
    private static IntPtr s_FieldInfoClass;
    private static IntPtr s_TypeClass;
    private static IntPtr s_RetrieveUsage;
    private static uint s_FieldHandleOffset;
    private static uint s_InheritedOffset;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ReflectionCall(IntPtr provider, IntPtr attributeType, IntPtr inherit, IntPtr method);

    internal static void Register(Type type, IntPtr classPointer, FieldInfo[] fields, IntPtr il2CppFields)
    {
        try
        {
            Register(type, type.ToString(), classPointer);
            for (var i = 0; i < fields.Length; i++)
                Register(fields[i], $"{type}.{fields[i].Name}", il2CppFields + i * UnityVersionHandler.FieldInfoSize());
        }
        catch (Exception exception)
        {
            Logger.Instance.LogError("Could not register the il2cpp attributes of {Type}: {Exception}", type, exception);
        }
    }

    private static void Register(MemberInfo member, string owner, IntPtr pointer)
    {
        var mirrors = MirroredAttributes.Of(member);
        if (mirrors.Length > 0 && EnsurePatched())
            s_ByMember[pointer] = new MirroredAttributes(owner, mirrors);
    }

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
                Logger.Instance.LogError("Could not hook il2cpp reflection: {Exception}", exception);
            }

            if (!s_Patched)
                Logger.Instance.LogWarning("Il2cpp attributes on injected classes and fields are not reported to game code");
            return s_Patched;
        }
    }

    private static bool Patch()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return false;

        s_FieldInfoClass = IL2CPP.GetIl2CppClass("mscorlib.dll", "System.Reflection", "RuntimeFieldInfo");
        s_TypeClass = IL2CPP.GetIl2CppClass("mscorlib.dll", "System", "RuntimeType");
        var attributes = IL2CPP.GetIl2CppClass("mscorlib.dll", "System", "MonoCustomAttrs");
        var usage = IL2CPP.GetIl2CppClass("mscorlib.dll", "System", "AttributeUsageAttribute");
        if (s_FieldInfoClass == IntPtr.Zero || s_TypeClass == IntPtr.Zero || attributes == IntPtr.Zero || usage == IntPtr.Zero)
            return false;

        // The internal calls these two make are inlined into them, so hooking those would never run
        var getCustomAttributes = IL2CPP.il2cpp_class_get_method_from_name(attributes, "GetCustomAttributesBase", 3);
        var isDefined = IL2CPP.il2cpp_class_get_method_from_name(attributes, "IsDefined", 3);
        s_RetrieveUsage = IL2CPP.il2cpp_class_get_method_from_name(attributes, "RetrieveAttributeUsage", 1);
        var fieldHandle = IL2CPP.il2cpp_class_get_field_from_name(s_FieldInfoClass, "fhandle");
        var inherited = IL2CPP.il2cpp_class_get_field_from_name(usage, "_inherited");
        if (getCustomAttributes == IntPtr.Zero || isDefined == IntPtr.Zero || s_RetrieveUsage == IntPtr.Zero || fieldHandle == IntPtr.Zero || inherited == IntPtr.Zero)
            return false;

        s_FieldHandleOffset = IL2CPP.il2cpp_field_get_offset(fieldHandle);
        s_InheritedOffset = IL2CPP.il2cpp_field_get_offset(inherited);
        Hook(*(IntPtr*)getCustomAttributes, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr>)&GetCustomAttributes);
        Hook(*(IntPtr*)isDefined, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr>)&IsDefined);
        return true;
    }

    // An il2cpp exception crashes the game when it passes through a managed frame. The stub asks the handler first and
    // then jumps to the original itself, so no managed frame is left when the original throws
    private static void Hook(IntPtr target, IntPtr handler)
    {
        var memory = VirtualAlloc(IntPtr.Zero, 4096, MemCommitReserve, PageExecuteReadWrite);
        if (memory == IntPtr.Zero)
            throw new OutOfMemoryException("No memory for the reflection stub");

        var code = memory + 16;
        var a = new Assembler(64);
        var answered = a.CreateLabel();
        a.push(rcx);
        a.push(rdx);
        a.push(r8);
        a.push(r9);
        a.sub(rsp, 0x28);
        a.mov(rax, (ulong)handler);
        a.call(rax);
        a.add(rsp, 0x28);
        a.pop(r9);
        a.pop(r8);
        a.pop(rdx);
        a.pop(rcx);
        a.test(rax, rax);
        a.jne(answered);
        a.mov(rax, (ulong)memory);
        a.jmp(__qword_ptr[rax]);
        a.Label(ref answered);
        a.ret();

        using var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), (ulong)code);
        Marshal.Copy(stream.ToArray(), 0, code, (int)stream.Length);

        var stub = Marshal.GetDelegateForFunctionPointer<ReflectionCall>(code);
        var detour = Il2CppInteropRuntime.Instance.DetourProvider.Create(target, stub);
        s_KeptAlive.Add(stub);
        s_KeptAlive.Add(detour.GenerateTrampoline<ReflectionCall>());
        *(IntPtr*)memory = detour.OriginalTrampoline;
        detour.Apply();
    }

    [UnmanagedCallersOnly]
    private static IntPtr GetCustomAttributes(IntPtr provider, IntPtr attributeType)
    {
        if (!s_ByMember.TryGetValue(MemberOf(provider, out _), out var attributes))
            return IntPtr.Zero;
        return attributes.List(attributeType == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_from_system_type(attributeType));
    }

    [UnmanagedCallersOnly]
    private static IntPtr IsDefined(IntPtr provider, IntPtr attributeType, IntPtr inherit)
    {
        var member = MemberOf(provider, out var isClass);
        if (member == IntPtr.Zero || attributeType == IntPtr.Zero)
            return IntPtr.Zero;

        var attributeClass = IL2CPP.il2cpp_class_from_system_type(attributeType);
        if (Declares(member, attributeClass))
            return 1;
        if (!isClass || (byte)inherit == 0)
            return IntPtr.Zero;

        // The original walks the base classes without calling itself, so it would miss attributes of injected ones
        for (var klass = IL2CPP.il2cpp_class_get_parent(member); klass != IntPtr.Zero; klass = IL2CPP.il2cpp_class_get_parent(klass))
        {
            if (Declares(klass, attributeClass))
                return IsInherited(attributeType) ? 1 : 0;
        }

        return IntPtr.Zero;
    }

    private static bool Declares(IntPtr member, IntPtr attributeClass) =>
        s_ByMember.TryGetValue(member, out var attributes) && attributes.Find(attributeClass) != IntPtr.Zero;

    private static bool IsInherited(IntPtr attributeType)
    {
        var arguments = stackalloc void*[] { (void*)attributeType };
        var exception = IntPtr.Zero;
        var usage = IL2CPP.il2cpp_runtime_invoke(s_RetrieveUsage, IntPtr.Zero, arguments, ref exception);
        return usage == IntPtr.Zero || *(byte*)(usage + (int)s_InheritedOffset) != 0;
    }

    private static IntPtr MemberOf(IntPtr provider, out bool isClass)
    {
        isClass = false;
        if (provider == IntPtr.Zero)
            return IntPtr.Zero;

        var providerClass = IL2CPP.il2cpp_object_get_class(provider);
        if (providerClass == s_FieldInfoClass)
            return *(IntPtr*)(provider + (int)s_FieldHandleOffset);

        isClass = providerClass == s_TypeClass;
        return isClass ? IL2CPP.il2cpp_class_from_system_type(provider) : IntPtr.Zero;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint allocationType, uint protect);
}
