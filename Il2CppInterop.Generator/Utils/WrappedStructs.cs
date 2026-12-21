using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Il2CppInterop.Generator.Extensions;

namespace Il2CppInterop.Generator.Utils;

// A struct holding references is generated as a class over an il2cpp box. Rebuilt code has to load that object
// wherever Unity's code takes the struct's address to reach one of its members
internal static class WrappedStructs
{
    public static bool IsWrappedStruct(this TypeSignature? type) =>
        type is TypeDefOrRefSignature or GenericInstanceTypeSignature && !type.IsValueType &&
        type.Resolve()?.BaseType?.FullName == "Il2CppSystem.ValueType";

    public static bool IsWrappedStructReference(this TypeSignature? type)
    {
        while (type is CustomModifierTypeSignature modified)
            type = modified.BaseType;

        return type is ByReferenceTypeSignature reference && reference.BaseType.IsWrappedStruct();
    }

    // The engine reads a struct as raw data. The wrapper objects a restored struct holds mean nothing to it
    public static bool HoldsObjects(this TypeSignature type)
    {
        if (type is ByReferenceTypeSignature reference)
            return reference.BaseType.HoldsObjects();

        if (type is not (TypeDefOrRefSignature or GenericInstanceTypeSignature) || !type.IsValueType)
            return false;

        return type.Resolve()?.Fields.Any(it => !it.IsStatic &&
            it.Signature!.FieldType is not (PointerTypeSignature or FunctionPointerTypeSignature or GenericParameterSignature) &&
            (!it.Signature.FieldType.IsValueType || it.Signature.FieldType.HoldsObjects())) == true;
    }

    public static CilInstruction AddDefaultStruct(this CilInstructionCollection instructions, TypeSignature type, RuntimeAssemblyReferences imports) =>
        instructions.Add(OpCodes.Newobj, imports.Module.DefaultImporter.ImportMethod(
            ReferenceCreator.CreateInstanceMethodReference(".ctor", imports.Module.Void(), type.ToTypeDefOrRef())));

    public static bool TryGetAddressUse(CilMethodBody body, CilInstruction producer, out AddressUse use)
    {
        use = AddressUse.Address;
        var uses = StackUses.Find(body, producer);
        var members = uses.Count(it => IsMemberAccess(body, it));
        if (members == 0)
            return true;

        use = AddressUse.Object;
        return members == uses.Count;
    }

    // Unity's compiler leaves out the initialization when every field is assigned, and an out argument needs none
    public static bool IsReadBeforeAssignment(CilMethodBody body, CilLocalVariable variable)
    {
        var first = body.Instructions.FirstOrDefault(it => it.Operand == variable);
        if (first == null || first.OpCode.Code == CilCode.Stloc)
            return false;

        return first.OpCode.Code != CilCode.Ldloca || !IsAssignedThrough(body, first);
    }

    public static bool IsAssignedThrough(CilMethodBody body, CilInstruction producer) =>
        StackUses.Find(body, producer).Any(it => it.Argument == 0 &&
            (it.Consumer.OpCode.Code is CilCode.Initobj or CilCode.Stobj ||
             (it.Consumer.OpCode.Code == CilCode.Call && it.Consumer.Operand is IMethodDescriptor { Name.Value: ".ctor" })));

    public static bool IsUsableInConstructor(CilMethodBody body, CilInstruction producer) =>
        StackUses.Find(body, producer).All(it => IsMemberAccess(body, it) || (it.Argument == 0 &&
            (it.Consumer.OpCode.Code == CilCode.Initobj || (it.Consumer.OpCode.Code == CilCode.Call && it.Consumer.Operand is IMethodDescriptor { Name.Value: ".ctor" }))));

    public static bool IsStruct(this TypeSignature type) => type.IsValueType || type.IsWrappedStruct();

    public static bool IsOnlyRead(CilMethodBody body, CilInstruction producer, IFieldDescriptor field) =>
        field.Resolve() is { IsInitOnly: true } ||
        StackUses.Find(body, producer).All(it => it.Argument == 0 && it.Consumer.OpCode.Code switch
        {
            CilCode.Ldfld or CilCode.Ldobj or (>= CilCode.Ldind_I1 and <= CilCode.Ldind_Ref) => true,
            CilCode.Call or CilCode.Callvirt => it.Consumer.Operand is IMethodDescriptor { Signature.HasThis: true } method && method.Name?.Value.StartsWith("get_") == true,
            _ => false
        });

    private static bool IsMemberAccess(CilMethodBody body, StackUse use)
    {
        if (use.Argument != 0)
            return false;

        switch (use.Consumer.OpCode.Code)
        {
            case CilCode.Ldfld or CilCode.Ldflda or CilCode.Stfld:
                return true;
            case CilCode.Call or CilCode.Callvirt:
                var index = body.Instructions.IndexOf(use.Consumer);
                return use.Consumer.Operand is IMethodDescriptor { Signature.HasThis: true } method && method.Name != ".ctor" &&
                       (index == 0 || body.Instructions[index - 1].OpCode.Code != CilCode.Constrained);
            default:
                return false;
        }
    }
}

internal enum AddressUse
{
    Address,
    Object
}
