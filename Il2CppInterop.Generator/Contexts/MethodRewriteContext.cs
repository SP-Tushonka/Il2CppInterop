using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.Passes;
using Il2CppInterop.Generator.Utils;

namespace Il2CppInterop.Generator.Contexts;

[DebuggerDisplay($"{{{nameof(GetDebuggerDisplay)}(),nq}}")]
public class MethodRewriteContext
{
    private static readonly string[] MethodAccessTypeLabels =
        {"CompilerControlled", "Private", "FamAndAssem", "Internal", "Protected", "FamOrAssem", "Public"};

    private static readonly (MethodSemanticsAttributes, string)[] SemanticsToCheck =
    {
        (MethodSemanticsAttributes.Setter, "_set"),
        (MethodSemanticsAttributes.Getter, "_get"),
        (MethodSemanticsAttributes.Other, "_oth"),
        (MethodSemanticsAttributes.AddOn, "_add"),
        (MethodSemanticsAttributes.RemoveOn, "_rem"),
        (MethodSemanticsAttributes.Fire, "_fire")
    };

    public readonly TypeRewriteContext DeclaringType;

    public readonly long FileOffset;
    public readonly MethodDefinition NewMethod;
    public readonly MethodDefinition OriginalMethod;

    public readonly bool OriginalNameObfuscated;
    public readonly long Rva;

    // Interface method this one implements explicitly
    public IMethodDefOrRef? ExplicitInterfaceMethod { get; private set; }

    // Plugins call these methods of blittable structs by their plain name, so structs keep them public
    private bool HasExplicitName => ExplicitInterfaceMethod != null &&
                                    DeclaringType.ComputedTypeSpecifics != TypeRewriteContext.TypeSpecifics.BlittableStruct;

    // il2cpp resolves a final method to itself, so explicit implementations dispatch through the interface method
    public ITypeDefOrRef? ExplicitInterfaceRef { get; set; }
    public int ExplicitInterfaceToken { get; set; }
    public MemberReference? InterfaceMethodInfoPointerField { get; set; }

    public readonly List<XrefInstance> XrefScanResults = new();

    public long MetadataInitFlagRva;
    public long MetadataInitTokenRva;

    public MethodRewriteContext(TypeRewriteContext declaringType, MethodDefinition originalMethod)
    {
        DeclaringType = declaringType;
        OriginalMethod = originalMethod;

        var passthroughNames = declaringType.AssemblyContext.GlobalContext.Options.PassthroughNames;

        OriginalNameObfuscated = !passthroughNames &&
                                 (OriginalMethod.Name?.IsObfuscated(declaringType.AssemblyContext.GlobalContext
                                     .Options) ?? false);

        if (originalMethod.DeclaringType != null)
            ExplicitInterfaceMethod = originalMethod.DeclaringType.MethodImplementations
                .Where(implementation => implementation.Body == originalMethod).Select(implementation => implementation.Declaration).FirstOrDefault();

        var newAttributes = AdjustAttributes(originalMethod.Attributes, originalMethod.Name == "Finalize");
        var newSignature = (newAttributes & MethodAttributes.Static) != 0
            ? MethodSignature.CreateStatic(declaringType.AssemblyContext.Imports.Module.Void(), originalMethod.GenericParameters.Count, [])
            : MethodSignature.CreateInstance(declaringType.AssemblyContext.Imports.Module.Void(), originalMethod.GenericParameters.Count, []);
        var newMethod = new MethodDefinition("", newAttributes, newSignature);
        newMethod.CilMethodBody = new();
        NewMethod = newMethod;

        HasExtensionAttribute =
            originalMethod.CustomAttributes.Any(x => x.AttributeType()?.FullName == typeof(ExtensionAttribute).FullName);

        if (HasExtensionAttribute)
            newMethod.CustomAttributes.Add(
                new CustomAttribute(declaringType.AssemblyContext.Imports.Module.ExtensionAttributeCtor()));

        if (originalMethod.HasGenericParameters())
        {
            var genericParams = originalMethod.GenericParameters;

            foreach (var oldParameter in genericParams)
            {
                newMethod.GenericParameters.Add(new GenericParameter(
                    oldParameter.Name.MakeValidInSource(),
                    oldParameter.Attributes.StripValueTypeConstraint()));
            }
        }

        if (!Pass15GenerateMemberContexts.HasObfuscatedMethods && !passthroughNames &&
            originalMethod.Name.IsObfuscated(declaringType.AssemblyContext.GlobalContext.Options))
            Pass15GenerateMemberContexts.HasObfuscatedMethods = true;

        FileOffset = originalMethod.ExtractOffset();
        // Workaround for garbage file offsets passed by Cpp2IL
        if (FileOffset < 0) FileOffset = 0;
        Rva = originalMethod.ExtractRva();
        if (FileOffset != 0)
            declaringType.AssemblyContext.GlobalContext.MethodStartAddresses.Add(FileOffset);
    }

