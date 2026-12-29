using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Runtime;

namespace Il2CppInterop.Runtime.InteropTypes;

public partial class Il2CppObjectBase : IIl2CppObjectBase
{
    private static readonly MethodInfo _unboxMethod = typeof(Il2CppObjectBase).GetMethod(nameof(Unbox));
    internal bool isWrapped;
    internal WeakReference<Il2CppObjectBase>? poolEntry;

    private nint myGcHandle;

    // The handle is strong and il2cpp's GC never moves objects, so the pointer and class are fixed for the wrapper's life.
    // An injected object has no handle most of the time, see Lifetime for what keeps it alive then
    private IntPtr myPointer;
    private IntPtr myClass;

    // Keep the JIT from compiling the shared constructor body into every wrapper initializer.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public Il2CppObjectBase(IntPtr pointer)
    {
        // No object lives in the first 64 KB. A value there is an int that bound this constructor instead of a numeric one
        if (pointer != IntPtr.Zero && (nuint)pointer < 0x10000)
            throw new ArgumentException($"0x{pointer:X} is not an il2cpp object. An int passed to a {GetType()} constructor binds its pointer " +
                                        "constructor, pass the intended type such as a float", nameof(pointer));
        CreateGCHandle(pointer);
    }

    public IntPtr ObjectClass
    {
        get
        {
            if (myClass == IntPtr.Zero)
                myClass = IL2CPP.il2cpp_object_get_class(Pointer);
            return myClass;
        }
    }

    public IntPtr Pointer
    {
        get
        {
            if (myLifetime < Lifetime.Open)
                return ReopenPointer();
            return myPointer;
        }
    }

    public bool WasCollected
    {
        get
        {
            if (myGcHandle == 0) return myLifetime == Lifetime.None;
            var handleTarget = IL2CPP.il2cpp_gchandle_get_target(myGcHandle);
            if (handleTarget == IntPtr.Zero) return true;
            return false;
        }
    }

    internal void CreateGCHandle(IntPtr objHdl)
    {
        if (objHdl == IntPtr.Zero)
            throw new NullReferenceException();

        // This object already wraps an Il2Cpp object, skip the pointer and let it be GC'd
        if (isWrapped)
            return;

        myGcHandle = IL2CPP.il2cpp_gchandle_new(objHdl, false);
        myPointer = objHdl;
        myLifetime = Lifetime.Open;
        Il2CppObjectPool.Register(this, objHdl);
    }

    public T Cast<T>() where T : class
    {
        return TryCast<T>() ?? throw new InvalidCastException(DescribeCastFailure(typeof(T)));
    }

    // An il2cpp List and an il2cpp array are separate classes, so a cast between them can only fail. A method that
    // returned an array in an older build and returns a List now reaches the mod as this cast, nothing else.
    private string DescribeCastFailure(Type target)
    {
        var name = IL2CPP.il2cpp_class_get_name_(IL2CPP.il2cpp_object_get_class(Pointer));
        var message = $"Can't cast object of type {name} to type {target}";

        if (name.StartsWith("List`1", StringComparison.Ordinal) && IsIl2CppArray(target))
            return message + ". An il2cpp List is not an array, call ToArray() on it first";

        return message;
    }

    private static bool IsIl2CppArray(Type target)
    {
        for (var type = target; type != null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Il2CppArrayBase<>))
                return true;

