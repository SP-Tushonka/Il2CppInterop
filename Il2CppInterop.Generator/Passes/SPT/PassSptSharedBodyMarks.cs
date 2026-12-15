using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Il2CppInterop.Common;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Utils;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Generator.Passes.SPT;

// SPT addition. The game keeps only one copy of identical code, so methods with the same address share it
public static class PassSptSharedBodyMarks
{
    private const int MaxNamedMethods = 4;

    public static void DoPass(RewriteGlobalContext context)
    {
        if (!context.Options.SharedBodyMarks)
            return;

        var methodsByRva = new Dictionary<long, List<MethodRewriteContext>>();
        foreach (var assembly in context.Assemblies)
            foreach (var type in assembly.Types)
                foreach (var method in type.Methods)
                    if (method.Rva != 0)
                    {
                        if (!methodsByRva.TryGetValue(method.Rva, out var list))
                            methodsByRva[method.Rva] = list = [];
                        list.Add(method);
                    }

        var marked = 0;
        foreach (var methods in methodsByRva.Values)
        {
            if (methods.Count < 2)
                continue;

            var names = methods.Take(MaxNamedMethods).Select(PassSptInlineMarks.Describe).ToArray();
            foreach (var method in methods)
                AddAttribute(method, names, methods.Count);
            marked += methods.Count;
        }

        Logger.Instance.LogInformation("{Count} methods marked as sharing their native body", marked);
    }

    private static void AddAttribute(MethodRewriteContext method, string[] names, int count)
    {
        var imports = method.DeclaringType.AssemblyContext.Imports;
        var module = imports.Module;
        method.NewMethod.CustomAttributes.Add(new CustomAttribute(
            (ICustomAttributeType)imports.SharedBodyAttributector.Value,
            new CustomAttributeSignature(
                new CustomAttributeArgument(module.String().MakeSzArrayType(), names.Cast<object?>()),
                new CustomAttributeArgument(module.Int(), count))));
    }
}