    public Utf8String? UnmangledName { get; private set; }
    public string? UnmangledNameWithSignature { get; private set; }

    public TypeDefinition? GenericInstantiationsStore { get; private set; }
    public ITypeDefOrRef? GenericInstantiationsStoreSelfSubstRef { get; private set; }
    public ITypeDefOrRef? GenericInstantiationsStoreSelfSubstMethodRef { get; private set; }
    public MemberReference NonGenericMethodInfoPointerField { get; private set; } = null!; // Initialized in CtorPhase2
    public MemberReference? DirectCallPointerField { get; set; } // Created in Pass20 for methods a direct call can serve

    public bool HasExtensionAttribute { get; }

    public void CtorPhase2()
    {
        UnmangledName = UnmangleMethodName();
        UnmangledNameWithSignature = UnmangleMethodNameWithSignature();

        NewMethod.Name = UnmangledName;
        NewMethod.Signature!.ReturnType = DeclaringType.AssemblyContext.RewriteTypeRef(OriginalMethod.Signature?.ReturnType);

        var nonGenericMethodInfoPointerField = new FieldDefinition(
            "NativeMethodInfoPtr_" + UnmangledNameWithSignature,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly,
            DeclaringType.AssemblyContext.Imports.Module.IntPtr());
        DeclaringType.NewType.Fields.Add(nonGenericMethodInfoPointerField);

        NonGenericMethodInfoPointerField = new MemberReference(DeclaringType.SelfSubstitutedRef, nonGenericMethodInfoPointerField.Name,
            new FieldSignature(nonGenericMethodInfoPointerField.Signature!.FieldType));

        if (OriginalMethod.HasGenericParameters())
        {
            var genericParams = OriginalMethod.GenericParameters;
            var genericMethodInfoStoreType = new TypeDefinition("",
                "MethodInfoStoreGeneric_" + UnmangledNameWithSignature + "`" + genericParams.Count,
                TypeAttributes.NestedPrivate | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                DeclaringType.AssemblyContext.Imports.Module.Object().ToTypeDefOrRef());
            DeclaringType.NewType.NestedTypes.Add(genericMethodInfoStoreType);
            GenericInstantiationsStore = genericMethodInfoStoreType;

            var selfSubstRef = new GenericInstanceTypeSignature(genericMethodInfoStoreType, false);
            var selfSubstMethodRef = new GenericInstanceTypeSignature(genericMethodInfoStoreType, false);

            // A nested type binds the enclosing parameters first, so a store without them reads the method's T as the class's
            foreach (var typeParameter in DeclaringType.NewType.GenericParameters)
            {
                var storeParameter = new GenericParameter(typeParameter.Name, typeParameter.Attributes);
                foreach (var constraint in typeParameter.Constraints)
                    storeParameter.Constraints.Add(new GenericParameterConstraint(constraint.Constraint));
                genericMethodInfoStoreType.GenericParameters.Add(storeParameter);
                selfSubstRef.TypeArguments.Add(storeParameter.ToTypeSignature());
                selfSubstMethodRef.TypeArguments.Add(typeParameter.ToTypeSignature());
            }

            for (var index = 0; index < genericParams.Count; index++)
            {
                var oldParameter = genericParams[index];
                var genericParameter = new GenericParameter(oldParameter.Name.MakeValidInSource());
                genericMethodInfoStoreType.GenericParameters.Add(genericParameter);
                selfSubstRef.TypeArguments.Add(genericParameter.ToTypeSignature());
                var newParameter = NewMethod.GenericParameters[index];
                selfSubstMethodRef.TypeArguments.Add(newParameter.ToTypeSignature());

                ConstraintRewriter.Rewrite(oldParameter, newParameter, DeclaringType.AssemblyContext.Imports,
                    type => DeclaringType.AssemblyContext.RewriteTypeRef(type));
            }

            var pointerField = new FieldDefinition("Pointer", FieldAttributes.Assembly | FieldAttributes.Static,
                DeclaringType.AssemblyContext.Imports.Module.IntPtr());
            genericMethodInfoStoreType.Fields.Add(pointerField);

            GenericInstantiationsStoreSelfSubstRef = DeclaringType.NewType.DeclaringModule!.DefaultImporter.ImportType(selfSubstRef.ToTypeDefOrRef());
            GenericInstantiationsStoreSelfSubstMethodRef =
                DeclaringType.NewType.DeclaringModule.DefaultImporter.ImportType(selfSubstMethodRef.ToTypeDefOrRef());
        }

        DeclaringType.NewType.Methods.Add(NewMethod);
    }

