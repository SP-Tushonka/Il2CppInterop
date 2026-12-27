using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Runtime;
using Microsoft.Extensions.Logging;
using Object = Il2CppSystem.Object;

namespace Il2CppInterop.Runtime;

public static class DelegateSupport
{
    private static readonly ConcurrentDictionary<MethodSignature, Type> ourDelegateTypes = new();

    private static readonly ConcurrentDictionary<NativeSignature, Type> NativeDelegateTypes = new();

    private static readonly AssemblyBuilder AssemblyBuilder =
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Il2CppTrampolineDelegates"), AssemblyBuilderAccess.Run);

    private static readonly ModuleBuilder ModuleBuilder =
        AssemblyBuilder.DefineDynamicModule("Il2CppTrampolineDelegates");

    private static readonly ConcurrentDictionary<(MethodInfo Managed, MethodSignature Native), Delegate> NativeToManagedTrampolines = new();

    // One il2cpp delegate per managed delegate and target type, so removing from an il2cpp event finds what was added
    private static readonly ConditionalWeakTable<Delegate, ConcurrentDictionary<Type, Conversion>> ConvertedDelegates = new();

    // Two single delegates over the same target and method are equal in C#, `x -= new Action(Handler)` relies on that
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<(MethodInfo, Type), Conversion>> ConvertedByTarget = new();
    private static readonly ConcurrentDictionary<(MethodInfo, Type), Conversion> ConvertedStatic = new();

    // Equal hashes do not make equal signatures, so the hash alone cannot name the type
    private static int ourDelegateTypeCount;

    internal static Type GetOrCreateDelegateType(MethodSignature signature, MethodInfo managedMethod)
    {
        return ourDelegateTypes.GetOrAdd(signature, static (signature, managedMethodInner) =>
        {
            List<Type> parameterTypes = [];
            if (signature.HasReturnBuffer)
                parameterTypes.Add(typeof(IntPtr));
            if (signature.HasThis)
                parameterTypes.Add(typeof(IntPtr));
            parameterTypes.AddRange(managedMethodInner.GetParameters().Select(parameter => parameter.ParameterType.NativeType()));
            parameterTypes.Add(typeof(Il2CppMethodInfo*));
            var nativeReturnType = signature.HasReturnBuffer ? typeof(IntPtr) : managedMethodInner.ReturnType.NativeType();
            return CreateDelegateType(managedMethodInner, signature, nativeReturnType, parameterTypes.ToArray());
        }, managedMethod);
    }

    /// <summary>
    ///     Get the cdecl delegate type for a native signature, methods with the same signature share one
    /// </summary>
    internal static Type GetOrCreateDelegateType(Type returnType, Type[] parameterTypes) =>
        NativeDelegateTypes.GetOrAdd(new NativeSignature([returnType, .. parameterTypes]), static signature =>
            CreateDelegateType("NativeDelegate_" + Interlocked.Increment(ref ourDelegateTypeCount), signature.Types[0], signature.Types[1..]));

    private static Type CreateDelegateType(MethodInfo managedMethodInner, MethodSignature signature, Type nativeReturnType, Type[] parameterTypes)
    {
        var typeName = "Il2CppToManagedDelegate_" + managedMethodInner.DeclaringType + "_" + signature.GetHashCode() + "_" +
                       Interlocked.Increment(ref ourDelegateTypeCount) +
                       (signature.HasThis ? "HasThis" : "") +
                       (signature.HasReturnBuffer ? "ReturnBuffer" : "") +
                       (signature.ConstructedFromNative ? "FromNative" : "");
        return CreateDelegateType(typeName, nativeReturnType, parameterTypes);
    }

