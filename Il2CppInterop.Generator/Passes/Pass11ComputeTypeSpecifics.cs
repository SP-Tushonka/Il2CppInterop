using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;

namespace Il2CppInterop.Generator.Passes;

public static class Pass11ComputeTypeSpecifics
{
    public static void DoPass(RewriteGlobalContext context)
    {
        foreach (var assemblyContext in context.Assemblies)
            foreach (var typeContext in assemblyContext.Types)
                ComputeSpecifics(typeContext);
    }

    private static void ComputeSpecifics(TypeRewriteContext typeContext)
    {
        if (typeContext.ComputedTypeSpecifics != TypeRewriteContext.TypeSpecifics.NotComputed) return;
        typeContext.ComputedTypeSpecifics = TypeRewriteContext.TypeSpecifics.Computing;

        foreach (var originalField in typeContext.OriginalType.Fields)
        {
            // Sometimes il2cpp metadata has invalid field offsets for some reason (https://github.com/SamboyCoding/Cpp2IL/issues/167)
            if (originalField.ExtractFieldOffset() >= 0x8000000)
            {
                typeContext.ComputedTypeSpecifics = TypeRewriteContext.TypeSpecifics.NonBlittableStruct;
                return;
            }

            if (originalField.IsStatic) continue;

            var fieldType = originalField.Signature!.FieldType;
            if (fieldType.IsPrimitive() || fieldType is PointerTypeSignature)
            {
                typeContext.HasOwnMarshalledSize |= fieldType.ElementType is ElementType.Boolean or ElementType.Char;
                continue;
            }

            if (fieldType.FullName == "System.String" || fieldType.FullName == "System.Object"
                || fieldType is ArrayBaseTypeSignature or ByReferenceTypeSignature or GenericParameterSignature or GenericInstanceTypeSignature)
            {
                typeContext.ComputedTypeSpecifics = TypeRewriteContext.TypeSpecifics.NonBlittableStruct;
                return;
            }

            var fieldTypeContext = typeContext.AssemblyContext.GlobalContext.GetNewTypeForOriginal(fieldType.Resolve()!);
            ComputeSpecifics(fieldTypeContext);
            if (fieldTypeContext.ComputedTypeSpecifics != TypeRewriteContext.TypeSpecifics.BlittableStruct)
            {
                typeContext.ComputedTypeSpecifics = TypeRewriteContext.TypeSpecifics.NonBlittableStruct;
                return;
            }

            typeContext.HasOwnMarshalledSize |= fieldTypeContext.HasOwnMarshalledSize;
            typeContext.IsSizeUncertain |= fieldTypeContext.IsSizeUncertain;
        }

        // The metadata has one number for the declared and the marshalled size. A single bool or char never marshals to more
        // than four bytes, so a larger number is the declared size of a fixed buffer
        var size = typeContext.OriginalType.ClassLayout?.ClassSize ?? 0;
        if (size > 4 && HasSinglePrimitiveField(typeContext.OriginalType))
            typeContext.HasOwnMarshalledSize = false;
        typeContext.IsSizeUncertain |= typeContext.HasOwnMarshalledSize && size > 0;
        typeContext.ComputedTypeSpecifics = TypeRewriteContext.TypeSpecifics.BlittableStruct;
    }

    private static bool HasSinglePrimitiveField(TypeDefinition type)
    {
        var fields = type.Fields.Where(field => !field.IsStatic).ToArray();
        return fields.Length == 1 && fields[0].Signature!.FieldType.IsPrimitive();
    }
}
