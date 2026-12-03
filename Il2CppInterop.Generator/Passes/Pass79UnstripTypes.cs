using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Common;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.Utils;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Generator.Passes;

public static class Pass79UnstripTypes
{
    public static void DoPass(RewriteGlobalContext context)
    {
        var typesUnstripped = 0;
        List<TypeDefinition> unstrippedClasses = [];

        foreach (var unityAssembly in context.UnityAssemblies.Assemblies)
        {
            var processedAssembly = context.TryGetAssemblyByName(unityAssembly.Name);
            if (processedAssembly == null)
            {
                var newAssembly = new AssemblyDefinition(unityAssembly.Name, unityAssembly.Version);
                newAssembly.Modules.Add(new InteropModuleDefinition(unityAssembly.ManifestModule!.Name));
                context.RuntimeContext.AddAssembly(newAssembly);
                var newContext = new AssemblyRewriteContext(context, unityAssembly,
                    newAssembly);
                context.AddAssemblyContext(unityAssembly.Name!, newContext);
                processedAssembly = newContext;
            }

            var imports = processedAssembly.Imports;

            foreach (var unityType in unityAssembly.ManifestModule!.TopLevelTypes)
                ProcessType(processedAssembly, unityType, null, imports, unstrippedClasses, ref typesUnstripped);
        }

        typesUnstripped -= RemoveTypesWithMissingBases(context, unstrippedClasses);

        Logger.Instance.LogTrace("Unstripped {UnstrippedTypeCount} types", typesUnstripped);
    }

    // Generic Unity types and delegates are never unstripped, so FloatField : TextValueField<float> has no base to load
    private static int RemoveTypesWithMissingBases(RewriteGlobalContext context, List<TypeDefinition> unstrippedClasses)
    {
        var generatedAssemblies = context.Assemblies.Select(assembly => assembly.NewAssembly.Name?.Value).ToHashSet();
        var generatedTypes = context.Assemblies
            .SelectMany(assembly => assembly.NewAssembly.ManifestModule!.GetAllTypes())
            .Select(TypeKey)
            .ToHashSet();

        bool Exists(ITypeDescriptor? type) => type switch
        {
            null or GenericParameterSignature => true,
            TypeSpecification specification => Exists(specification.Signature),
            GenericInstanceTypeSignature instance => Exists(instance.GenericType) && instance.TypeArguments.All(Exists),
            TypeDefOrRefSignature signature => Exists(signature.Type),
            TypeSpecificationSignature specification => Exists(specification.BaseType),
            TypeDefinition definition => generatedTypes.Contains(TypeKey(definition)),
            TypeReference reference => GetAssemblyName(reference) is not string assembly
                || !generatedAssemblies.Contains(assembly)
                || generatedTypes.Contains(assembly + "|" + reference.FullName),
            _ => true,
        };

        var removed = 0;
        bool changed;
        do
        {
            changed = false;
            foreach (var type in unstrippedClasses)
            {
                if (type.DeclaringModule == null || Exists(type.BaseType))
                    continue;

                var assembly = context.GetContextForNewAssembly(type.DeclaringModule.Assembly!);
                foreach (var removedType in WithNestedTypes(type))
                {
                    generatedTypes.Remove(TypeKey(removedType));
                    assembly.UnregisterTypeRewrite(removedType);
                    removed++;
                }

                if (type.DeclaringType != null)
                    type.DeclaringType.NestedTypes.Remove(type);
                else
                    type.DeclaringModule.TopLevelTypes.Remove(type);
                changed = true;
            }
        } while (changed);

        return removed;
    }

    private static IEnumerable<TypeDefinition> WithNestedTypes(TypeDefinition type) =>
        type.NestedTypes.SelectMany(WithNestedTypes).Prepend(type);

    private static string TypeKey(TypeDefinition type) => type.DeclaringModule?.Assembly?.Name + "|" + type.FullName;

    private static string? GetAssemblyName(TypeReference reference) => reference.Scope switch
    {
        TypeReference declaringType => GetAssemblyName(declaringType),
        AssemblyReference assembly => assembly.Name?.Value,
        ModuleDefinition module => module.Assembly?.Name?.Value,
        _ => null,
    };

