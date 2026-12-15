using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Il2CppInterop.Common;
using Il2CppInterop.Generator.Utils;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Generator.Passes.SPT;

// SPT addition. Restored methods look just like game methods, so mods need the mark to tell them apart
public static class PassSptUnstrippedMarks
{
    private static readonly List<RestoredMethod> Methods = [];

    public static void Add(MethodDefinition method, MethodDefinition body, RuntimeAssemblyReferences imports)
    {
        Methods.Add(new RestoredMethod(method, body, imports));
    }

    public static void DoPass()
    {
        var throwing = 0;
        foreach (var restored in Methods)
        {
            // A virtual method that throws can still have an override that works
            var throws = !restored.Body.IsVirtual && OnlyThrows(restored.Body);
            if (throws)
                throwing++;

            var module = restored.Imports.Module;
            restored.Method.CustomAttributes.Add(new CustomAttribute(
                (ICustomAttributeType)restored.Imports.UnstrippedAttributector.Value,
                new CustomAttributeSignature(new CustomAttributeArgument(module.Bool(), throws))));
        }

        Logger.Instance.LogInformation("{Count} restored methods marked, {Throwing} of them always throw", Methods.Count, throwing);
        Methods.Clear();
    }

    private static bool OnlyThrows(MethodDefinition method)
    {
        var instructions = method.CilMethodBody!.Instructions;
        return instructions.Count >= 3 && instructions[0].OpCode == CilOpCodes.Ldstr
            && instructions[1].OpCode == CilOpCodes.Newobj && instructions[2].OpCode == CilOpCodes.Throw;
    }

    private sealed record RestoredMethod(MethodDefinition Method, MethodDefinition Body, RuntimeAssemblyReferences Imports);
}
