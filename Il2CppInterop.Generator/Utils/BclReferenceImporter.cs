using System.Collections.Concurrent;
using System.Reflection;
using AsmResolver;
using AsmResolver.DotNet;

namespace Il2CppInterop.Generator.Utils;

internal sealed class InteropModuleDefinition : ModuleDefinition
{
    public InteropModuleDefinition(Utf8String? name) : base(name)
    {
    }

    public InteropModuleDefinition(Utf8String? name, AssemblyReference corLib) : base(name, corLib)
    {
    }

    protected override ReferenceImporter GetDefaultImporter() => new BclReferenceImporter(this);
}

// Unity libraries reference BCL types through netstandard, which Pass90 rewrites to System.Runtime.
// Types System.Runtime does not forward (HttpMessageHandler) go to the host assembly or public facade holding them.
internal sealed class BclReferenceImporter(ModuleDefinition module) : ReferenceImporter(module)
{
    private static readonly ConcurrentDictionary<string, AssemblyName?> Retargets = new();

    protected override ITypeDefOrRef ImportType(TypeReference type)
    {
        if (type.IsImportedInModule(TargetModule) || type.Scope is not AssemblyReference scope || !IsUnityCorlib(scope))
            return base.ImportType(type);

        var target = Retargets.GetOrAdd(type.FullName, fullName => FindAssembly(fullName, scope.Name!));
        if (target == null)
            return base.ImportType(type);

        var reference = new AssemblyReference(target.Name, CorlibReferences.TargetCorlib.Version, false, target.GetPublicKeyToken());
        return new TypeReference(TargetModule, ImportAssembly(reference), type.Namespace, type.Name);
    }

    public static bool HasAbstractMembers(ITypeDefOrRef? type)
    {
        if (type is not TypeReference reference || reference.Scope is not AssemblyReference scope)
            return false;

        // Generated assemblies carry the Il2Cpp prefix, so a System scope is always a BCL assembly
        var name = scope.Name?.Value;
        if (name == null || !(IsUnityCorlib(scope) || name.StartsWith("System")))
            return false;

        var hostType = LoadAssembly(name)?.GetType(reference.FullName);
        return hostType != null && hostType.IsAbstract &&
               hostType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(method => method.IsAbstract);
    }

    private static AssemblyName? FindAssembly(string fullName, string scope)
    {
        var type = LoadAssembly(scope)?.GetType(fullName);
        if (type == null || LoadAssembly("System.Runtime")?.GetType(fullName) != null)
            return null;

        var implementation = type.Assembly.GetName();
        if (!implementation.Name!.StartsWith("System.Private."))
            return implementation;

        // Try System.Collections.Generic.Dictionary`2, System.Collections.Generic, System.Collections
        for (var candidate = fullName; candidate.IndexOf('.') > 0; candidate = candidate.Substring(0, candidate.LastIndexOf('.')))
        {
            var facade = LoadAssembly(candidate);
            if (facade?.GetType(fullName) == type)
                return facade.GetName();
        }

        return implementation.Name == "System.Private.CoreLib" ? null : implementation;
    }

    private static bool IsUnityCorlib(AssemblyReference scope) => scope.Name?.Value is "netstandard" or "mscorlib";

    private static Assembly? LoadAssembly(string name)
    {
        try
        {
            return Assembly.Load(name);
        }
        catch
        {
            return null;
        }
    }
}
