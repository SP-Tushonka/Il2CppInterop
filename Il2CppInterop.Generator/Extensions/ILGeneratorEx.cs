using System.Diagnostics;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Collections;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Utils;

namespace Il2CppInterop.Generator.Extensions;

public static class ILGeneratorEx
{
    public static void EmitObjectStore(this ILProcessor body, TypeSignature originalType, TypeSignature newType,
        TypeRewriteContext enclosingType, int argumentIndex)
    {
        // input stack: object address, target address
        // output: nothing
        if (originalType is GenericParameterSignature)
        {
            EmitObjectStoreGeneric(body, originalType, newType, enclosingType, argumentIndex);
            return;
        }

        var imports = enclosingType.AssemblyContext.Imports;

        if (originalType.FullName == "System.String")
        {
            body.AddLoadArgument(argumentIndex);
            body.Add(OpCodes.Call, imports.IL2CPP_ManagedStringToIl2Cpp.Value);
            body.Add(OpCodes.Call, imports.WriteFieldWBarrier);
        }
        else if (originalType.IsPointerLike())
        {
            Debug.Assert(newType.IsPointerLike());
            body.AddLoadArgument(argumentIndex);
            body.Add(OpCodes.Stobj, newType.ToTypeDefOrRef());
            body.Add(OpCodes.Pop);
        }
        else if (originalType.IsValueType())
        {
            var typeSpecifics = enclosingType.AssemblyContext.GlobalContext.JudgeSpecificsByOriginalType(originalType);
            if (typeSpecifics == TypeRewriteContext.TypeSpecifics.BlittableStruct)
            {
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Stobj, newType.ToTypeDefOrRef());
                body.Add(OpCodes.Pop);
            }
            else
            {
                // A raw copy would skip the write barrier for references the struct holds
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtr.Value);
                var classPointerTypeRef = new GenericInstanceTypeSignature(imports.Il2CppClassPointerStore.ToTypeDefOrRef(), imports.Il2CppClassPointerStore.IsValueType(), [newType]);
                var classPointerFieldRef =
                    ReferenceCreator.CreateFieldReference("NativeClassPtr", imports.Module.IntPtr(), classPointerTypeRef.ToTypeDefOrRef());
                body.Add(OpCodes.Ldsfld, enclosingType.NewType.DeclaringModule!.DefaultImporter.ImportField(classPointerFieldRef));
                body.Add(OpCodes.Call, imports.IL2CPP_StoreValue.Value);
            }
        }
        else
        {
            body.AddLoadArgument(argumentIndex);
            body.EmitCastInterfaceToObjectBase(originalType, imports);
            body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtr.Value);
            body.Add(OpCodes.Call, imports.WriteFieldWBarrier);
        }
    }

    public static bool IsInterface(TypeSignature type)
    {
        var resolved = type.GetElementType().Resolve();
        return resolved != null && resolved.IsInterface;
    }

    // An interface typed reference can hold a blittable struct, which is no Il2CppObjectBase
    private static void EmitCastInterfaceToObjectBase(this ILProcessor body, TypeSignature type, RuntimeAssemblyReferences imports)
    {
        if (IsInterface(type))
            body.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
    }

    // A boxed struct is unboxed because il2cpp_runtime_invoke hands the pointer straight to the struct method
    public static void EmitInterfaceThisToPointer(this ILProcessor body, RuntimeAssemblyReferences imports,
        CilLocalVariable? resolvedMethod = null)
    {
        body.Add(OpCodes.Ldarg_0);
        body.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
        body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);
        body.EmitUnboxThisForVirtualInvoke(imports, resolvedMethod);
    }

    /// <summary>
    ///     Turns the object pointer on the stack into the this pointer
    ///     <c>il2cpp_runtime_invoke</c> wants for the method it is about to be passed with.
    /// </summary>
    /// <remarks>
    ///     il2cpp_object_get_virtual_method hands back the implementing method's MethodInfo, and
    ///     il2cpp_runtime_invoke dispatches through its methodPointer rather than through the vtable entry's
    ///     adjustor thunk. A method that resolved onto a value type therefore has to be given the unboxed data,
    ///     exactly as a call on the value type's own wrapper would give it. What the method resolved to decides
    ///     this and not what the receiver holds: a struct that does not override the method resolves onto the
    ///     reference type declaring it, which wants the box. Only where nothing was resolved is there no better
    ///     question to ask than the receiver's own class.
    /// </remarks>
    public static void EmitUnboxThisForVirtualInvoke(this ILProcessor body, RuntimeAssemblyReferences imports,
        CilLocalVariable? resolvedMethod)
    {
        var referenceType = new CilInstructionLabel();

        if (resolvedMethod != null)
        {
            body.Add(OpCodes.Ldloc, resolvedMethod);
            body.Add(OpCodes.Call, imports.IL2CPP_MethodBelongsToValueType.Value);
        }
        else
        {
            body.Add(OpCodes.Dup);
            body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_get_class.Value);
            body.Add(OpCodes.Call, imports.IL2CPP_ClassIsValueType.Value);
        }

        body.Add(OpCodes.Brfalse_S, referenceType);
        body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
        referenceType.Instruction = body.Add(OpCodes.Nop);
    }

    // The class pointer store needs a concrete type. Inside a generic struct its own type arrives as the bare definition.
    private static bool IsClosedType(TypeSignature type)
    {
        switch (type)
        {
            case GenericInstanceTypeSignature generic:
                return IsClosedName(generic.GenericType) && generic.TypeArguments.All(IsClosedType);
            case TypeDefOrRefSignature plain:
                return plain.Type.Name?.Contains('`') != true && IsClosedName(plain.Type);
            // bool, int, float and the other primitives, e.g. the argument of Nullable<bool>
            case CorLibTypeSignature:
                return true;
            default:
                return false;
        }
    }

    private static bool IsClosedName(ITypeDescriptor? type)
    {
        // Only the declaring types are checked here. A generic instance names its own definition on purpose.
        for (var current = type?.DeclaringType; current != null; current = current.DeclaringType)
        {
            if (current.Name?.Contains('`') == true)
                return false;
        }

        return type != null;
    }

    private static IFieldDescriptor GenericClassPointerField(RuntimeAssemblyReferences imports, TypeRewriteContext enclosingType, TypeSignature typeArgument)
    {
        var store = new GenericInstanceTypeSignature(imports.Il2CppClassPointerStore.ToTypeDefOrRef(), imports.Il2CppClassPointerStore.IsValueType(), [typeArgument]);
        var field = ReferenceCreator.CreateFieldReference("NativeClassPtr", imports.Module.IntPtr(), store.ToTypeDefOrRef());
        return enclosingType.NewType.DeclaringModule!.DefaultImporter.ImportField(field);
    }

    private static void EmitObjectStoreGeneric(ILProcessor body, TypeSignature originalType, TypeSignature newType,
        TypeRewriteContext enclosingType, int argumentIndex)
    {
        // input stack: object address, target address
        // output: nothing

        var imports = enclosingType.AssemblyContext.Imports;

        Debug.Assert(enclosingType.NewType.DeclaringModule is not null);
        body.Add(OpCodes.Ldtoken, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Call, enclosingType.NewType.DeclaringModule!.TypeGetTypeFromHandle());
        body.Add(OpCodes.Dup);
        body.Add(OpCodes.Callvirt, enclosingType.NewType.DeclaringModule!.TypeGetIsValueType());

        var finalNop = new CilInstructionLabel();
        var stringNop = new CilInstructionLabel();
        var valueTypeNop = new CilInstructionLabel();
        var storePointerNop = new CilInstructionLabel();

        body.Add(OpCodes.Brtrue, valueTypeNop);

        // A type comparison rather than FullName and a string compare, which ran on every store
        body.Add(OpCodes.Ldtoken, imports.Module.String().ToTypeDefOrRef());
        body.Add(OpCodes.Call, enclosingType.NewType.DeclaringModule!.TypeGetTypeFromHandle());
        body.Add(OpCodes.Call, enclosingType.NewType.DeclaringModule!.TypeOpEquality());
        body.Add(OpCodes.Brtrue_S, stringNop);

        body.AddLoadArgument(argumentIndex);
        body.Add(OpCodes.Box, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
        body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtr.Value);
        body.Add(OpCodes.Dup);
        body.Add(OpCodes.Brfalse_S, storePointerNop);

        body.Add(OpCodes.Ldsfld, GenericClassPointerField(imports, enclosingType, newType));
        body.Add(OpCodes.Call, imports.IL2CPP_ClassIsValueType.Value);
        body.Add(OpCodes.Brfalse_S, storePointerNop);

        body.Add(OpCodes.Ldsfld, GenericClassPointerField(imports, enclosingType, newType));
        body.Add(OpCodes.Call, imports.IL2CPP_StoreValue.Value);
        body.Add(OpCodes.Br_S, finalNop);

        storePointerNop.Instruction = body.Add(OpCodes.Nop);
        body.Add(OpCodes.Call, imports.WriteFieldWBarrier);
        body.Add(OpCodes.Br_S, finalNop);

        stringNop.Instruction = body.Add(OpCodes.Nop);
        body.AddLoadArgument(argumentIndex);
        body.Add(OpCodes.Box, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Isinst, imports.Module.String().ToTypeDefOrRef());
        body.Add(OpCodes.Call, imports.IL2CPP_ManagedStringToIl2Cpp.Value);
        body.Add(OpCodes.Call, imports.WriteFieldWBarrier);
        body.Add(OpCodes.Br_S, finalNop);

        valueTypeNop.Instruction = body.Add(OpCodes.Nop);
        body.Add(OpCodes.Pop); // pop extra typeof(T)
        body.AddLoadArgument(argumentIndex);
        body.Add(OpCodes.Stobj, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Pop);

        finalNop.Instruction = body.Add(OpCodes.Nop);
    }

    public static void EmitObjectToPointer(this ILProcessor body, TypeSignature originalType, TypeSignature newType,
        TypeRewriteContext enclosingType, int argumentIndex, bool valueTypeArgument0IsAPointer, bool allowNullable,
        bool unboxNonBlittableType, bool unboxNonBlittableGeneric, out CilLocalVariable? refVariable)
    {
        // input stack: not used
        // output stack: IntPtr to either Il2CppObject or IL2CPP value type
        refVariable = null;

        if (originalType is GenericParameterSignature)
        {
            EmitObjectToPointerGeneric(body, originalType, newType, enclosingType, argumentIndex,
                valueTypeArgument0IsAPointer, allowNullable, unboxNonBlittableGeneric);
            return;
        }

        var imports = enclosingType.AssemblyContext.Imports;
        if (originalType is ByReferenceTypeSignature)
        {
            // A byref to a pointer is a pointer to a pointer on both sides
            if (newType.GetElementType().IsValueTypeLike())
            {
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Conv_I);
            }
            else if (newType.GetElementType() is GenericParameterSignature)
            {
                refVariable = new CilLocalVariable(imports.Module.IntPtr());
                body.Owner.LocalVariables.Add(refVariable);
                body.EmitGenericByRefToPointer(imports.IL2CPP_RefToPointerGeneric.Value, newType.GetElementType(), argumentIndex,
                    refVariable, imports);
            }
            else if (originalType.GetElementType().IsValueType())
            {
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Ldind_Ref);
                body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);

                if (unboxNonBlittableType)
                    body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
            }
            else
            {
                var pointerVar = new CilLocalVariable(imports.Module.IntPtr());
                refVariable = pointerVar;
                body.Owner.LocalVariables.Add(pointerVar);
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Ldind_Ref);
                if (originalType.GetElementType().FullName == "System.String")
                {
                    body.Add(OpCodes.Call, imports.IL2CPP_ManagedStringToIl2Cpp.Value);
                }
                else
                {
                    body.EmitCastInterfaceToObjectBase(originalType, imports);
                    body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtr.Value);
                }
                body.Add(OpCodes.Stloc, pointerVar);
                body.Add(OpCodes.Ldloca, pointerVar);
                body.Add(OpCodes.Conv_I);
            }
        }
        else if (originalType.IsPointerLike())
        {
            Debug.Assert(newType.IsPointerLike());
            body.AddLoadArgument(argumentIndex);
        }
        else if (originalType.IsValueType())
        {
            if (newType.IsValueType())
            {
                if (argumentIndex == 0 && valueTypeArgument0IsAPointer)
                    body.Add(OpCodes.Ldarg_0);
                else
                    body.AddLoadArgumentAddress(argumentIndex);
            }
            else if (IsClosedType(newType))
            {
                // A null wrapper is the struct's default, as it would be in C#
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Ldsfld, GenericClassPointerField(imports, enclosingType, newType));
                body.Add(OpCodes.Call, imports.IL2CPP_Il2CppValueTypeToPtr.Value);
                if (unboxNonBlittableType)
                    body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
            }
            else
            {
                body.AddLoadArgument(argumentIndex);
                body.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);
                if (unboxNonBlittableType)
                    body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
            }
        }
        // Only a managed string argument needs marshalling. The `this` of an Il2CppSystem.String
        // instance method (or field accessor) is already a wrapper and goes through the object path below.
        else if (originalType.FullName == "System.String" && newType.FullName == "System.String")
        {
            body.AddLoadArgument(argumentIndex);
            body.Add(OpCodes.Call, imports.IL2CPP_ManagedStringToIl2Cpp.Value);
        }
        else
        {
            body.AddLoadArgument(argumentIndex);
            body.EmitCastInterfaceToObjectBase(originalType, imports);
            body.Add(OpCodes.Call,
                allowNullable
                    ? imports.IL2CPP_Il2CppObjectBaseToPtr.Value
                    : imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);
        }
    }

    private static void EmitObjectToPointerGeneric(ILProcessor body, TypeSignature originalType,
        TypeSignature newType, TypeRewriteContext enclosingType, int argumentIndex,
        bool valueTypeArgument0IsAPointer, bool allowNullable, bool unboxNonBlittableType)
    {
        var imports = enclosingType.AssemblyContext.Imports;

        Debug.Assert(enclosingType.NewType.DeclaringModule is not null);
        body.Add(OpCodes.Ldtoken, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Call, enclosingType.NewType.DeclaringModule!.TypeGetTypeFromHandle());
        body.Add(OpCodes.Callvirt, enclosingType.NewType.DeclaringModule!.TypeGetIsValueType());

        var finalNop = new CilInstructionLabel();
        var valueTypeNop = new CilInstructionLabel();
        var stringNop = new CilInstructionLabel();

        body.Add(OpCodes.Brtrue, valueTypeNop);

        body.AddLoadArgument(argumentIndex);
        body.Add(OpCodes.Box, newType.ToTypeDefOrRef());
        body.Add(OpCodes.Dup);
        body.Add(OpCodes.Isinst, imports.Module.String().ToTypeDefOrRef());
        body.Add(OpCodes.Brtrue_S, stringNop);

        body.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
        body.Add(OpCodes.Call,
            allowNullable
                ? imports.IL2CPP_Il2CppObjectBaseToPtr.Value
                : imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);
        if (unboxNonBlittableType)
        {
            // The type argument decides, an Object typed T holding a boxed int still travels as a reference
            body.Add(OpCodes.Dup);
            body.Add(OpCodes.Brfalse_S, finalNop); // return null immediately
            body.Add(OpCodes.Ldsfld, GenericClassPointerField(imports, enclosingType, newType));
            body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_class_is_valuetype.Value);
            body.Add(OpCodes.Brfalse_S, finalNop); // return reference types immediately
            body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
        }

        body.Add(OpCodes.Br, finalNop);

        stringNop.Instruction = body.Add(OpCodes.Nop);
        body.Add(OpCodes.Isinst, imports.Module.String().ToTypeDefOrRef());
        body.Add(OpCodes.Call, imports.IL2CPP_ManagedStringToIl2Cpp.Value);
        body.Add(OpCodes.Br_S, finalNop);

        valueTypeNop.Instruction = body.Add(OpCodes.Nop);
        body.AddLoadArgumentAddress(argumentIndex);

        finalNop.Instruction = body.Add(OpCodes.Nop);
    }

    public static void EmitPointerToObject(this ILProcessor body, TypeSignature originalReturnType,
        TypeSignature convertedReturnType, TypeRewriteContext enclosingType, CilLocalVariable pointerVariable,
        bool extraDerefForNonValueTypes, bool unboxValueType)
    {
        // input stack: not used
        // output stack: converted result

        if (originalReturnType is GenericParameterSignature)
        {
            EmitPointerToObjectGeneric(body, originalReturnType, convertedReturnType, enclosingType, pointerVariable,
                extraDerefForNonValueTypes, unboxValueType);
            return;
        }

        var imports = enclosingType.AssemblyContext.Imports;
        if (originalReturnType.FullName == "System.Void")
        {
            // do nothing
        }
        else if (originalReturnType.IsPointerLike())
        {
            Debug.Assert(convertedReturnType.IsPointerLike());
            body.Add(OpCodes.Ldloc, pointerVariable);
            // il2cpp_runtime_invoke boxes a copy of the struct a ref return points at
            if (unboxValueType && originalReturnType is ByReferenceTypeSignature byRef && byRef.BaseType.IsValueType())
                body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
        }
        else if (originalReturnType.IsValueType())
        {
            if (convertedReturnType.IsValueType())
            {
                body.Add(OpCodes.Ldloc, pointerVariable);
                if (unboxValueType) body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
                body.Add(OpCodes.Ldobj, convertedReturnType.ToTypeDefOrRef());
            }
            else
            {
                var isNullable = convertedReturnType is GenericInstanceTypeSignature { GenericType.FullName: "Il2CppSystem.Nullable`1" };
                if (unboxValueType && !isNullable)
                {
                    body.Add(OpCodes.Ldloc, pointerVariable);
                }
                else
                {
                    Debug.Assert(enclosingType.NewType.DeclaringModule is not null);
                    var classPointerTypeRef = new GenericInstanceTypeSignature(imports.Il2CppClassPointerStore.ToTypeDefOrRef(), imports.Il2CppClassPointerStore.IsValueType(), [convertedReturnType]);
                    var classPointerFieldRef =
                        ReferenceCreator.CreateFieldReference("NativeClassPtr", imports.Module.IntPtr(),
                            classPointerTypeRef.ToTypeDefOrRef());
                    body.Add(OpCodes.Ldsfld, enclosingType.NewType.DeclaringModule!.DefaultImporter.ImportField(classPointerFieldRef));
                    body.Add(OpCodes.Ldloc, pointerVariable);
                    // il2cpp boxes a nullable as null or its bare payload, the wrapper needs the full Nullable layout
                    if (isNullable)
                        body.Add(OpCodes.Call, unboxValueType ? imports.IL2CPP_RebuildNullableBox.Value : imports.IL2CPP_BoxNullable.Value);
                    else
                        body.Add(OpCodes.Call, imports.IL2CPP_il2cpp_value_box.Value);
                }

                body.Add(OpCodes.Newobj,
                    ReferenceCreator.CreateInstanceMethodReference(".ctor", imports.Module.Void(), convertedReturnType.ToTypeDefOrRef(), imports.Module.IntPtr()));
            }
        }
        else if (originalReturnType.FullName == "System.String")
        {
            body.Add(OpCodes.Ldloc, pointerVariable);
            if (extraDerefForNonValueTypes) body.Add(OpCodes.Ldind_I);
            body.Add(OpCodes.Call, imports.IL2CPP_Il2CppStringToManaged.Value);
        }
        else if (originalReturnType is ArrayBaseTypeSignature && originalReturnType.GetElementType() is GenericParameterSignature genericParameterSignature)
        {
            // Note:
            // The method reference parent is constructed relative to the calling method.
            // The return type and parameter types are constructed relative to the called method.
            body.Add(OpCodes.Ldloc, pointerVariable);
            if (extraDerefForNonValueTypes) body.Add(OpCodes.Ldind_I);
            var actualReturnType = imports.Module.DefaultImporter.ImportTypeSignature(imports.Il2CppArrayBase.MakeGenericInstanceType(new GenericParameterSignature(GenericParameterType.Type, 0)));
            var methodRef = ReferenceCreator.CreateStaticMethodReference("WrapNativeGenericArrayPointer",
                    actualReturnType,
                    convertedReturnType.ToTypeDefOrRef(),
                    imports.Module.IntPtr());
            body.Add(OpCodes.Call, methodRef);
        }
        else
        {
            var createPoolObject = new CilInstructionLabel();
            var endNop = new CilInstructionLabel();

            body.Add(OpCodes.Ldloc, pointerVariable);
            if (extraDerefForNonValueTypes) body.Add(OpCodes.Ldind_I);
            body.Add(OpCodes.Dup);
            body.Add(OpCodes.Brtrue_S, createPoolObject);
            body.Add(OpCodes.Pop);
            body.Add(OpCodes.Ldnull);
            body.Add(OpCodes.Br, endNop);

            createPoolObject.Instruction = body.Add(OpCodes.Call,
                imports.Module.DefaultImporter.ImportMethod(imports.Il2CppObjectPool_Get.Value.MakeGenericInstanceMethod([convertedReturnType])));
            endNop.Instruction = body.Add(OpCodes.Nop);
        }
    }

    private static void EmitPointerToObjectGeneric(ILProcessor body, TypeSignature originalReturnType,
        TypeSignature newReturnType,
        TypeRewriteContext enclosingType, CilLocalVariable pointerVariable, bool extraDerefForNonValueTypes,
        bool unboxValueType)
    {
        var imports = enclosingType.AssemblyContext.Imports;

        body.Add(OpCodes.Ldloc, pointerVariable);

        body.Add(extraDerefForNonValueTypes ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        body.Add(unboxValueType ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        body.Add(OpCodes.Call,
            imports.Module.DefaultImporter.ImportMethod(imports.IL2CPP_PointerToValueGeneric.Value.MakeGenericInstanceMethod([newReturnType])));
    }

    public static void GenerateBoxMethod(RuntimeAssemblyReferences imports, TypeDefinition targetType,
        IFieldDescriptor classHandle, TypeSignature il2CppObjectTypeDef)
    {
        Debug.Assert(targetType.DeclaringModule is not null);
        var method = new MethodDefinition("BoxIl2CppObject", MethodAttributes.Public | MethodAttributes.HideBySig,
            MethodSignature.CreateInstance(targetType.DeclaringModule!.DefaultImporter.ImportTypeSignature(il2CppObjectTypeDef)));
        targetType.Methods.Add(method);

        method.CilMethodBody = new CilMethodBody();
        var methodBody = method.CilMethodBody.Instructions;
        methodBody.Add(OpCodes.Ldsfld, classHandle);
        methodBody.Add(OpCodes.Ldarg_0);
        methodBody.Add(OpCodes.Call, targetType.DeclaringModule.DefaultImporter.ImportMethod(imports.IL2CPP_il2cpp_value_box.Value));

        methodBody.Add(OpCodes.Newobj,
            new MemberReference(il2CppObjectTypeDef.ToTypeDefOrRef(), ".ctor", MethodSignature.CreateInstance(targetType.DeclaringModule.Void(), [targetType.DeclaringModule.IntPtr()])));

        methodBody.Add(OpCodes.Ret);
    }

    public static void EmitGenericByRefToPointer(this ILProcessor body, IMethodDefOrRef helper, TypeSignature elementType,
        int argumentIndex, CilLocalVariable slot, RuntimeAssemblyReferences imports)
    {
        body.AddLoadArgument(argumentIndex);
        body.Add(OpCodes.Ldloca, slot);
        body.Add(OpCodes.Conv_U);
        body.Add(OpCodes.Call, imports.Module.DefaultImporter.ImportMethod(helper.MakeGenericInstanceMethod([elementType])));
    }

    public static void EmitUpdateRef(this ILProcessor body, Parameter newMethodParameter, int argIndex,
        CilLocalVariable paramVariable, RuntimeAssemblyReferences imports)
    {
        body.AddLoadArgument(argIndex);
        body.Add(OpCodes.Ldloc, paramVariable);
        var elementType = newMethodParameter.ParameterType.GetElementType();
        if (elementType is GenericParameterSignature)
        {
            body.Add(OpCodes.Call,
                imports.Module.DefaultImporter.ImportMethod(imports.IL2CPP_UpdateRefGeneric.Value.MakeGenericInstanceMethod([elementType])));
            return;
        }

        if (elementType.FullName == "System.String")
        {
            body.Add(OpCodes.Call, imports.IL2CPP_Il2CppStringToManaged.Value);
        }
        else
        {
            body.Add(OpCodes.Dup);
            var nullbr = new CilInstructionLabel();
            var stnop = new CilInstructionLabel();
            body.Add(OpCodes.Brfalse_S, nullbr);

            // The pool reuses a live wrapper and returns the managed object of an injected class
            body.Add(OpCodes.Call,
                imports.Module.DefaultImporter.ImportMethod(imports.Il2CppObjectPool_Get.Value.MakeGenericInstanceMethod([elementType])));
            body.Add(OpCodes.Br_S, stnop);

            nullbr.Instruction = body.Add(OpCodes.Pop);
            body.Add(OpCodes.Ldnull);
            stnop.Instruction = body.Add(OpCodes.Nop);
        }

        body.Add(OpCodes.Stind_Ref);
    }
}
