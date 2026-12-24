using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Runtime;

namespace Il2CppInterop.Runtime;

public static unsafe partial class IL2CPP
{
    /// <summary>
    ///     Call a game method that returns a struct or a primitive, without boxing the result
    /// </summary>
    /// <param name="method">Method to call. The class of a static method has to be initialized already</param>
    /// <param name="obj">Receiver as il2cpp_runtime_invoke takes it, zero for a static method</param>
    /// <param name="args">Argument pointers as il2cpp_runtime_invoke takes them</param>
    /// <param name="result">Storage for the return value. Nothing is written when the method throws</param>
    /// <returns>Exception the method threw, or zero</returns>
    public static IntPtr InvokeValue(IntPtr method, IntPtr obj, void** args, void* result)
    {
        if (!Invoker.IsSupported)
            return Invoker.CallBoxed(method, obj, args, result);

        var exception = IntPtr.Zero;
        try
        {
            Invoker.Call(method, obj, args, result);
        }
        catch (SEHException) when (Invoker.TryGetException(Marshal.GetExceptionPointers(), out exception))
        {
        }

        return exception;
    }

    /// <summary>
    ///     Call a static game method that returns a struct or a primitive, without boxing the result. Runs the static
    ///     constructor of its class first when that did not happen yet
    /// </summary>
    /// <param name="method">Method to call</param>
    /// <param name="args">Argument pointers as il2cpp_runtime_invoke takes them</param>
    /// <param name="result">Storage for the return value. Nothing is written when the method throws</param>
    /// <returns>Exception the method or the static constructor threw, or zero</returns>
    public static IntPtr InvokeStaticValue(IntPtr method, void** args, void* result)
    {
        if (!Invoker.IsSupported)
            return Invoker.CallBoxed(method, IntPtr.Zero, args, result);

        var exception = IntPtr.Zero;
        try
        {
            il2cpp_runtime_class_init(Invoker.ClassOf(method));
            Invoker.Call(method, IntPtr.Zero, args, result);
        }
        catch (SEHException) when (Invoker.TryGetException(Marshal.GetExceptionPointers(), out exception))
        {
        }

        return exception;
    }

    /// <summary>
    ///     Call a game method that returns a type parameter. Structs and primitives are returned without boxing them
    /// </summary>
    /// <param name="method">Method to call</param>
    /// <param name="obj">Receiver as il2cpp_runtime_invoke takes it, zero for a static method</param>
    /// <param name="args">Argument pointers as il2cpp_runtime_invoke takes them</param>
    /// <param name="exception">Exception the method threw, or zero</param>
    /// <typeparam name="T">What the type parameter stands for</typeparam>
    /// <returns>The returned value, default when the method threw</returns>
    public static T? InvokeGeneric<T>(IntPtr method, IntPtr obj, void** args, out IntPtr exception)
    {
        if (typeof(T).IsValueType && GenericReturn<T>.FitsLocal)
        {
            T result = default!;
            exception = obj == IntPtr.Zero
                ? InvokeStaticValue(method, args, Unsafe.AsPointer(ref result))
                : InvokeValue(method, obj, args, Unsafe.AsPointer(ref result));
            return result;
        }

        exception = IntPtr.Zero;
        var returned = il2cpp_runtime_invoke(method, obj, args, ref exception);
        if (exception != IntPtr.Zero)
            return default;

        var value = PointerToValueGeneric<T>(returned, false, true);
        if (typeof(T).IsValueType && returned != IntPtr.Zero)
        {
            uint align = 0;
            GenericReturn<T>.FitsLocal = il2cpp_class_value_size(il2cpp_object_get_class(returned), ref align) <= Unsafe.SizeOf<T>();
        }

        return value;
    }

    // Only a box tells the size the game uses for a T, and making it runs the static constructor of the struct.
    // So the first call for every T makes one, and so does every call for a T that is larger in the game
    private static class GenericReturn<T>
    {
        public static bool FitsLocal;
    }

    private static class Invoker
    {
        private const uint CppExceptionCode = 0xE06D7363;

        // Only MSVC throws reach managed code as an SEHException. Wine is untested, and invokers box the result themselves before metadata 29
        internal static readonly bool IsSupported = OperatingSystem.IsWindows() && Environment.Is64BitProcess &&
                                                    UnityVersionHandler.IsMetadataV29OrHigher && !IsWine();

