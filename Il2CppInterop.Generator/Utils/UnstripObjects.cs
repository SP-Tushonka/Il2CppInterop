using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Collections;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Il2CppInterop.Generator.Extensions;

namespace Il2CppInterop.Generator.Utils;

// Numbers, structs and strings are CLR values in the generated assemblies. Where Unity's code uses one as an object,
// il2cpp needs its own box or string
internal static class UnstripObjects
{
    public static IMethodDescriptor BoxValue(TypeSignature type, TypeSignature il2cppObject, RuntimeAssemblyReferences imports) =>
        Helper("BoxValue", il2cppObject, new GenericParameterSignature(GenericParameterType.Method, 0), type, imports);

    public static IMethodDescriptor UnboxValue(TypeSignature type, RuntimeAssemblyReferences imports) =>
        Helper("UnboxValue", new GenericParameterSignature(GenericParameterType.Method, 0), imports.Il2CppObjectBase, type, imports);

    public static IMethodDescriptor IsInstance(TypeSignature type, RuntimeAssemblyReferences imports) =>
        Helper("IsInstance", imports.Il2CppObjectBase, imports.Il2CppObjectBase, type, imports);

    public static IMethodDescriptor NewArray(TypeSignature elementType, RuntimeAssemblyReferences imports) =>
        Helper("NewArray", imports.Il2CppArrayBase.MakeGenericInstanceType(new GenericParameterSignature(GenericParameterType.Method, 0)),
            imports.Module.Long(), elementType, imports);

    public static IMethodDescriptor ToException(RuntimeAssemblyReferences imports) =>
        imports.Module.DefaultImporter.ImportMethod(ReferenceCreator.CreateStaticMethodReference("ToException",
            imports.Module.ImportCorlibReference("System.Exception"), imports.Il2Cpp.ToTypeDefOrRef(), imports.Module.Object()));

    // Null checks work on a CLR box, and a CLR interface or object method needs one
    public static bool StaysManagedBox(MethodDefinition method, CilInstruction box) =>
        StackUses.Find(method.CilMethodBody!, box).All(use =>
            IsNullCheck(method.CilMethodBody!, use) || IsConstrainedCall(method.CilMethodBody!, use) || IsInterface(ExpectedType(method, use)));

    /// <summary>
    ///     Find the instructions that push a string which Unity's code then uses as an object
    /// </summary>
    /// <param name="method">Method in the Unity assemblies</param>
    /// <returns>The instructions, or null when the same value is also used as a string</returns>
    public static HashSet<CilInstruction>? FindStringsUsedAsObjects(MethodDefinition method)
    {
        HashSet<CilInstruction> found = [];
        var body = method.CilMethodBody!;
        foreach (var instruction in body.Instructions)
        {
            if (!PushesString(body, instruction))
                continue;

            var uses = StackUses.Find(body, instruction).Where(use => !IsNullCheck(body, use)).ToList();
            var asObject = uses.Count(use => ExpectedType(method, use)?.FullName == "System.Object");
            if (asObject == 0)
                continue;
            if (asObject != uses.Count)
                return null;

            found.Add(instruction);
        }

        return found;
    }

    private static MemberReference Reference(string name, TypeSignature returnType, TypeSignature parameter, RuntimeAssemblyReferences imports) =>
        new(imports.Il2Cpp.ToTypeDefOrRef(), name, MethodSignature.CreateStatic(returnType, 1, [parameter]));

    private static IMethodDescriptor Helper(string name, TypeSignature returnType, TypeSignature parameter, TypeSignature type, RuntimeAssemblyReferences imports) =>
        imports.Module.DefaultImporter.ImportMethod(Reference(name, returnType, parameter, imports).MakeGenericInstanceMethod([type]));

    private static bool PushesString(CilMethodBody body, CilInstruction instruction)
    {
        if (instruction.OpCode.Code == CilCode.Ldstr)
            return true;

        var type = instruction.OpCode.Code switch
        {
            CilCode.Newobj => (instruction.Operand as IMethodDescriptor)?.DeclaringType?.ToTypeSignature(),
            CilCode.Ldelem_Ref => UnstripTranslator.FindArrayElementType(body, instruction, 1),
            CilCode.Call or CilCode.Callvirt when instruction.Operand is IMethodDescriptor { Signature: not null } called =>
                called.Signature.ReturnType.InstantiateGenericTypes(GenericContext.FromMethod(called)),
            CilCode.Ldfld or CilCode.Ldsfld when instruction.Operand is IFieldDescriptor { Signature: not null } field =>
                field.Signature.FieldType.InstantiateGenericTypes(GenericContext.FromField(field)),
            _ => UnstripTranslator.ProducedType(instruction),
        };
        return type?.FullName == "System.String";
    }

    private static TypeSignature? ExpectedType(MethodDefinition method, StackUse use)
    {
        var operand = use.Consumer.Operand;
        switch (use.Consumer.OpCode.Code)
        {
            case CilCode.Call or CilCode.Callvirt or CilCode.Newobj when operand is IMethodDescriptor { Signature: not null } called:
                var index = use.Argument - (called.Signature.HasThis && use.Consumer.OpCode.Code != CilCode.Newobj ? 1 : 0);
                return index < 0
                    ? called.DeclaringType?.ToTypeSignature()
                    : called.Signature.ParameterTypes[index].InstantiateGenericTypes(GenericContext.FromMethod(called));
            case CilCode.Stfld when use.Argument == 1 && operand is IFieldDescriptor { Signature: not null } field:
                return field.Signature.FieldType.InstantiateGenericTypes(GenericContext.FromField(field));
            case CilCode.Stsfld:
                return (operand as IFieldDescriptor)?.Signature?.FieldType;
            case CilCode.Stloc:
                return (operand as CilLocalVariable)?.VariableType;
            case CilCode.Starg:
                return (operand as Parameter)?.ParameterType;
            case CilCode.Stelem when use.Argument == 2:
                return (operand as ITypeDefOrRef)?.ToTypeSignature();
            case CilCode.Stelem_Ref when use.Argument == 2:
                return UnstripTranslator.FindArrayElementType(method.CilMethodBody!, use.Consumer, 2);
            case CilCode.Ret:
                return method.Signature!.ReturnType;
            default:
                return null;
        }
    }

    private static bool IsNullCheck(CilMethodBody body, StackUse use) => use.Consumer.OpCode.Code switch
    {
        CilCode.Brtrue or CilCode.Brfalse or CilCode.Pop => true,
        CilCode.Ceq or CilCode.Cgt_Un => use.Argument == 0 && Previous(body, use.Consumer)?.OpCode.Code == CilCode.Ldnull,
        _ => false,
    };

    private static bool IsConstrainedCall(CilMethodBody body, StackUse use) =>
        use.Argument > 0 && Previous(body, use.Consumer) is { OpCode.Code: CilCode.Constrained, Operand: ITypeDefOrRef type } &&
        type.ToTypeSignature().IsValueType;

    private static bool IsInterface(TypeSignature? type) => type?.Resolve() is { IsInterface: true };

    private static CilInstruction? Previous(CilMethodBody body, CilInstruction instruction)
    {
        var index = body.Instructions.IndexOf(instruction);
        return index > 0 ? body.Instructions[index - 1] : null;
    }
}