    private static Type CreateDelegateType(string typeName, Type nativeReturnType, Type[] parameterTypes)
    {
        var newType = ModuleBuilder.DefineType(typeName, TypeAttributes.Sealed | TypeAttributes.Public,
            typeof(MulticastDelegate));
        newType.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(UnmanagedFunctionPointerAttribute).GetConstructor(new[] { typeof(CallingConvention) })!,
            new object[] { CallingConvention.Cdecl }));

        var ctor = newType.DefineConstructor(
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName |
            MethodAttributes.Public, CallingConventions.HasThis, new[] { typeof(object), typeof(IntPtr) });
        ctor.SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        newType.DefineMethod("Invoke",
            MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Public,
            CallingConventions.HasThis,
            nativeReturnType,
            parameterTypes).SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        newType.DefineMethod("BeginInvoke",
                MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot |
                MethodAttributes.Public,
                CallingConventions.HasThis, typeof(IAsyncResult),
                parameterTypes.Concat(new[] { typeof(AsyncCallback), typeof(object) }).ToArray())
            .SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        newType.DefineMethod("EndInvoke",
            MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Public,
            CallingConventions.HasThis,
            nativeReturnType,
            new[] { typeof(IAsyncResult) }).SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        return newType.CreateType();
    }

    private static string ExtractSignature(MethodInfo methodInfo)
    {
        var builder = new StringBuilder();
        builder.Append(methodInfo.ReturnType.FullName);
        if (!methodInfo.IsStatic)
        {
            builder.Append('_');
            builder.Append(methodInfo.DeclaringType!.FullName);
        }
        foreach (var parameterInfo in methodInfo.GetParameters())
        {
            builder.Append('_');
            builder.Append(parameterInfo.ParameterType.FullName);
        }

        return builder.ToString();
    }

    private static Delegate GetOrCreateNativeToManagedTrampoline(MethodSignature signature, MethodInfo? sharedInvoke, MethodInfo managedMethod)
    {
        return NativeToManagedTrampolines.GetOrAdd((managedMethod, signature),
            static (key, sharedInvoke) => GenerateNativeToManagedTrampoline(sharedInvoke, key.Managed, key.Native), sharedInvoke);
    }

    // The open Invoke of a fully shared delegate, null for one il2cpp compiled for its exact types. The shared code does not
    // know the size of anything typed by a type parameter. Values of such a type arrive as a pointer, and a result is
    // written through a pointer passed after the arguments.
    private static unsafe MethodInfo? FindSharedInvoke(Type il2CppDelegateType, Il2CppSystem.Reflection.MethodInfo nativeInvoke)
    {
        if (!il2CppDelegateType.IsGenericType)
            return null;

        var methodInfo = (Il2CppMethodInfo*)IL2CPP.il2cpp_method_get_from_reflection(nativeInvoke.Pointer);
        return UnityVersionHandler.Wrap(methodInfo).HasFullGenericSharingSignature
            ? il2CppDelegateType.GetGenericTypeDefinition().GetMethod("Invoke")
            : null;
    }

    private static Delegate GenerateNativeToManagedTrampoline(MethodInfo? sharedInvoke, MethodInfo managedMethod, MethodSignature signature)
    {
        var resultType = managedMethod.ReturnType;
        var resultIsStruct = TrampolineHelpers.IsWrappedStruct(resultType);
        var sharedResult = sharedInvoke != null && sharedInvoke.ReturnType.ContainsGenericParameters;
        var returnsBuffer = !sharedResult && TrampolineHelpers.NeedsReturnBuffer(resultType);
        var returnType = sharedResult ? typeof(void) : returnsBuffer ? typeof(IntPtr) : resultType.NativeType();

        var managedParameters = managedMethod.GetParameters();
        var sharedParameters = sharedInvoke?.GetParameters();
        var passedByPointer = managedParameters.Select((parameter, i) =>
            sharedParameters != null && sharedParameters[i].ParameterType.ContainsGenericParameters &&
            (parameter.ParameterType.IsValueType || TrampolineHelpers.IsWrappedStruct(parameter.ParameterType))).ToArray();

        // The target comes before the arguments and the method info after them
        var argumentOffset = returnsBuffer ? 2 : 1;
        List<Type> parameterTypes = returnsBuffer ? [typeof(IntPtr), typeof(IntPtr)] : [typeof(IntPtr)];
        parameterTypes.AddRange(managedParameters.Select((parameter, i) => passedByPointer[i] ? typeof(IntPtr) : parameter.ParameterType.NativeType()));
        var resultArgument = returnsBuffer ? 0 : parameterTypes.Count;
        if (sharedResult)
            parameterTypes.Add(typeof(IntPtr));
        parameterTypes.Add(typeof(Il2CppMethodInfo*));

        var trampoline = new DynamicMethod("(il2cpp delegate trampoline) " + ExtractSignature(managedMethod),
            MethodAttributes.Public | MethodAttributes.Static, CallingConventions.Standard, returnType, parameterTypes.ToArray(),
            typeof(DelegateSupport), true);
        var bodyBuilder = trampoline.GetILGenerator();

        // The caller reads the result even when the managed method threw
        if (sharedResult || returnsBuffer)
        {
            bodyBuilder.Emit(OpCodes.Ldarg, (short)resultArgument);
            bodyBuilder.Emit(OpCodes.Ldc_I4_0);
            if (resultIsStruct)
                bodyBuilder.Emit(OpCodes.Ldc_I4, TrampolineHelpers.ValueSize(resultType));
            else
                bodyBuilder.Emit(OpCodes.Sizeof, resultType.IsValueType ? resultType : typeof(IntPtr));
            bodyBuilder.Emit(OpCodes.Initblk);
        }

        var tryLabel = bodyBuilder.BeginExceptionBlock();

        bodyBuilder.Emit(OpCodes.Ldarg, (short)(argumentOffset - 1));
        bodyBuilder.Emit(OpCodes.Call,
            typeof(ClassInjectorBase).GetMethod(nameof(ClassInjectorBase.GetMonoObjectFromIl2CppPointer))!);
        bodyBuilder.Emit(OpCodes.Castclass, managedMethod.DeclaringType!);

        for (var i = 0; i < managedParameters.Length; i++)
        {
            var parameterType = managedParameters[i].ParameterType;

            bodyBuilder.Emit(OpCodes.Ldarg, (short)(i + argumentOffset));
            if (parameterType == typeof(string))
            {
                bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.Il2CppStringToManaged))!);
            }
            else if (parameterType.IsInterface)
            {
                bodyBuilder.Emit(OpCodes.Call, typeof(Il2CppObjectPool).GetMethod(nameof(Il2CppObjectPool.Get))!.MakeGenericMethod(parameterType));
            }
            else if (TrampolineHelpers.IsWrappedStruct(parameterType))
            {
                // A wrapped struct arrives as its data, not as a box the wrapper could point at
                bodyBuilder.Emit(OpCodes.Pop);
                bodyBuilder.Emit(OpCodes.Ldc_I8, Il2CppClassPointerStore.GetNativeClassPointer(parameterType).ToInt64());
                bodyBuilder.Emit(OpCodes.Conv_I);
                bodyBuilder.Emit(!passedByPointer[i] && TrampolineHelpers.IsPassedByValue(parameterType) ? OpCodes.Ldarga : OpCodes.Ldarg, (short)(i + argumentOffset));
                bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(IL2CPP.IsIl2CppNullable(parameterType) ? nameof(IL2CPP.BoxNullable) : nameof(IL2CPP.il2cpp_value_box))!);
                bodyBuilder.Emit(OpCodes.Newobj, parameterType.GetConstructor(new[] { typeof(IntPtr) })!);
            }
            else if (passedByPointer[i])
            {
                bodyBuilder.Emit(OpCodes.Ldobj, parameterType);
            }
            else if (typeof(Il2CppObjectBase).IsAssignableFrom(parameterType) && !typeof(Il2CppArrayBase).IsAssignableFrom(parameterType))
            {
                // The pool hands back the managed object of an injected class, a fresh wrapper would lose the subclass
                bodyBuilder.Emit(OpCodes.Call, typeof(Il2CppObjectPool).GetMethod(nameof(Il2CppObjectPool.Get))!.MakeGenericMethod(parameterType));
            }
            else if (!parameterType.IsValueType)
            {
                var labelNull = bodyBuilder.DefineLabel();
                var labelDone = bodyBuilder.DefineLabel();
                bodyBuilder.Emit(OpCodes.Brfalse, labelNull);
                bodyBuilder.Emit(OpCodes.Ldarg, i + 1);
                bodyBuilder.Emit(OpCodes.Newobj, parameterType.GetConstructor(new[] { typeof(IntPtr) })!);
                bodyBuilder.Emit(OpCodes.Br, labelDone);
                bodyBuilder.MarkLabel(labelNull);
                bodyBuilder.Emit(OpCodes.Ldnull);
                bodyBuilder.MarkLabel(labelDone);
            }
        }

        bodyBuilder.Emit(OpCodes.Call, managedMethod);

        if (resultIsStruct)
        {
            bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.Il2CppObjectBaseToPtrNotNull))!);
            bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.il2cpp_object_unbox))!);
            if (!sharedResult && !returnsBuffer)
                bodyBuilder.Emit(OpCodes.Ldobj, returnType);
        }
        else if (managedMethod.ReturnType == typeof(string))
        {
            bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.ManagedStringToIl2Cpp))!);
        }
        else if (!managedMethod.ReturnType.IsValueType)
        {
            var labelNull = bodyBuilder.DefineLabel();
            var labelDone = bodyBuilder.DefineLabel();
            bodyBuilder.Emit(OpCodes.Dup);
            bodyBuilder.Emit(OpCodes.Brfalse, labelNull);
            if (managedMethod.ReturnType.IsInterface)
                bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.InterfaceToObjectBase))!);
            bodyBuilder.Emit(OpCodes.Call,
                typeof(Il2CppObjectBase).GetProperty(nameof(Il2CppObjectBase.Pointer))!.GetMethod);
            bodyBuilder.Emit(OpCodes.Br, labelDone);
            bodyBuilder.MarkLabel(labelNull);
            bodyBuilder.Emit(OpCodes.Pop);
            bodyBuilder.Emit(OpCodes.Ldc_I4_0);
            bodyBuilder.Emit(OpCodes.Conv_I);
            bodyBuilder.MarkLabel(labelDone);
        }

        LocalBuilder returnLocal = null;
        if (sharedResult || returnsBuffer)
        {
            var result = bodyBuilder.DeclareLocal(resultType.IsValueType ? resultType : typeof(IntPtr));
            bodyBuilder.Emit(OpCodes.Stloc, result);
            bodyBuilder.Emit(OpCodes.Ldarg, (short)resultArgument);
            bodyBuilder.Emit(OpCodes.Ldloc, result);
            if (resultIsStruct)
            {
                bodyBuilder.Emit(OpCodes.Ldc_I4, TrampolineHelpers.ValueSize(resultType));
                bodyBuilder.Emit(OpCodes.Cpblk);
            }
            else if (resultType.IsValueType)
            {
                bodyBuilder.Emit(OpCodes.Stobj, resultType);
            }
            else
            {
                bodyBuilder.Emit(OpCodes.Call, typeof(IL2CPP).GetMethod(nameof(IL2CPP.WriteByRef))!);
            }
        }
        else if (returnType != typeof(void))
        {
            returnLocal = bodyBuilder.DeclareLocal(returnType);
            bodyBuilder.Emit(OpCodes.Stloc, returnLocal);
        }

        var exceptionLocal = bodyBuilder.DeclareLocal(typeof(Exception));
        bodyBuilder.BeginCatchBlock(typeof(Exception));
        bodyBuilder.Emit(OpCodes.Stloc, exceptionLocal);
        bodyBuilder.Emit(OpCodes.Ldstr, "Exception in IL2CPP-to-Managed trampoline, not passing it to il2cpp: ");
        bodyBuilder.Emit(OpCodes.Ldloc, exceptionLocal);
        bodyBuilder.Emit(OpCodes.Callvirt, typeof(object).GetMethod(nameof(ToString))!);
        bodyBuilder.Emit(OpCodes.Call,
            typeof(string).GetMethod(nameof(string.Concat), new[] { typeof(string), typeof(string) })!);
        bodyBuilder.Emit(OpCodes.Call, typeof(DelegateSupport).GetMethod(nameof(LogError), BindingFlags.Static | BindingFlags.NonPublic)!);

        bodyBuilder.EndExceptionBlock();

        // The buffer pointer is also the return value
        if (returnsBuffer)
            bodyBuilder.Emit(OpCodes.Ldarg_0);
        else if (returnLocal != null)
            bodyBuilder.Emit(OpCodes.Ldloc, returnLocal);
        bodyBuilder.Emit(OpCodes.Ret);

        return trampoline.CreateDelegate(ourDelegateTypes.GetOrAdd(signature,
            (signature, managedMethodInner) => CreateDelegateType(managedMethodInner, signature, returnType, parameterTypes.ToArray()), managedMethod));
    }

    private static void LogError(string message)
    {
        Logger.Instance.LogError("{Message}", message);
    }

    public static TIl2Cpp? ConvertDelegate<TIl2Cpp>(Delegate @delegate) where TIl2Cpp : Il2CppObjectBase
    {
        if (@delegate == null)
            return null;

        if (@delegate.HasSingleTarget)
        {
            var key = (@delegate.Method, typeof(TIl2Cpp));
            var byMethod = @delegate.Target == null
                ? ConvertedStatic
                : ConvertedByTarget.GetValue(@delegate.Target, static _ => new ConcurrentDictionary<(MethodInfo, Type), Conversion>());
            return byMethod.GetOrAdd(key, static _ => new Conversion()).GetOrCreate(@delegate, ConvertDelegateUncached<TIl2Cpp>);
        }

        var converted = ConvertedDelegates.GetValue(@delegate, static _ => new ConcurrentDictionary<Type, Conversion>());
        return converted.GetOrAdd(typeof(TIl2Cpp), static _ => new Conversion()).GetOrCreate(@delegate, CombineConverted<TIl2Cpp>);
    }

    /// <summary>
    ///     Convert the handlers one by one, so il2cpp can remove a single handler out of several that were added together
    /// </summary>
    private static TIl2Cpp CombineConverted<TIl2Cpp>(Delegate @delegate) where TIl2Cpp : Il2CppObjectBase
    {
        Il2CppSystem.Delegate? combined = null;
        foreach (var single in @delegate.GetInvocationList())
            combined = Il2CppSystem.Delegate.Combine(combined, ConvertDelegate<TIl2Cpp>(single)!.Cast<Il2CppSystem.Delegate>());

        return combined!.Cast<TIl2Cpp>();
    }

    /// <summary>
    ///     The il2cpp delegate of one managed delegate, known for as long as the game or a wrapper holds it. It keeps
    ///     the handler's target alive and the target keeps this entry, so a strong reference here would leak all three
    /// </summary>
    private sealed class Conversion
    {
        private nint myWeakHandle;

        public TIl2Cpp GetOrCreate<TIl2Cpp>(Delegate source, Func<Delegate, TIl2Cpp> convert) where TIl2Cpp : Il2CppObjectBase
        {
            // Two il2cpp delegates of one handler would not be equal, so only one thread converts it
            lock (this)
            {
                if (myWeakHandle != 0)
                {
                    var existing = IL2CPP.il2cpp_gchandle_get_target(myWeakHandle);
                    if (existing != IntPtr.Zero)
                        return Il2CppObjectPool.Get<TIl2Cpp>(existing);

                    IL2CPP.il2cpp_gchandle_free(myWeakHandle);
                    myWeakHandle = 0;
                }

                var converted = convert(source);
                myWeakHandle = IL2CPP.il2cpp_gchandle_new_weakref(converted.Pointer, false);
                return converted;
            }
        }

        ~Conversion()
        {
            if (myWeakHandle != 0)
                IL2CPP.il2cpp_gchandle_free(myWeakHandle);
        }
    }

    // What a conversion needs that depends only on the managed and il2cpp delegate types
    private sealed class ConversionPlan
    {
        public IntPtr ClassPointer;
        public Il2CppSystem.Reflection.MethodInfo NativeInvokeMethod = null!;
        public IntPtr MethodInfo;
        public IntPtr MethodPointer;
        public IntPtr NativeConstructor;
    }

    // The checks and il2cpp reflection behind a plan cost several microseconds, so each pair is planned once. Its
    // native MethodInfo is shared by every conversion where each used to allocate one.
    private static readonly ConcurrentDictionary<(Type Managed, Type Native), ConversionPlan> ConversionPlans = new();

    // Activator searched for this constructor on every conversion
    private static class DelegateConstructor<TIl2Cpp>
    {
        public static readonly Func<Object, IntPtr, TIl2Cpp> Create = Build();

        private static Func<Object, IntPtr, TIl2Cpp> Build()
        {
            var target = Expression.Parameter(typeof(Object));
            var method = Expression.Parameter(typeof(IntPtr));
            var constructor = typeof(TIl2Cpp).GetConstructor([typeof(Object), typeof(IntPtr)])!;
            return Expression.Lambda<Func<Object, IntPtr, TIl2Cpp>>(Expression.New(constructor, target, method), target, method)
                .Compile();
        }
    }

    // A delegate over a game method becomes the il2cpp delegate the game's own code would make for it: the real target and
    // the method a call through the wrapper would run. il2cpp compares delegates by target and method, so
    // `gameEvent -= obj.GameMethod` removes a handler the game added itself, and the game can remove one a plugin
    // added. An injected class's overrides count as game methods here. Anything else of a plugin keeps the trampoline.
    private static unsafe IntPtr TryCreateGameMethodDelegate(Delegate @delegate, ConversionPlan plan)
    {
        if (!UnityVersionHandler.MustUseDelegateConstructor || plan.NativeConstructor == IntPtr.Zero)
            return IntPtr.Zero;

        var methodInfo = GameMethods.GetOrAdd(@delegate.Method, static method => FindGameMethod(method));
        if (methodInfo == IntPtr.Zero || !PassesStructsAlike(@delegate))
            return IntPtr.Zero;

        // A static method has a target as well when it is closed over its first argument, as an extension method is
        var target = IntPtr.Zero;
        if (@delegate.Target != null)
        {
            // A struct target keeps the trampoline, which already handles it, this path is for class targets
            if (@delegate.Target is not Il2CppObjectBase targetObject || targetObject is Il2CppSystem.ValueType)
                return IntPtr.Zero;
            target = targetObject.Pointer;
        }

        if (!@delegate.Method.IsStatic)
        {
            if (target == IntPtr.Zero)
                return IntPtr.Zero;
            // What the wrapper itself calls: the override, or on an injected object the named method, so `base.Method` stays a base call
            methodInfo = IL2CPP.ResolveVirtualMethod(target, methodInfo);
        }

        var result = IL2CPP.il2cpp_object_new(plan.ClassPointer);
        var arguments = stackalloc void*[2];
        arguments[0] = (void*)target;
        arguments[1] = &methodInfo;
        var exception = IntPtr.Zero;
        IL2CPP.il2cpp_runtime_invoke(plan.NativeConstructor, result, arguments, ref exception);
        Il2CppException.RaiseExceptionIfNecessary(exception);
        return result;
    }

    // A struct wrapper is a class, so C# lets a method taking or returning Object stand in for one that uses the struct.
    // il2cpp passes the struct's bytes there instead of an object, only the trampoline boxes them.
    private static bool PassesStructsAlike(Delegate @delegate)
    {
        var invoke = @delegate.GetType().GetMethod("Invoke")!;
        var declaredParameters = invoke.GetParameters();
        var actualParameters = @delegate.Method.GetParameters();
        // The first argument of a closed static method is the target, the delegate does not pass it
        var bound = actualParameters.Length - declaredParameters.Length;
        return Alike(invoke.ReturnType, @delegate.Method.ReturnType) &&
               declaredParameters.Zip(actualParameters.Skip(bound)).All(static pair => Alike(pair.First.ParameterType, pair.Second.ParameterType));

        static bool Alike(Type declared, Type actual)
        {
            return declared == actual || (!TrampolineHelpers.IsWrappedStruct(declared) && !TrampolineHelpers.IsWrappedStruct(actual));
        }
    }

    // Looked up once per managed method, zero for anything il2cpp has no method of its own for
    private static readonly ConcurrentDictionary<MethodInfo, IntPtr> GameMethods = new();

    private static IntPtr FindGameMethod(MethodInfo method)
    {
        // The field lookup reads the method's IL: dynamic methods have no declaring type, extern and abstract ones no body
        if (method.DeclaringType == null || method.ContainsGenericParameters || method.GetMethodBody() == null)
            return IntPtr.Zero;

        if (ClassInjector.InjectedVirtualMethods.TryGetValue(method, out var injected))
            return injected;

        // A plugin method that runs the game's own body loads the same field, yet it is not the game method
        if (!ClassInjector.IsGeneratedType(method.DeclaringType))
            return IntPtr.Zero;

        var methodInfoField = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
        return methodInfoField == null ? IntPtr.Zero : (IntPtr)methodInfoField.GetValue(null)!;
    }

    private static TIl2Cpp ConvertDelegateUncached<TIl2Cpp>(Delegate @delegate) where TIl2Cpp : Il2CppObjectBase
    {
        var plan = ConversionPlans.GetOrAdd((@delegate.GetType(), typeof(TIl2Cpp)),
            static key => CreateConversionPlan(key.Managed, key.Native));

        var native = TryCreateGameMethodDelegate(@delegate, plan);
        if (native != IntPtr.Zero)
            return new Il2CppSystem.Delegate(native).Cast<TIl2Cpp>();

        // Only the il2cpp object holds the managed delegate. This wrapper roots that object, so the delegate must not
        // reference the wrapper or neither side could ever be collected
        var delegateReference = new Il2CppToMonoDelegateReference(ClassInjector.DerivedConstructorPointer<Il2CppToMonoDelegateReference>());
        ClassInjector.AssignGcHandle(delegateReference.Pointer, GCHandle.Alloc(@delegate));

        Il2CppSystem.Delegate converted;
        if (UnityVersionHandler.MustUseDelegateConstructor)
            converted = DelegateConstructor<TIl2Cpp>.Create(delegateReference, plan.MethodInfo).Cast<Il2CppSystem.Delegate>();
        else
            converted = new Il2CppSystem.Delegate(IL2CPP.il2cpp_object_new(plan.ClassPointer));

        converted.method_ptr = plan.MethodPointer;
        converted.method_info = plan.NativeInvokeMethod; // todo: is this truly a good hack?
        converted.method = plan.MethodInfo;
        converted.m_target = delegateReference;

        if (UnityVersionHandler.MustUseDelegateConstructor)
        {
            // U2021.2.0+ hack in case the constructor did the wrong thing anyway
            converted.invoke_impl = converted.method_ptr;
            converted.method_code = delegateReference.Pointer;
        }

        GC.KeepAlive(delegateReference);
        return converted.Cast<TIl2Cpp>();
    }

    private static ConversionPlan CreateConversionPlan(Type managedDelegateType, Type il2CppDelegateClrType)
    {
        if (!typeof(Il2CppSystem.Delegate).IsAssignableFrom(il2CppDelegateClrType))
            throw new ArgumentException($"{il2CppDelegateClrType} is not a delegate");

        var managedInvokeMethod = managedDelegateType.GetMethod("Invoke")!;
        var parameterInfos = managedInvokeMethod.GetParameters();
        foreach (var parameterInfo in parameterInfos)
        {
            var parameterType = parameterInfo.ParameterType;
            if (parameterType.IsGenericParameter)
                throw new ArgumentException(
                    $"Delegate has unsubstituted generic parameter ({parameterType}) which is not supported");
        }

        var classTypePtr = Il2CppClassPointerStore.GetNativeClassPointer(il2CppDelegateClrType);
        if (classTypePtr == IntPtr.Zero)
            throw new ArgumentException($"Type {il2CppDelegateClrType} has uninitialized class pointer");

        if (Il2CppClassPointerStore<Il2CppToMonoDelegateReference>.NativeClassPtr == IntPtr.Zero)
            ClassInjector.RegisterTypeInIl2Cpp<Il2CppToMonoDelegateReference>();

        var il2CppDelegateType = Il2CppSystem.Type.internal_from_handle(IL2CPP.il2cpp_class_get_type(classTypePtr));
        var nativeDelegateInvokeMethod = il2CppDelegateType.GetMethod("Invoke");

        var nativeParameters = nativeDelegateInvokeMethod.GetParameters();
        if (nativeParameters.Count != parameterInfos.Length)
            throw new ArgumentException(
                $"Managed delegate has {parameterInfos.Length} parameters, native has {nativeParameters.Count}, these should match");

        for (var i = 0; i < nativeParameters.Count; i++)
        {
            var nativeType = nativeParameters[i].ParameterType;
            var managedType = parameterInfos[i].ParameterType;

            if (nativeType.IsPrimitive || managedType.IsPrimitive)
            {
                if (nativeType.FullName != managedType.FullName)
                    throw new ArgumentException(
                        $"Parameter type mismatch at parameter {i}: {nativeType.FullName} != {managedType.FullName}");

                continue;
            }

            var classPointerFromManagedType = Il2CppClassPointerStore.GetNativeClassPointer(managedType);

            var classPointerFromNativeType = IL2CPP.il2cpp_class_from_type(nativeType._impl.value);

            if (classPointerFromManagedType != classPointerFromNativeType)
                throw new ArgumentException(
                    $"Parameter type at {i} has mismatched native type pointers; types: {nativeType.FullName} != {managedType.FullName}");

            if (nativeType.IsByRef || managedType.IsByRef)
                throw new ArgumentException($"Parameter at {i} is passed by reference, this is not supported");
        }

        var signature = new MethodSignature(nativeDelegateInvokeMethod, true);
        var managedTrampoline =
            GetOrCreateNativeToManagedTrampoline(signature, FindSharedInvoke(il2CppDelegateClrType, nativeDelegateInvokeMethod), managedInvokeMethod);

        var methodInfo = UnityVersionHandler.NewMethod();
        methodInfo.MethodPointer = Marshal.GetFunctionPointerForDelegate(managedTrampoline);
        methodInfo.ParametersCount = (byte)parameterInfos.Length;
        methodInfo.Slot = ushort.MaxValue;
        methodInfo.IsMarshalledFromNative = true;

        return new ConversionPlan
        {
            ClassPointer = classTypePtr,
            NativeInvokeMethod = nativeDelegateInvokeMethod,
            MethodInfo = methodInfo.Pointer,
            MethodPointer = methodInfo.MethodPointer,
            NativeConstructor = IL2CPP.il2cpp_class_get_method_from_name(classTypePtr, ".ctor", 2),
        };
    }

    private readonly struct NativeSignature(Type[] types) : IEquatable<NativeSignature>
    {
        // The return type, then every parameter type
        public Type[] Types => types;

        public bool Equals(NativeSignature other) => types.AsSpan().SequenceEqual(other.Types);

        public override bool Equals(object obj) => obj is NativeSignature other && Equals(other);

        public override int GetHashCode()
        {
            var hashCode = new HashCode();
            foreach (var type in types)
                hashCode.Add(type);
            return hashCode.ToHashCode();
        }
    }

    internal class MethodSignature : IEquatable<MethodSignature>
    {
        public readonly bool ConstructedFromNative;
        public readonly bool HasThis;
        public readonly bool HasReturnBuffer;
        private readonly int _hashCode;

        // The return type, the declaring type when there is a this, then every parameter type. il2cpp types are
        // kept as their class pointers, which are unique per type.
        private readonly object[] _types;

        public MethodSignature(Il2CppSystem.Reflection.MethodInfo methodInfo, bool hasThis)
        {
            HasThis = hasThis;
            ConstructedFromNative = true;

            List<object> types = [methodInfo.ReturnType.Pointer];
            if (hasThis) types.Add(methodInfo.DeclaringType.Pointer);
            foreach (var parameterInfo in methodInfo.GetParameters())
                types.Add(parameterInfo.ParameterType.Pointer);

            _types = types.ToArray();
            _hashCode = HashTypes(_types, false);
        }

        public MethodSignature(MethodInfo methodInfo, bool hasThis)
        {
            HasThis = hasThis;
            ConstructedFromNative = false;
            HasReturnBuffer = TrampolineHelpers.NeedsReturnBuffer(methodInfo.ReturnType);

            List<object> types = [methodInfo.ReturnType.NativeType()];
            if (hasThis) types.Add(methodInfo.DeclaringType.NativeType());
            foreach (var parameterInfo in methodInfo.GetParameters())
                types.Add(parameterInfo.ParameterType.NativeType());

            _types = types.ToArray();
            _hashCode = HashTypes(_types, HasReturnBuffer);
        }

        private static int HashTypes(object[] types, bool hasReturnBuffer)
        {
            var hashCode = new HashCode();
            hashCode.Add(hasReturnBuffer);
            foreach (var type in types)
                hashCode.Add(type);
            return hashCode.ToHashCode();
        }

        public override int GetHashCode()
        {
            return _hashCode;
        }

        public bool Equals(MethodSignature other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return _hashCode == other._hashCode && HasThis == other.HasThis && HasReturnBuffer == other.HasReturnBuffer &&
                   ConstructedFromNative == other.ConstructedFromNative && _types.AsSpan().SequenceEqual(other._types);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((MethodSignature)obj);
        }

        public static bool operator ==(MethodSignature left, MethodSignature right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(MethodSignature left, MethodSignature right)
        {
            return !Equals(left, right);
        }
    }

    // The il2cpp target of a converted delegate. Its handle holds the managed delegate itself, not a wrapper, and is
    // freed when il2cpp collects the target. The native MethodInfo belongs to the conversion plan and is shared
    private class Il2CppToMonoDelegateReference : Object
    {
        public Il2CppToMonoDelegateReference(IntPtr obj0) : base(obj0)
        {
        }
    }
}