        return false;
    }

    internal static unsafe T UnboxUnsafe<T>(IntPtr pointer)
    {
        var nestedTypeClassPointer = Il2CppClassPointerStore<T>.NativeClassPtr;
        if (nestedTypeClassPointer == IntPtr.Zero)
            throw new ArgumentException($"{typeof(T)} is not an Il2Cpp reference type");

        // A box of exactly T is the usual case and needs no P/Invoke to prove it
        var ownClass = IL2CPP.il2cpp_object_get_class(pointer);
        if (ownClass != nestedTypeClassPointer && !IL2CPP.il2cpp_class_is_assignable_from(nestedTypeClassPointer, ownClass))
        {
            var nullableValue = IL2CPP.GetNullableValue(pointer, nestedTypeClassPointer);
            if (nullableValue != IntPtr.Zero)
                return Unsafe.AsRef<T>(nullableValue.ToPointer());

            throw new InvalidCastException(
                $"Can't cast object of type {IL2CPP.il2cpp_class_get_name_(ownClass)} to type {typeof(T)}");
        }

        return Unsafe.AsRef<T>(IL2CPP.il2cpp_object_unbox(pointer).ToPointer());
    }

    public T Unbox<T>() where T : unmanaged
    {
        return UnboxUnsafe<T>(Pointer);
    }

    /// <summary>
    ///     Get a copy of the struct in this box when it is exactly the requested struct
    /// </summary>
    /// <param name="value">Copy of the struct, the default value when the object is something else</param>
    /// <returns>True when the object is a boxed T</returns>
    public bool TryUnbox<T>(out T value) where T : unmanaged
    {
        var matches = ObjectClass == Il2CppClassPointerStore<T>.NativeClassPtr;
        value = matches ? Unbox<T>() : default;
        return matches;
    }

    /// <summary>
    /// Wraps a box that was just made for one struct value. Nothing else can hold that box, so a pool lookup would
    /// always miss and leave a dead entry behind.
    /// </summary>
    public static T WrapValueBox<T>(IntPtr box)
    {
        return box == IntPtr.Zero ? default! : InitializerStore<T>.Initializer(box);
    }

    private static readonly Type[] _intPtrTypeArray = { typeof(IntPtr) };
    private static readonly MethodInfo _getUninitializedObject = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.GetUninitializedObject))!;
    private static readonly MethodInfo _getTypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!;
    private static readonly MethodInfo _createGCHandle = typeof(Il2CppObjectBase).GetMethod(nameof(CreateGCHandle), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo _isWrapped = typeof(Il2CppObjectBase).GetField(nameof(isWrapped), BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static class InitializerStore<T>
    {
        private static Func<IntPtr, T>? _initializer;

        private static Func<IntPtr, T> Create()
        {
            var type = Il2CppClassPointerStore<T>.CreatedTypeRedirect ?? typeof(T);
            if (type.IsInterface)
                type = InterfaceProxyType(type);
            // Invalid array element types and non-generic Il2CppArrayBase stay abstract because CreatedTypeRedirect is null
            else if (typeof(Il2CppArrayBase).IsAssignableFrom(type) && type.IsAbstract)
                throw new ArgumentException(
                    $"{type} cannot be instantiated; IL2CPP arrays require an unmanaged value type, string, or IL2CPP object element type");

            var dynamicMethod = new DynamicMethod($"Initializer<{typeof(T).AssemblyQualifiedName}>", type, _intPtrTypeArray);
            dynamicMethod.DefineParameter(0, ParameterAttributes.None, "pointer");

            var il = dynamicMethod.GetILGenerator();

            if (type.GetConstructor(new[] { typeof(IntPtr) }) is { } pointerConstructor)
            {
                // Base case: Il2Cpp constructor => call it directly
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newobj, pointerConstructor);
            }
            else
            {
                // Special case: We have a parameterless constructor
                // However, it could be be user-made or implicit
                // In that case we set the GCHandle and then call the ctor and let GC destroy any objects created by DerivedConstructorPointer

                // var obj = (T)RuntimeHelpers.GetUninitializedObject(type);
                il.Emit(OpCodes.Ldtoken, type);
                il.Emit(OpCodes.Call, _getTypeFromHandle);
                il.Emit(OpCodes.Call, _getUninitializedObject);
                il.Emit(OpCodes.Castclass, type);

                // obj.CreateGCHandle(pointer);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, _createGCHandle);

                // obj.isWrapped = true;
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stfld, _isWrapped);

                var parameterlessConstructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
                if (parameterlessConstructor != null)
                {
                    // obj..ctor();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Call, parameterlessConstructor);
                }
            }

            il.Emit(OpCodes.Ret);

            return dynamicMethod.CreateDelegate<Func<IntPtr, T>>();
        }

        public static Func<IntPtr, T> Initializer => _initializer ??= Create();
    }

    // Generated interfaces nest a proxy class that carries the pointer for values typed by the interface
    internal static Type InterfaceProxyType(Type interfaceType)
    {
        var definition = interfaceType.IsGenericType ? interfaceType.GetGenericTypeDefinition() : interfaceType;
        var proxy = definition.GetNestedType("Il2CppProxy");
        if (proxy == null)
            throw new ArgumentException($"{interfaceType} is not an Il2Cpp interface");
        return interfaceType.IsGenericType ? proxy.MakeGenericType(interfaceType.GetGenericArguments()) : proxy;
    }

    public T? TryCast<T>() where T : class
    {
        var nestedTypeClassPointer = Il2CppClassPointerStore<T>.NativeClassPtr;
        if (nestedTypeClassPointer == IntPtr.Zero)
            throw new ArgumentException($"{typeof(T)} is not an Il2Cpp reference type");

        var ownClass = IL2CPP.il2cpp_object_get_class(Pointer);
        if (ownClass != nestedTypeClassPointer && !IL2CPP.il2cpp_class_is_assignable_from(nestedTypeClassPointer, ownClass))
            return null;

        if (this is T self)
            return self;

        if (typeof(T) == typeof(string))
            return (T)(object)IL2CPP.Il2CppStringToManaged(Pointer)!;

        // The pool also hands back an injected object's managed instance, and a fresh wrapper per cast cost a GC handle and a finalizer
        return Il2CppObjectPool.Get<T>(Pointer);
    }
}
