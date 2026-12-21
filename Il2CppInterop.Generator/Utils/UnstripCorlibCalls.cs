using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.Passes;

namespace Il2CppInterop.Generator.Utils;

// Numbers and strings are CLR values in the generated assemblies, so a call on one with an il2cpp argument needs
// either the il2cpp method or converted arguments
internal static class UnstripCorlibCalls
{
    public static bool TakesIl2CppTypes(MethodSignature signature) =>
        signature.ParameterTypes.Append(signature.ReturnType).Any(it => it.FullName.Contains("Il2Cpp"));

    public static CilInstruction? EmitNumberCall(CilInstructionCollection instructions, CilInstruction instruction, IMethodDescriptor method,
        MethodSignature signature, RewriteGlobalContext globalContext, RuntimeAssemblyReferences imports)
    {
        var declarer = Pass80UnstripMethods.ResolveTypeInNewAssembliesRaw(globalContext, method.DeclaringType!.ToTypeSignature(), imports, false);
        if (declarer == null || !declarer.IsValueType || !UnstripTranslator.DeclaresMethod(declarer, method.Name, signature))
            return null;

        var owner = imports.Module.DefaultImporter.ImportTypeSignature(declarer).ToTypeDefOrRef();
        return instructions.Add(instruction.OpCode, imports.Module.DefaultImporter.ImportMethod(new MemberReference(owner, method.Name, signature)));
    }

    public static CilInstruction? EmitClrCall(CilMethodBody body, CilInstruction instruction, IMethodDescriptor method, TypeSignature declarer,
        MethodSignature signature, RuntimeAssemblyReferences imports)
    {
        List<TypeSignature> parameters = [];
        foreach (var parameter in signature.ParameterTypes)
        {
            var clrType = ToClrType(parameter, imports);
            if (clrType == null)
                return null;

            parameters.Add(clrType);
        }

        var returnType = ToClrType(signature.ReturnType, imports);
        if (returnType == null)
            return null;

        var instructions = body.Instructions;
        var start = instructions.Count;
        var firstArray = signature.ParameterTypes.ToList().FindIndex(IsIl2CppArray);
        if (firstArray >= 0)
            ConvertArrays(body, signature, firstArray, imports);

        var clrSignature = signature.HasThis
            ? MethodSignature.CreateInstance(returnType, parameters)
            : MethodSignature.CreateStatic(returnType, parameters);
        instructions.Add(instruction.OpCode, imports.Module.DefaultImporter.ImportMethod(new MemberReference(declarer.ToTypeDefOrRef(), method.Name, clrSignature)));
        if (IsIl2CppArray(signature.ReturnType))
        {
            var fromClr = ReferenceCreator.CreateStaticMethodReference("op_Implicit", imports.Il2CppStringArray, imports.Il2CppStringArray.ToTypeDefOrRef(),
                imports.Module.String().MakeSzArrayType());
            instructions.Add(OpCodes.Call, imports.Module.DefaultImporter.ImportMethod(fromClr));
        }

        return instructions[start];
    }

    private static void ConvertArrays(CilMethodBody body, MethodSignature signature, int firstArray, RuntimeAssemblyReferences imports)
    {
        List<CilLocalVariable> above = [];
        for (var i = signature.ParameterTypes.Count - 1; i > firstArray; i--)
        {
            var local = new CilLocalVariable(signature.ParameterTypes[i]);
            body.LocalVariables.Add(local);
            body.Instructions.Add(OpCodes.Stloc, local);
            above.Insert(0, local);
        }

        AddToClrArray(body.Instructions, signature.ParameterTypes[firstArray], imports);
        foreach (var local in above)
        {
            body.Instructions.Add(OpCodes.Ldloc, local);
            if (IsIl2CppArray(local.VariableType))
                AddToClrArray(body.Instructions, local.VariableType, imports);
        }
    }

    private static void AddToClrArray(CilInstructionCollection instructions, TypeSignature array, RuntimeAssemblyReferences imports)
    {
        var parameter = new GenericParameterSignature(imports.Module, GenericParameterType.Type, 0);
        var owner = imports.Il2CppArrayBase.MakeGenericInstanceType(ElementType(array, imports)).ToTypeDefOrRef();
        var toClr = ReferenceCreator.CreateStaticMethodReference("op_Implicit", parameter.MakeSzArrayType(), owner,
            imports.Il2CppArrayBase.MakeGenericInstanceType(parameter));
        instructions.Add(OpCodes.Call, imports.Module.DefaultImporter.ImportMethod(toClr));
    }

    private static bool IsIl2CppArray(TypeSignature type) =>
        type.FullName.StartsWith("Il2CppInterop.Runtime.InteropTypes.Arrays.");

    private static TypeSignature ElementType(TypeSignature array, RuntimeAssemblyReferences imports) =>
        array is GenericInstanceTypeSignature generic ? generic.TypeArguments[0] : imports.Module.String();

    private static TypeSignature? ToClrType(TypeSignature type, RuntimeAssemblyReferences imports)
    {
        if (IsIl2CppArray(type))
        {
            var element = ElementType(type, imports);
            return element is CorLibTypeSignature ? element.MakeSzArrayType() : null;
        }

        // Both enums have the same values in il2cpp and .NET
        if (type.FullName is "Il2CppSystem.StringComparison" or "Il2CppSystem.StringSplitOptions")
            return new TypeReference(imports.Module, imports.Module.CorLibTypeFactory.CorLibScope, "System", type.Name).ToTypeSignature(true);

        return type.FullName.Contains("Il2Cpp") ? null : type;
    }
}
