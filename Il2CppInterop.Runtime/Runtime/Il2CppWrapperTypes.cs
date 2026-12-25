using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace Il2CppInterop.Runtime.Runtime;

// Finds the generated wrapper of an il2cpp class by name, so the pool can hand out the most derived wrapper instead
// of one of the static type. Arrays stay with the static type, their wrappers do not derive from Il2CppSystem.Object.
internal static class Il2CppWrapperTypes
{
    private static readonly ConcurrentDictionary<IntPtr, Type?> ourTypes = new();
    private static readonly ConcurrentDictionary<IntPtr, Type?> ourAnyTypes = new();
    private static readonly ConcurrentDictionary<Type, Func<IntPtr, Il2CppObjectBase>> ourInitializers = new();

    // Object backed wrappers only, the pool creates instances of these
    public static Type? Resolve(IntPtr klass)
    {
        return ourTypes.GetOrAdd(klass, static k => IL2CPP.il2cpp_class_is_inflated(k) ? FindInstantiation(k) : FindWrapper(k, true));
    }

    // Any wrapper, blittable structs and enums included, for mapping a type rather than creating an object
    public static Type? ResolveAny(IntPtr klass)
    {
        return ourAnyTypes.GetOrAdd(klass, static k => FindWrapper(k, false));
    }

    public static Il2CppObjectBase Create(Type type, IntPtr pointer)
    {
        return ourInitializers.GetOrAdd(type, static t => MakeInitializer(t))(pointer);
    }