    private static void ProcessType(AssemblyRewriteContext processedAssembly, TypeDefinition unityType,
        TypeDefinition? enclosingNewType, RuntimeAssemblyReferences imports, List<TypeDefinition> unstrippedClasses,
        ref int typesUnstripped)
    {
        if (unityType.Name == "<Module>")
            return;

        // Don't unstrip delegates, the il2cpp runtime methods are stripped and we cannot recover them
        if (unityType.BaseType != null && unityType.BaseType.FullName == "System.MulticastDelegate")
            return;
        var newModule = processedAssembly.NewAssembly.ManifestModule!;
        var processedType = processedAssembly.TryGetTypeByName(unityType.FullName)?.NewType;
        var convertedTypeName = GetConvertedUnityTypeName(processedAssembly.GlobalContext, unityType);

        // If the parent type does not exist in the rewritten assembly, this nested type cannot be emitted safely.
        // Promoting it to a top-level type creates orphan compiler-generated types such as __O/__c.
        if ((unityType.DeclaringType is null) != (enclosingNewType is null))
            return;

        if (unityType.IsEnum)
        {
            if (processedType != null) return;

            typesUnstripped++;
            var clonedType = CloneEnum(unityType, convertedTypeName, imports);
            if (enclosingNewType == null)
            {
                newModule.TopLevelTypes.Add(clonedType);
            }
            else
            {
                enclosingNewType.NestedTypes.Add(clonedType);
            }

            processedAssembly.RegisterTypeRewrite(new TypeRewriteContext(processedAssembly, null, clonedType));

            return;
        }

        if (processedType == null && !unityType.IsEnum && !HasNonBlittableFields(unityType) &&
            !unityType.HasGenericParameters()) // restore all types even if it would be not entirely correct
        {
            var baseType = ResolveBaseType(processedAssembly.GlobalContext, unityType, imports);

            // Overrides are rebuilt with il2cpp types, so abstract members of a CLR base like Stream.Seek stay unimplemented
            if (BclReferenceImporter.HasAbstractMembers(baseType))
                return;

            typesUnstripped++;
            var clonedType = new TypeDefinition(unityType.Namespace, convertedTypeName, ForcePublic(unityType.Attributes), baseType);
            if (enclosingNewType == null)
            {
                newModule.TopLevelTypes.Add(clonedType);
            }
            else
            {
                enclosingNewType.NestedTypes.Add(clonedType);
            }

            // Unity assemblies sometimes have struct layouts on classes.
            // This gets overlooked on mono but not on coreclr.
            if (!clonedType.IsValueType() && (clonedType.IsExplicitLayout || clonedType.IsSequentialLayout))
            {
                clonedType.IsExplicitLayout = clonedType.IsSequentialLayout = false;
                clonedType.IsAutoLayout = true;
            }

            processedAssembly.RegisterTypeRewrite(new TypeRewriteContext(processedAssembly, null, clonedType));
            processedType = clonedType;
            unstrippedClasses.Add(clonedType);
        }

        foreach (var nestedUnityType in unityType.NestedTypes)
            ProcessType(processedAssembly, nestedUnityType, processedType, imports, unstrippedClasses, ref typesUnstripped);
    }

    /// <summary>
    ///     Get the base type of a rebuilt type in the generated assemblies
    /// </summary>
    /// <param name="context">Rewrite context</param>
    /// <param name="unityType">Type in the Unity assemblies</param>
    /// <param name="imports">Runtime references of the target module</param>
    /// <returns>Base type, or null for a type without one</returns>
    private static ITypeDefOrRef? ResolveBaseType(RewriteGlobalContext context, TypeDefinition unityType, RuntimeAssemblyReferences imports)
    {
        if (unityType.BaseType == null)
            return null;

        // A Unity type keeps its assembly name in the generated assemblies, a corlib collection does not
        if (unityType.BaseType is TypeSpecification)
        {
            var resolved = Pass80UnstripMethods.ResolveTypeInNewAssemblies(context, unityType.BaseType.ToTypeSignature(), imports);
            if (resolved != null)
                return imports.Module.DefaultImporter.ImportType(resolved.ToTypeDefOrRef());
        }

        return imports.Module.DefaultImporter.ImportType(unityType.BaseType);
    }

    private static TypeDefinition CloneEnum(TypeDefinition sourceEnum, Utf8String convertedTypeName, RuntimeAssemblyReferences imports)
    {
        var newType = new TypeDefinition(sourceEnum.Namespace, convertedTypeName, ForcePublic(sourceEnum.Attributes),
            imports.Module.Enum().ToTypeDefOrRef());
        foreach (var sourceEnumField in sourceEnum.Fields)
        {
            TypeSignature fieldType = sourceEnumField.Name == "value__"
                ? imports.Module.ImportCorlibReference(sourceEnumField.Signature!.FieldType.FullName)
                : newType.ToTypeSignature();
            var newField = new FieldDefinition(sourceEnumField.Name, sourceEnumField.Attributes, new FieldSignature(fieldType));
            newField.Constant = sourceEnumField.Constant;
            newType.Fields.Add(newField);
        }

        return newType;
    }

    private static bool HasNonBlittableFields(TypeDefinition type)
    {
        if (!type.IsValueType()) return false;

        var typeSignature = type.ToTypeSignature();
        foreach (var fieldDefinition in type.Fields)
        {
            if (fieldDefinition.IsStatic || SignatureComparer.Default.Equals(fieldDefinition.Signature?.FieldType, typeSignature))
                continue;

            if (!fieldDefinition.Signature!.FieldType.IsValueType())
                return true;

            if (fieldDefinition.Signature.FieldType.Namespace?.StartsWith("System") ?? false)
            {
                var resolved = fieldDefinition.Signature.FieldType.Resolve();
                if (resolved != null && HasNonBlittableFields(resolved))
                    return true;
            }
        }

        return false;
    }

    private static Utf8String GetConvertedUnityTypeName(RewriteGlobalContext context, TypeDefinition unityType)
    {
        if (context.Options.PassthroughNames)
            return unityType.Name ?? Utf8String.Empty;

        return unityType.Name.MakeValidInSource();
    }

    private static TypeAttributes ForcePublic(TypeAttributes typeAttributes)
    {
        var visibility = typeAttributes & TypeAttributes.VisibilityMask;
        if (visibility == 0 || visibility == TypeAttributes.Public)
            return typeAttributes | TypeAttributes.Public;

        return (typeAttributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NestedPublic;
    }
}