    private MethodAttributes AdjustAttributes(MethodAttributes original, bool stripVirtual)
    {
        original &= ~MethodAttributes.MemberAccessMask; // todo: handle Object overload correctly
        original &= ~MethodAttributes.PInvokeImpl;
        original &= ~MethodAttributes.Abstract;
        if (stripVirtual) original &= ~MethodAttributes.Virtual;
        original &= ~MethodAttributes.Final;
        if (stripVirtual) original &= ~MethodAttributes.NewSlot;
        original &= ~MethodAttributes.ReuseSlot;
        original &= ~MethodAttributes.CheckAccessOnOverride;
        original |= MethodAttributes.Public;
        // Dotted names are explicit implementations and go private. Plain names such as MoveNext stay public for existing patches.
        if (HasExplicitName)
            original = (original & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Virtual | MethodAttributes.NewSlot
                | (OriginalMethod.Name!.Value.Contains('.') ? MethodAttributes.Private | MethodAttributes.Final : MethodAttributes.Public);
        return original;
    }

    public void DropExplicitImplementation()
    {
        var hadExplicitName = HasExplicitName;
        ExplicitInterfaceMethod = null;
        if (!hadExplicitName)
            return;

        NewMethod.Name = OriginalMethod.Name.MakeValidInSource();
        NewMethod.Attributes = (NewMethod.Attributes & ~MethodAttributes.MemberAccessMask & ~MethodAttributes.Final) | MethodAttributes.Public;
    }

    private string UnmangleMethodName()
    {
        var method = OriginalMethod;

        if (method.Name == "GetType" && method.Parameters.Count == 0)
            return "GetIl2CppType";

        if (DeclaringType.AssemblyContext.GlobalContext.Options.PassthroughNames)
            return method.Name!;

        if (method.Name == ".ctor")
            return ".ctor";

        if (method.Name.IsObfuscated(DeclaringType.AssemblyContext.GlobalContext.Options))
            return UnmangleMethodNameWithSignature();

        // Explicit implementations keep their dotted name, the MethodImpl row binds them
        if (HasExplicitName)
            return method.Name!;

        return method.Name.MakeValidInSource();
    }

    private string ProduceMethodSignatureBase()
    {
        var method = OriginalMethod;

        string name;
        if (method.Name.IsObfuscated(DeclaringType.AssemblyContext.GlobalContext.Options))
            name = "Method";
        else
            name = method.Name.MakeValidInSource();

        if (method.Name == "GetType" && method.Parameters.Count == 0)
            name = "GetIl2CppType";

        var builder = new StringBuilder();
        builder.Append(name);
        builder.Append('_');
        builder.Append(MethodAccessTypeLabels[(int)(method.Attributes & MethodAttributes.MemberAccessMask)]);
        if (method.IsAbstract) builder.Append("_Abstract");
        if (method.IsVirtual) builder.Append("_Virtual");
        if (method.IsStatic) builder.Append("_Static");
        if (method.IsFinal) builder.Append("_Final");
        if (method.IsNewSlot) builder.Append("_New");
        if (method.Semantics is not null)
            foreach (var (semantic, str) in SemanticsToCheck)
                if ((semantic & method.Semantics.Attributes) != 0)
                    builder.Append(str);

        // M<T>(int), M<T, U>(int) and M(int) would otherwise share a name. Obfuscated names already differ by index.
        if (!OriginalNameObfuscated && method.GenericParameters.Count > 0)
        {
            builder.Append("_Generic");
            builder.Append(method.GenericParameters.Count);
        }

        builder.Append('_');
        builder.Append(DeclaringType.AssemblyContext.RewriteTypeRef(method.Signature?.ReturnType).GetUnmangledName(method.DeclaringType, method));

        foreach (var param in method.Parameters)
        {
            builder.Append('_');
            builder.Append(DeclaringType.AssemblyContext.RewriteTypeRef(param.ParameterType).GetUnmangledName(method.DeclaringType, method));
        }

        var address = Rva;
        if (address != 0 && Pass15GenerateMemberContexts.HasObfuscatedMethods &&
            !Pass16ScanMethodRefs.NonDeadMethods.Contains(address)) builder.Append("_PDM");

        return builder.ToString();
    }


    private string UnmangleMethodNameWithSignature()
    {
        var signatureBase = ProduceMethodSignatureBase();
        var index = DeclaringType.Methods.Where(ParameterSignatureMatchesThis).TakeWhile(it => it != this).Count();

        // Nested types unmangle to their own name, so overloads taking A.ReadOnly and B.ReadOnly still meet here
        while (DeclaringType.Methods.TakeWhile(it => it != this).Any(it => it.UnmangledNameWithSignature == signatureBase + "_" + index))
            index++;

        var unmangleMethodNameWithSignature = signatureBase + "_" + index;

        if (DeclaringType.AssemblyContext.GlobalContext.Options.RenameMap.TryGetValue(
                DeclaringType.NewType.GetNamespacePrefix() + "." + DeclaringType.NewType.Name + "::" + unmangleMethodNameWithSignature, out var newNameByType))
        {
            unmangleMethodNameWithSignature = newNameByType;
        }
        else if (DeclaringType.AssemblyContext.GlobalContext.Options.RenameMap.TryGetValue(
                DeclaringType.NewType.GetNamespacePrefix() + "::" + unmangleMethodNameWithSignature, out var newName))
        {
            unmangleMethodNameWithSignature = newName;
        }

        return unmangleMethodNameWithSignature;
    }

    private bool ParameterSignatureMatchesThis(MethodRewriteContext otherRewriteContext)
    {
        var aM = otherRewriteContext.OriginalMethod;
        var bM = OriginalMethod;

        if (!otherRewriteContext.OriginalNameObfuscated)
            return false;

        var comparisonMask = MethodAttributes.MemberAccessMask | MethodAttributes.Static | MethodAttributes.Final |
                             MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot;
        if ((aM.Attributes & comparisonMask) !=
            (bM.Attributes & comparisonMask))
            return false;

        if (aM.Semantics?.Attributes != bM.Semantics?.Attributes)
            return false;

        if (aM.Signature?.ReturnType.FullName != bM.Signature?.ReturnType.FullName)
            return false;

        var a = aM.Parameters;
        var b = bM.Parameters;

        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
            if (a[i].ParameterType.FullName != b[i].ParameterType.FullName)
                return false;

        if (Pass15GenerateMemberContexts.HasObfuscatedMethods)
        {
            var addressA = otherRewriteContext.Rva;
            var addressB = Rva;
            if (addressA != 0 && addressB != 0)
                if (Pass16ScanMethodRefs.NonDeadMethods.Contains(addressA) !=
                    Pass16ScanMethodRefs.NonDeadMethods.Contains(addressB))
                    return false;
        }

        return true;
    }

    private string GetDebuggerDisplay()
    {
        return NewMethod.FullName;
    }
}