    private static Type? FindInstantiation(IntPtr klass)
    {
        try
        {
            var type = MakeInstantiation(klass);
            if (type == null || type.IsValueType || !typeof(Il2CppObjectBase).IsAssignableFrom(type))
                return null;

            // Reading the pointer runs the wrapper's class constructor. One that fails, or that stands for another
            // class, has to be found here, where the static type can still take its place
            var pointer = typeof(Il2CppClassPointerStore<>).MakeGenericType(type)
                .GetField(nameof(Il2CppClassPointerStore<int>.NativeClassPtr))!.GetValue(null)!;
            return (IntPtr)pointer == klass ? type : null;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe Type? MakeInstantiation(IntPtr klass)
    {
        var il2CppType = UnityVersionHandler.Wrap((Il2CppTypeStruct*)IL2CPP.il2cpp_class_get_type(klass));
        if (il2CppType.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
            return null;

        var definition = FindWrapper(klass, false, true);
        var instance = ((Il2CppGenericClass*)il2CppType.Data)->context.class_inst;
        if (definition == null || definition.GetGenericArguments().Length != instance->type_argc)
            return null;

        var arguments = new Type[instance->type_argc];
        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = FindArgument((IntPtr)instance->type_argv[i]);
            if (argument == null)
                return null;
            arguments[i] = argument;
        }

        return definition.MakeGenericType(arguments);
    }

    // Mirrors the generator's RewriteTypeRef, primitives and strings are the .NET ones in a generic argument
    private static Type? FindArgument(IntPtr il2CppType)
    {
        switch ((Il2CppTypeEnum)IL2CPP.il2cpp_type_get_type(il2CppType))
        {
            case Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN: return typeof(bool);
            case Il2CppTypeEnum.IL2CPP_TYPE_CHAR: return typeof(char);
            case Il2CppTypeEnum.IL2CPP_TYPE_I1: return typeof(sbyte);
            case Il2CppTypeEnum.IL2CPP_TYPE_U1: return typeof(byte);
            case Il2CppTypeEnum.IL2CPP_TYPE_I2: return typeof(short);
            case Il2CppTypeEnum.IL2CPP_TYPE_U2: return typeof(ushort);
            case Il2CppTypeEnum.IL2CPP_TYPE_I4: return typeof(int);
            case Il2CppTypeEnum.IL2CPP_TYPE_U4: return typeof(uint);
            case Il2CppTypeEnum.IL2CPP_TYPE_I8: return typeof(long);
            case Il2CppTypeEnum.IL2CPP_TYPE_U8: return typeof(ulong);
            case Il2CppTypeEnum.IL2CPP_TYPE_R4: return typeof(float);
            case Il2CppTypeEnum.IL2CPP_TYPE_R8: return typeof(double);
            case Il2CppTypeEnum.IL2CPP_TYPE_I: return typeof(IntPtr);
            case Il2CppTypeEnum.IL2CPP_TYPE_U: return typeof(UIntPtr);
            case Il2CppTypeEnum.IL2CPP_TYPE_STRING: return typeof(string);
        }

        var klass = IL2CPP.il2cpp_class_from_type(il2CppType);
        var rank = IL2CPP.il2cpp_class_get_rank(klass);
        if (rank == 0)
            return IL2CPP.il2cpp_class_is_inflated(klass) ? MakeInstantiation(klass) : ResolveAny(klass);
        if (rank != 1)
            return null;

        var element = FindArgument(IL2CPP.il2cpp_class_get_type(IL2CPP.il2cpp_class_get_element_class(klass)));
        if (element == null)
            return null;
        if (element == typeof(string))
            return typeof(Il2CppStringArray);
        return (element.IsValueType ? typeof(Il2CppStructArray<>) : typeof(Il2CppReferenceArray<>)).MakeGenericType(element);
    }

    // An instantiation has the name of its generic definition, which is what comes back for it when asked for
    private static Type? FindWrapper(IntPtr klass, bool objectBackedOnly, bool isInstantiation = false)
    {
        try
        {
            if (IL2CPP.il2cpp_class_is_inflated(klass) != isInstantiation || IL2CPP.il2cpp_class_get_rank(klass) != 0)
                return null;

            var imageName = IL2CPP.il2cpp_image_get_name_(IL2CPP.il2cpp_class_get_image(klass));
            if (imageName == null)
                return null;
            if (imageName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                imageName = imageName.Substring(0, imageName.Length - 4);

            var names = new List<string>();
            var outer = klass;
            for (var declaring = klass; declaring != IntPtr.Zero; declaring = IL2CPP.il2cpp_class_get_declaring_type(declaring))
            {
                names.Add(ValidName(IL2CPP.il2cpp_class_get_name_(declaring) ?? ""));
                outer = declaring;
            }
            names.Reverse();

            var nested = string.Join("+", names);
            var ns = IL2CPP.il2cpp_class_get_namespace_(outer) ?? "";
            var typeNames = ns.Length == 0 ? new[] { nested } : new[] { ns + "." + nested, "Il2Cpp" + ns + "." + nested };

            // System.String is generated as a wrapper class whose methods treat this as a managed string, an instance
            // of it is unusable, so il2cpp strings keep the static type
            if (ns == "System" && nested == "String")
                return objectBackedOnly ? null : typeof(string);

            // The prefixed assembly goes first, .NET itself answers to mscorlib and System and forwards to the real BCL types
            foreach (var assemblyName in new[] { "Il2Cpp" + imageName, imageName })
            {
                var assembly = FindAssembly(assemblyName);
                if (assembly == null)
                    continue;
                foreach (var typeName in typeNames)
                {
                    var type = assembly.GetType(typeName);
                    if (type == null || type.IsGenericTypeDefinition != isInstantiation)
                        continue;
                    if (!objectBackedOnly || (!type.IsValueType && typeof(Il2CppObjectBase).IsAssignableFrom(type)))
                        return type;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    // Every class seen for the first time asks for two names, and a scan of all loaded assemblies or a failed load
    // per class showed up as hitches
    private static readonly ConcurrentDictionary<string, Assembly?> ourAssemblies = new();

    private static Assembly? FindAssembly(string name)
    {
        return ourAssemblies.GetOrAdd(name, static n => LoadAssembly(n));
    }

    private static Assembly? LoadAssembly(string name)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded != null)
            return loaded;
        try
        {
            return Assembly.Load(name);
        }
        catch
        {
            return null;
        }
    }

    // Mirrors the generator's MakeValidInSource
    private static string ValidName(string name)
    {
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (!(char.IsDigit(c) || c is >= 'a' and <= 'z' || c is >= 'A' and <= 'Z' || c == '_' || c == '`'))
                chars[i] = '_';
        }
        var result = new string(chars);
        return result.Length > 0 && char.IsDigit(result[0]) ? "_" + result : result;
    }

    private static Func<IntPtr, Il2CppObjectBase> MakeInitializer(Type type)
    {
        var store = typeof(Il2CppObjectBase.InitializerStore<>).MakeGenericType(type);
        var initializer = store.GetProperty(nameof(Il2CppObjectBase.InitializerStore<Il2CppObjectBase>.Initializer), BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        return (Func<IntPtr, Il2CppObjectBase>)initializer;
    }
}
