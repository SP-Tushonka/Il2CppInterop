using AsmResolver.DotNet;
using AsmResolver.DotNet.Collections;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Il2CppInterop.Generator.Extensions;

internal static class AsmResolverExtensions
{
    /// <summary>
    /// Boolean, Char, or numeric type
    /// </summary>
    public static bool IsPrimitive(this TypeSignature type)
    {
        return (type as CorLibTypeSignature)?.ElementType.IsPrimitive() ?? false;
    }

    /// <summary>
    /// Boolean, Char, or numeric type
    /// </summary>
    public static bool IsPrimitive(this ElementType elementType)
    {
        return elementType is >= ElementType.Boolean and <= ElementType.R8 or ElementType.I or ElementType.U;
    }

    public static TypeSignature GetElementType(this TypeSignature type) => type switch
    {
        TypeSpecificationSignature specification => specification.BaseType,
        _ => type,
    };

    public static void AddLoadArgument(this ILProcessor instructions, int argumentIndex)
    {
        instructions.Add(OpCodes.Ldarg, instructions.GetArgument(argumentIndex));
    }

    public static void AddLoadArgumentAddress(this ILProcessor instructions, int argumentIndex)
    {
        instructions.Add(OpCodes.Ldarga, instructions.GetArgument(argumentIndex));
    }

    private static Parameter GetArgument(this ILProcessor instructions, int argumentIndex)
    {
        var method = instructions.Owner.Owner;
        return method.IsStatic
            ? method.Parameters[argumentIndex]
            : argumentIndex == 0
                ? method.Parameters.ThisParameter!
                : method.Parameters[argumentIndex - 1];
    }

    public static bool IsReferenceType(this TypeDefinition type) => !type.IsValueType();

    public static bool HasGenericParameters(this TypeDefinition type) => type.GenericParameters.Count > 0;

    public static bool HasGenericParameters(this MethodDefinition method) => method.GenericParameters.Count > 0;

    public static bool HasConstant(this FieldDefinition field) => field.Constant is not null;

    public static bool IsInstance(this FieldDefinition field) => !field.IsStatic;

    public static bool HasMethods(this TypeDefinition type) => type.Methods.Count > 0;

    public static bool HasFields(this TypeDefinition type) => type.Fields.Count > 0;

    public static bool IsNested(this ITypeDefOrRef type) => type.DeclaringType is not null;

    public static bool IsNested(this TypeSignature type) => type.DeclaringType is not null;

    public static bool IsPointerLike(this TypeSignature type) => type is PointerTypeSignature or ByReferenceTypeSignature;

    public static bool IsValueTypeLike(this TypeSignature type) => type.IsValueType() || type.IsPointerLike();

    public static bool IsSystemEnum(this GenericParameterConstraint constraint) => constraint.Constraint?.FullName is "System.Enum";

    public static bool IsSystemValueType(this GenericParameterConstraint constraint) => constraint.Constraint?.FullName is "System.ValueType";

    public static bool IsInterface(this GenericParameterConstraint constraint) =>
        (constraint.Constraint is TypeSpecification { Signature: GenericInstanceTypeSignature generic } ? generic.GenericType : constraint.Constraint)?.Resolve()?.IsInterface == true;

    public static ITypeDefOrRef? AttributeType(this CustomAttribute attribute) => attribute.Constructor?.DeclaringType;

    public static Parameter AddParameter(this MethodDefinition method, TypeSignature parameterSignature, string parameterName, ParameterAttributes parameterAttributes = default)
    {
        var parameter = method.AddParameter(parameterSignature);
        var parameterDefinition = parameter.GetOrCreateDefinition();
        parameterDefinition.Name = parameterName;
        parameterDefinition.Attributes = parameterAttributes;
        return parameter;
    }

    // mcs throws on HasDefault without a constant and rejects the whole declaring type
    public static void CopyDefaultValue(this ParameterDefinition target, ParameterDefinition? source)
    {
        var constant = source?.Constant;
        if (constant != null)
            target.Constant = new Constant(constant.Type, constant.Value);
        else
            target.Attributes &= ~ParameterAttributes.HasDefault;
    }

    public static Parameter AddParameter(this MethodDefinition method, TypeSignature parameterSignature)
    {
        method.Signature!.ParameterTypes.Add(parameterSignature);
        method.Parameters.PullUpdatesFromMethodSignature();
        return method.Parameters[method.Parameters.Count - 1];
    }

    public static TypeDefinition GetType(this ModuleDefinition module, string fullName)
    {
        return module.TopLevelTypes.First(t => t.FullName == fullName);
    }

    public static GenericParameterSignature ToTypeSignature(this GenericParameter genericParameter)
    {
        return new GenericParameterSignature(genericParameter.Owner is ITypeDescriptor ? GenericParameterType.Type : GenericParameterType.Method, genericParameter.Number);
    }

    public static TypeSignature ToTypeSignature(this ITypeDescriptor descriptor)
    {
        // 6.0.1 resolves a reference to decide value-typeness and throws for assemblies outside the rewrite.
        // Those are all classes, which the old API assumed as well.
        if (descriptor is TypeDefinition definition)
            return definition.ToTypeSignature(definition.IsValueType);

        var context = descriptor.ContextModule?.RuntimeContext;
        if (context != null && descriptor.TryGetIsValueType(context) != null)
            return descriptor.ToTypeSignature(context);

        if (descriptor is ITypeDefOrRef defOrRef)
            return defOrRef.ToTypeSignature(false);

        return descriptor.ToTypeSignature(context!);
    }

    public static TypeDefinition? Resolve(this ITypeDescriptor descriptor)
    {
        if (descriptor is TypeDefinition direct)
            return direct;
        if (descriptor is TypeDefOrRefSignature { Type: TypeDefinition wrapped })
            return wrapped;

        var context = descriptor.ContextModule?.RuntimeContext;
        if (context == null)
            return null;

        return descriptor.Resolve(context, out var definition) == ResolutionStatus.Success ? definition : null;
    }

    public static GenericInstanceTypeSignature MakeGenericInstanceType(this ITypeDescriptor type,
        params TypeSignature[] typeArguments)
    {
        return type.MakeGenericInstanceType(type.ContextModule!.RuntimeContext, typeArguments);
    }

    public static MethodDefinition? Resolve(this IMethodDescriptor method)
    {
        var context = method.DeclaringType?.ContextModule?.RuntimeContext;
        if (context == null)
            return null;

        return method.Resolve(context, out var definition) == ResolutionStatus.Success ? definition : null;
    }

    public static FieldDefinition? Resolve(this IFieldDescriptor field)
    {
        var context = field.DeclaringType?.ContextModule?.RuntimeContext;
        if (context == null)
            return null;

        return field.Resolve(context, out var definition) == ResolutionStatus.Success ? definition : null;
    }
}