        private static readonly int ourMethodPointerOffset;
        private static readonly int ourInvokerOffset;
        private static readonly int ourClassOffset;

        static Invoker()
        {
            var layout = UnityVersionHandler.NewMethod();
            ourMethodPointerOffset = (int)((nint)Unsafe.AsPointer(ref layout.MethodPointer) - layout.Pointer);
            ourInvokerOffset = (int)((nint)Unsafe.AsPointer(ref layout.InvokerMethod) - layout.Pointer);
            fixed (void* klass = &layout.Class)
                ourClassOffset = (int)((nint)klass - layout.Pointer);
            Marshal.FreeHGlobal(layout.Pointer);
        }

        internal static IntPtr ClassOf(IntPtr method) => *(IntPtr*)(method + ourClassOffset);

        // The pointers are read on every call because patches can replace them
        internal static void Call(IntPtr method, IntPtr obj, void** args, void* result)
        {
            var invoker = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void**, void*, void>)*(IntPtr*)(method + ourInvokerOffset);
            invoker(*(IntPtr*)(method + ourMethodPointerOffset), method, obj, args, result);
        }

        internal static IntPtr CallBoxed(IntPtr method, IntPtr obj, void** args, void* result)
        {
            var exception = IntPtr.Zero;
            var box = il2cpp_runtime_invoke(method, obj, args, ref exception);
            if (exception != IntPtr.Zero)
                return exception;

            uint align = 0;
            var size = il2cpp_class_value_size(il2cpp_object_get_class(box), ref align);
            Buffer.MemoryCopy((void*)il2cpp_object_unbox(box), result, size, size);
            return IntPtr.Zero;
        }

        // Runs before the native stack unwinds, while the thrown object on it is still there
        internal static bool TryGetException(IntPtr exceptionPointers, out IntPtr exception)
        {
            exception = IntPtr.Zero;
            if (exceptionPointers == IntPtr.Zero)
                return false;

            var record = *(ExceptionRecord**)exceptionPointers;
            if (record->Code != CppExceptionCode || record->ParameterCount < 4)
                return false;

            // A native rethrow carries neither object nor type. il2cpp only does that when a waiting thread is interrupted or aborted
            if (record->ThrowInfo == IntPtr.Zero)
            {
                exception = NewThreadInterruptedException();
                return exception != IntPtr.Zero;
            }

            if (!IsIl2CppExceptionWrapper(record))
                return false;

            exception = *(IntPtr*)record->ThrownObject;
            return true;
        }

        // il2cpp also throws C++ types without a managed exception in them, such as the one that ends its threads.
        // The MSVC type information holds offsets from the image base
        private static bool IsIl2CppExceptionWrapper(ExceptionRecord* record)
        {
            var image = (byte*)record->ImageBase;
            var catchableTypes = image + ((int*)record->ThrowInfo)[3];
            var catchableType = image + ((int*)catchableTypes)[1];
            var typeDescriptor = image + ((int*)catchableType)[1];
            return MemoryMarshal.CreateReadOnlySpanFromNullTerminated(typeDescriptor + 2 * sizeof(IntPtr))
                .SequenceEqual(".?AUIl2CppExceptionWrapper@@"u8);
        }

        private static IntPtr NewThreadInterruptedException()
        {
            fixed (byte* namespaze = "System.Threading"u8)
            fixed (byte* name = "ThreadInterruptedException"u8)
            fixed (byte* message = "Thread was interrupted or aborted while it waited."u8)
                return il2cpp_exception_from_name_msg(il2cpp_get_corlib(), (IntPtr)namespaze, (IntPtr)name, (IntPtr)message);
        }

        private static bool IsWine() => NativeLibrary.TryLoad("ntdll", out var ntdll) && NativeLibrary.TryGetExport(ntdll, "wine_get_version", out _);

        [StructLayout(LayoutKind.Sequential)]
        private struct ExceptionRecord
        {
            public uint Code;
            public uint Flags;
            public IntPtr Next;
            public IntPtr Address;
            public uint ParameterCount;
            public IntPtr MagicNumber;
            public IntPtr ThrownObject;
            public IntPtr ThrowInfo;
            public IntPtr ImageBase;
        }
    }
}
