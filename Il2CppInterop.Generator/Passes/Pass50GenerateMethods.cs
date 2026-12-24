using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.Utils;

namespace Il2CppInterop.Generator.Passes;

public static class Pass50GenerateMethods
{
    public static void DoPass(RewriteGlobalContext context)
    {
        foreach (var assemblyContext in context.Assemblies)
        {
            foreach (var typeContext in assemblyContext.Types)
            {
                foreach (var methodRewriteContext in typeContext.Methods)
                {
                    var originalMethod = methodRewriteContext.OriginalMethod;
                    var newMethod = methodRewriteContext.NewMethod;
                    var imports = assemblyContext.Imports;

                    var bodyBuilder = newMethod.CilMethodBody!.Instructions;
                    var exceptionLocal = new CilLocalVariable(imports.Module.IntPtr());
                    var argArray = new CilLocalVariable(imports.Module.IntPtr().MakePointerType());
                    var resultVar = new CilLocalVariable(imports.Module.IntPtr());
                    var valueTypeLocal = new CilLocalVariable(newMethod.Signature!.ReturnType);
                    newMethod.CilMethodBody.LocalVariables.Add(exceptionLocal);
                    newMethod.CilMethodBody.LocalVariables.Add(argArray);
                    newMethod.CilMethodBody.LocalVariables.Add(resultVar);

                    if (valueTypeLocal.VariableType.FullName != "System.Void")
                        newMethod.CilMethodBody.LocalVariables.Add(valueTypeLocal);

                    // Pre-initialize any present params
                    // TODO: This doesn't account for params T[] (i.e. generic element type) yet; may emit incorrect IL
                    // TODO: Do we really need a loop here? C# allows only one params array.
                    //       On the other hand, CreateParamsMethod accommodates multiple ParamArrayAttribute as well
                    CilInstructionLabel? nextInstruction = null;
                    for (var paramIndex = 0; paramIndex < originalMethod.Parameters.Count; paramIndex++)
                    {
                        var newParameter = newMethod.Parameters[paramIndex];
                        var originalParameter = originalMethod.Parameters[paramIndex];
                        if (!originalParameter.IsParamsArray())
                            continue;

                        var originalElementType = ((ArrayBaseTypeSignature)originalParameter.ParameterType).BaseType;

                        if (nextInstruction != null)
                            nextInstruction.Instruction = bodyBuilder.Add(OpCodes.Nop);
                        nextInstruction = new();

                        bodyBuilder.Add(OpCodes.Ldarg, newParameter);
                        bodyBuilder.Add(OpCodes.Brtrue, nextInstruction);

                        bodyBuilder.Add(OpCodes.Ldc_I4_0);
                        bodyBuilder.Add(OpCodes.Conv_I8);
                        // Non blittable structs are wrapped by classes and travel in reference arrays, so the converted element type decides
                        bodyBuilder.Add(OpCodes.Newobj, imports.Module.DefaultImporter.ImportMethod(originalElementType.FullName switch
                        {
                            "System.String" => imports.Il2CppStringArrayctor_size.Value,
                            _ when ((GenericInstanceTypeSignature)newParameter.ParameterType).TypeArguments[0].IsValueType() => imports.Il2CppStructArrayctor_size.Get(((GenericInstanceTypeSignature)newParameter.ParameterType).TypeArguments[0]),
                            _ => imports.Il2CppRefrenceArrayctor_size.Get(((GenericInstanceTypeSignature)newParameter.ParameterType).TypeArguments[0])
                        }));
                        bodyBuilder.Add(OpCodes.Starg, newParameter);
                    }

                    if (nextInstruction != null)
                        nextInstruction.Instruction = bodyBuilder.Add(OpCodes.Nop);

                    // Ahead of the null check below, which its own conversion of this already performs
                    var directCallPointerField = methodRewriteContext.DirectCallPointerField;
                    if (directCallPointerField != null)
                        EmitDirectCall(bodyBuilder, methodRewriteContext, typeContext, directCallPointerField, resultVar);

                    if (typeContext.ComputedTypeSpecifics != TypeRewriteContext.TypeSpecifics.BlittableStruct)
                    {
                        if (originalMethod.IsConstructor)
                        {
                            bodyBuilder.Add(OpCodes.Ldarg_0);
                            bodyBuilder.Add(OpCodes.Ldsfld, typeContext.ClassPointerFieldRef);
                            bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_new.Value);
                            bodyBuilder.Add(OpCodes.Call,
                                ReferenceCreator.CreateInstanceMethodReference(".ctor", imports.Module.Void(), typeContext.SelfSubstitutedRef, imports.Module.IntPtr()));
                        }
                        else if (!originalMethod.IsStatic)
                        {
                            bodyBuilder.Add(OpCodes.Ldarg_0);
                            if (typeContext.OriginalType.IsInterface)
                                bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
                            bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtrNotNull.Value);
                            bodyBuilder.Add(OpCodes.Pop);
                        }
                    }

                    if (originalMethod.Parameters.Count == 0)
                    {
                        bodyBuilder.Add(OpCodes.Ldc_I4_0);
                        bodyBuilder.Add(OpCodes.Conv_U);
                    }
                    else
                    {
                        bodyBuilder.Add(OpCodes.Ldc_I4, originalMethod.Parameters.Count);
                        bodyBuilder.Add(OpCodes.Conv_U);
                        bodyBuilder.Add(OpCodes.Sizeof, imports.Module.IntPtr().ToTypeDefOrRef());
                        bodyBuilder.Add(OpCodes.Mul_Ovf_Un);
                        bodyBuilder.Add(OpCodes.Localloc);
                    }

                    bodyBuilder.Add(OpCodes.Stloc, argArray);

                    var argOffset = originalMethod.IsStatic ? 0 : 1;

                    var byRefParams = new List<(int, CilLocalVariable)>();

                    for (var i = 0; i < newMethod.Parameters.Count; i++)
                    {
                        bodyBuilder.Add(OpCodes.Ldloc, argArray);
                        if (i > 0)
                        {
                            bodyBuilder.Add(OpCodes.Ldc_I4, i);
                            bodyBuilder.Add(OpCodes.Conv_U);
                            bodyBuilder.Add(OpCodes.Sizeof, imports.Module.IntPtr().ToTypeDefOrRef());
                            bodyBuilder.Add(OpCodes.Mul_Ovf_Un);
                            bodyBuilder.Add(OpCodes.Add);
                        }

                        var newParam = newMethod.Parameters[i];
                        // NOTE(Kas): out parameters of value type are passed directly as a pointer to the il2cpp method
                        // since we don't need to perform any additional copies
                        if (newParam.Definition!.IsOut && newParam.ParameterType is ByReferenceTypeSignature && !newParam.ParameterType.GetElementType().IsValueTypeLike())
                        {
                            var elementType = newParam.ParameterType.GetElementType();

                            // A value type that isn't blittable is wrapped in an Il2CppSystem.ValueType subclass, so
                            // the test above admits it even though il2cpp will write the whole struct through the
                            // pointer we pass rather than a single object reference. The original parameter is what
                            // still says which of the two this is.
                            var isWrappedValueType = elementType is not GenericParameterSignature &&
                                                     originalMethod.Parameters[i].ParameterType.GetElementType().IsValueType();

                            // Storage for the output Il2CppObjectBase pointer, it's
                            // unused if there's a generic value type parameter
                            var outVar = new CilLocalVariable(imports.Module.IntPtr());
                            bodyBuilder.Owner.LocalVariables.Add(outVar);

                            if (elementType is GenericParameterSignature)
                            {
                                bodyBuilder.EmitGenericByRefToPointer(imports.IL2CPP_OutToPointerGeneric.Value, elementType,
                                    argOffset + i, outVar, imports);
                            }
                            else if (isWrappedValueType)
                            {
                                // Box a default instance and hand il2cpp its data, which is storage of the size the
                                // callee expects. The wrapper built for the caller afterwards is that same box, so
                                // what the callee wrote is what the caller reads, with no copy either way.
                                var classPointerTypeRef = new GenericInstanceTypeSignature(imports.Il2CppClassPointerStore.ToTypeDefOrRef(),
                                    imports.Il2CppClassPointerStore.IsValueType(), [elementType]);
                                var classPointerFieldRef = ReferenceCreator.CreateFieldReference("NativeClassPtr",
                                    imports.Module.IntPtr(), classPointerTypeRef.ToTypeDefOrRef());

                                bodyBuilder.Add(OpCodes.Ldsfld, imports.Module.DefaultImporter.ImportField(classPointerFieldRef));
                                bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_new.Value);
                                bodyBuilder.Add(OpCodes.Stloc, outVar);
                                bodyBuilder.Add(OpCodes.Ldloc, outVar);
                                bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_il2cpp_object_unbox.Value);
                            }
                            else
                            {
                                bodyBuilder.Add(OpCodes.Ldc_I4, 0);
                                bodyBuilder.Add(OpCodes.Stloc, outVar);
                                bodyBuilder.Add(OpCodes.Ldloca, outVar);
                                bodyBuilder.Add(OpCodes.Conv_I);
                            }
                            byRefParams.Add((i, outVar));
                        }
                        else
                        {
                            bodyBuilder.EmitObjectToPointer(originalMethod.Parameters[i].ParameterType, newParam.ParameterType,
                                methodRewriteContext.DeclaringType, argOffset + i, false, true, true, true, out var refVar);
                            if (refVar != null)
                                byRefParams.Add((i, refVar));
                        }
                        bodyBuilder.Add(OpCodes.Stind_I);

                    }

                    // Only a receiver that can be a boxed value type needs its this pointer decided at run time,
                    // and a value type can only be reached virtually through an interface or through the three
                    // classes every value type derives from.
                    var receiverCanBeAValueType = !originalMethod.IsStatic &&
                                                  (typeContext.OriginalType.IsInterface ||
                                                   typeContext.OriginalType.FullName is "System.Object" or "System.ValueType" or "System.Enum");
                    CilLocalVariable? resolvedMethod = null;

                    if (!originalMethod.DeclaringType!.IsSealed && (methodRewriteContext.InterfaceMethodInfoPointerField != null || !originalMethod.IsFinal) &&
                        ((originalMethod.IsVirtual && !originalMethod.DeclaringType.IsValueType()) || originalMethod.IsAbstract))
                    {
                        bodyBuilder.Add(OpCodes.Ldarg_0);
                        if (typeContext.OriginalType.IsInterface)
                            bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_InterfaceToObjectBase.Value);
                        bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_Il2CppObjectBaseToPtr.Value);
                        if (methodRewriteContext.GenericInstantiationsStoreSelfSubstRef != null)
                            bodyBuilder.Add(OpCodes.Ldsfld,
                                ReferenceCreator.CreateFieldReference("Pointer", imports.Module.IntPtr(),
                                    methodRewriteContext.GenericInstantiationsStoreSelfSubstMethodRef));
                        else
                            bodyBuilder.Add(OpCodes.Ldsfld, methodRewriteContext.InterfaceMethodInfoPointerField ?? methodRewriteContext.NonGenericMethodInfoPointerField);
                        bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_ResolveVirtualMethod.Value);

                        if (receiverCanBeAValueType)
                        {
                            // Keep what the dispatch resolved to: which method it is decides what this has to be
                            resolvedMethod = new CilLocalVariable(imports.Module.IntPtr());
                            bodyBuilder.Owner.LocalVariables.Add(resolvedMethod);
                            bodyBuilder.Add(OpCodes.Dup);
                            bodyBuilder.Add(OpCodes.Stloc, resolvedMethod);
                        }
                    }
                    else if (methodRewriteContext.GenericInstantiationsStoreSelfSubstRef != null)
                    {
                        bodyBuilder.Add(OpCodes.Ldsfld,
                            ReferenceCreator.CreateFieldReference("Pointer", imports.Module.IntPtr(),
                                methodRewriteContext.GenericInstantiationsStoreSelfSubstMethodRef));
                    }
                    else
                    {
                        bodyBuilder.Add(OpCodes.Ldsfld, methodRewriteContext.NonGenericMethodInfoPointerField);
                    }

                    // The game writes the result straight into a local, so the local must not be smaller than the game's struct.
                    // Structs wrapped by a class need the box il2cpp_runtime_invoke makes
                    var returnType = originalMethod.Signature!.ReturnType;
                    var returnsPlainValue = returnType.ElementType != ElementType.Void && returnType is not GenericParameterSignature && !returnType.IsPointerLike() &&
                                            returnType.IsValueType() && newMethod.Signature.ReturnType.IsValueType() &&
                                            (returnType.IsPrimitive() || !context.GetNewTypeForOriginal(returnType.Resolve()!).IsSizeUncertain);
                    // The static constructor of the wrapper initializes every other class
                    var needsClassInit = originalMethod.IsStatic && !typeContext.OriginalType.IsBeforeFieldInit;

                    if (originalMethod.IsStatic)
                    {
                        if (!returnsPlainValue || !needsClassInit)
                            bodyBuilder.Add(OpCodes.Ldc_I4_0);
                    }
                    else if (typeContext.OriginalType.IsInterface)
                    {
                        bodyBuilder.EmitInterfaceThisToPointer(imports, resolvedMethod);
                    }
                    else
                    {
                        bodyBuilder.EmitObjectToPointer(originalMethod.DeclaringType.ToTypeSignature(), newMethod.DeclaringType!.ToTypeSignature(), typeContext, 0,
                            true, false, true, true, out _);

                        // Object, ValueType and Enum are the other three wrappers that can be holding a box
                        if (resolvedMethod != null)
                            bodyBuilder.EmitUnboxThisForVirtualInvoke(imports, resolvedMethod);
                    }

                    bodyBuilder.Add(OpCodes.Ldloc, argArray);
                    if (returnsPlainValue)
                    {
                        bodyBuilder.Add(OpCodes.Ldloca, valueTypeLocal);
                        bodyBuilder.Add(OpCodes.Conv_U);
                        bodyBuilder.Add(OpCodes.Call, needsClassInit ? imports.IL2CPP_InvokeStaticValue.Value : imports.IL2CPP_InvokeValue.Value);
                        bodyBuilder.Add(OpCodes.Stloc, exceptionLocal);
                    }
                    else if (returnType is GenericParameterSignature)
                    {
                        // Only the running instantiation knows whether the result is a struct
                        bodyBuilder.Add(OpCodes.Ldloca, exceptionLocal);
                        bodyBuilder.Add(OpCodes.Call,
                            imports.Module.DefaultImporter.ImportMethod(imports.IL2CPP_InvokeGeneric.Value.MakeGenericInstanceMethod([newMethod.Signature.ReturnType])));
                        bodyBuilder.Add(OpCodes.Stloc, valueTypeLocal);
                    }
                    else
                    {
                        bodyBuilder.Add(OpCodes.Ldloca, exceptionLocal);
                        bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_il2cpp_runtime_invoke.Value);
                        bodyBuilder.Add(OpCodes.Stloc, resultVar);
                    }

                    // il2cpp got its own box of a struct passed as an interface, so the changes it made are copied back
                    for (var i = 0; i < newMethod.Parameters.Count; i++)
                    {
                        var parameterType = originalMethod.Parameters[i].ParameterType;
                        if (parameterType is TypeSpecificationSignature || !ILGeneratorEx.IsInterface(parameterType))
                            continue;

                        bodyBuilder.AddLoadArgument(argOffset + i);
                        bodyBuilder.Add(OpCodes.Ldloc, argArray);
                        bodyBuilder.Add(OpCodes.Ldc_I4, i);
                        bodyBuilder.Add(OpCodes.Conv_U);
                        bodyBuilder.Add(OpCodes.Sizeof, imports.Module.IntPtr().ToTypeDefOrRef());
                        bodyBuilder.Add(OpCodes.Mul_Ovf_Un);
                        bodyBuilder.Add(OpCodes.Add);
                        bodyBuilder.Add(OpCodes.Ldind_I);
                        bodyBuilder.Add(OpCodes.Call, imports.IL2CPP_UpdateStructFromBox.Value);
                    }

                    bodyBuilder.Add(OpCodes.Ldloc, exceptionLocal);
                    bodyBuilder.Add(OpCodes.Call, imports.Il2CppException_RaiseExceptionIfNecessary.Value);

                    foreach (var byRefParam in byRefParams)
                    {
                        var paramIndex = byRefParam.Item1;
                        var paramVariable = byRefParam.Item2;
                        bodyBuilder.EmitUpdateRef(newMethod.Parameters[paramIndex], paramIndex + argOffset, paramVariable,
                            imports);
                    }

                    if (returnsPlainValue || returnType is GenericParameterSignature)
                        bodyBuilder.Add(OpCodes.Ldloc, valueTypeLocal);
                    else
                        bodyBuilder.EmitPointerToObject(returnType, newMethod.Signature.ReturnType, typeContext, resultVar, false, true);

                    bodyBuilder.Add(OpCodes.Ret);
                }
            }
        }
    }

    // Calls the native body straight through when GetDirectCallPointer accepted it and falls through to the
    // il2cpp_runtime_invoke path when it did not. The direct call returns raw values where the invoke boxes them.
    private static void EmitDirectCall(ILProcessor body, MethodRewriteContext method, TypeRewriteContext typeContext,
        MemberReference pointerField, CilLocalVariable resultVar)
    {
        var imports = typeContext.AssemblyContext.Imports;
        var originalMethod = method.OriginalMethod;
        var newMethod = method.NewMethod;
        var invokePath = new CilInstructionLabel();

        body.Add(OpCodes.Ldsfld, pointerField);
        body.Add(OpCodes.Brfalse, invokePath);

        body.EmitObjectToPointer(originalMethod.DeclaringType!.ToTypeSignature(), newMethod.DeclaringType!.ToTypeSignature(),
            typeContext, 0, true, false, true, true, out _);
        List<TypeSignature> nativeParameters = [imports.Module.IntPtr()];
        if (newMethod.Parameters.Count == 1)
        {
            body.AddLoadArgument(1);
            nativeParameters.Add(NativePrimitive(newMethod.Parameters[0].ParameterType, imports));
        }
        nativeParameters.Add(imports.Module.IntPtr());
        body.Add(OpCodes.Ldsfld, method.NonGenericMethodInfoPointerField);
        body.Add(OpCodes.Ldsfld, pointerField);

        var returnType = originalMethod.Signature!.ReturnType;
        var nativeReturnType = returnType.ElementType == ElementType.Void ? imports.Module.Void()
            : !returnType.IsValueType() ? imports.Module.IntPtr() : NativePrimitive(newMethod.Signature!.ReturnType, imports);
        body.Add(OpCodes.Calli, new StandAloneSignature(new MethodSignature(CallingConventionAttributes.C, nativeReturnType, nativeParameters)));

        if (returnType.ElementType == ElementType.Boolean)
        {
            body.Add(OpCodes.Ldc_I4_0);
            body.Add(OpCodes.Cgt_Un);
        }
        else if (!returnType.IsValueType() && returnType.ElementType != ElementType.Void)
        {
            body.Add(OpCodes.Stloc, resultVar);
            // A direct call returns the real address of a ref, not a box
            body.EmitPointerToObject(returnType, newMethod.Signature!.ReturnType, typeContext, resultVar, false, false);
        }

        body.Add(OpCodes.Ret);
        invokePath.Instruction = body.Add(OpCodes.Nop);
    }

    // il2cpp bools are one byte and chars two, which unmanaged calli would marshal as a four byte BOOL and an ANSI char
    private static TypeSignature NativePrimitive(TypeSignature type, RuntimeAssemblyReferences imports) => type.ElementType switch
    {
        ElementType.Boolean => imports.Module.Byte(),
        ElementType.Char => imports.Module.UShort(),
        _ => type,
    };
}
