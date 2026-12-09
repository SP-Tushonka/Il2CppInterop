using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Iced.Intel;
using Il2CppInterop.Common;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks
{
    internal unsafe class MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook :
        Hook<MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook.MethodDelegate>
    {
        public override string TargetMethodName => "MetadataCache::GetTypeInfoFromTypeDefinitionIndex";
        public override MethodDelegate GetDetour() => Hook;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate Il2CppClass* MethodDelegate(int index);

        private Il2CppClass* Hook(int index)
        {
            if (InjectorHelpers.s_InjectedClasses.TryGetValue(index, out IntPtr classPtr))
                return (Il2CppClass*)classPtr;
            if (InjectorHelpers.s_InjectedIndices.TryGetValue(index, out classPtr))
                return (Il2CppClass*)classPtr;

            return Original(index);
        }

        private readonly Lock _layoutLock = new();
        private long _typeDefStart;
        private long _typeDefStride;

        // On v29 an Il2CppType holds a typedef pointer, and callers inline (pointer - start) / stride
        // before calling this routine. Typedefs 0 and 1 give the start and stride.
        internal bool TryGetTypeDefLayout(out long start, out long stride)
        {
            lock (_layoutLock)
            {
                if (_typeDefStride == 0)
                {
                    _typeDefStride = -1;
                    if (UnityVersionHandler.IsMetadataV29OrHigher && Original != null)
                    {
                        var first = Original(0);
                        var second = Original(1);
                        if (first != null && second != null)
                        {
                            long a = UnityVersionHandler.Wrap(first).ByValArg.Data.ToInt64();
                            long b = UnityVersionHandler.Wrap(second).ByValArg.Data.ToInt64();
                            if (b > a && b - a < 0x1000)
                            {
                                _typeDefStart = a;
                                _typeDefStride = b - a;
                            }
                        }
                    }
                }

                start = _typeDefStart;
                stride = _typeDefStride;
                return stride > 0;
            }
        }

        private IntPtr* _typeInfoTable;
        private int _typeDefCount;
        private int _injectedCount;
        private int _injectedCapacity;
        private long _injectedTokenStart;
        private long _injectedTokenEnd;

        // Injected classes take the typedef indices after the last real one, in an enlarged copy of the type info table.
        // Type::GetName reads that table inline, so a class missing from it is read from outside the table and crashes.
        internal bool TryAddInjectedClass(IntPtr classPointer, out long token)
        {
            token = 0;
            if (_typeInfoTable == null || !TryGetTypeDefLayout(out long start, out long stride))
                return false;

            lock (_layoutLock)
            {
                if (_typeDefCount == 0 && !TryInitTypeDefCount(start, stride))
                {
                    _typeInfoTable = null;
                    return false;
                }

                if (_injectedCount == _injectedCapacity)
                    GrowTypeInfoTable();

                int index = _typeDefCount + _injectedCount++;
                ((IntPtr*)*_typeInfoTable)[index] = classPointer;
                InjectorHelpers.s_InjectedIndices[index] = classPointer;
                token = start + index * stride;
                Volatile.Write(ref _injectedTokenEnd, token + stride);
                return true;
            }
        }

        internal bool IsInjectedToken(long data) => data >= _injectedTokenStart && data < Volatile.Read(ref _injectedTokenEnd);

        private bool TryInitTypeDefCount(long start, long stride)
        {
            int count = 0;
            foreach (var image in IL2CPP.GetIl2CppImages())
            {
                if (InjectorHelpers.InjectedImage == null || image != (IntPtr)InjectorHelpers.InjectedImage.ImagePointer)
                    count += (int)IL2CPP.il2cpp_image_get_class_count(image);
            }

            var first = Original(0);
            if (count < 2 || ((IntPtr*)*_typeInfoTable)[0] != (IntPtr)first || Original(count - 1) == null)
            {
                Logger.Instance.LogWarning("The type info table did not match {Count} typedefs, so injected type names stay unsupported", count);
                return false;
            }

            _typeDefCount = count;
            _injectedTokenStart = start + count * stride;
            _injectedTokenEnd = _injectedTokenStart;
            return true;
        }

        private void GrowTypeInfoTable()
        {
            int capacity = Math.Max(1024, _injectedCapacity * 2);
            var size = (uint)((_typeDefCount + capacity) * sizeof(IntPtr));
            // il2cpp's allocator, in case il2cpp frees the table at shutdown
            var table = (IntPtr*)IL2CPP.il2cpp_alloc(size);
            NativeMemory.Clear(table, size);
            Buffer.MemoryCopy((void*)*_typeInfoTable, table, size, (_typeDefCount + _injectedCount) * sizeof(IntPtr));
            // The old table is never freed because other threads may still be reading it
            Volatile.Write(ref *_typeInfoTable, (IntPtr)table);
            _injectedCapacity = capacity;
        }

        // The first rip relative load in the routine is the table pointer, checked against typedef 0 before use
        private static IntPtr* FindTypeInfoTable(IntPtr method)
        {
            var decoder = Decoder.Create(64, new IL2CPP.UnmanagedCodeReader((byte*)method, 0x60));
            decoder.IP = (ulong)method;
            while (decoder.LastError == DecoderError.None)
            {
                decoder.Decode(out var instruction);
                if (instruction.Mnemonic == Mnemonic.Ret)
                    break;
                if (instruction.Code == Code.Mov_r64_rm64 && instruction.IsIPRelativeMemoryOperand)
                    return (IntPtr*)instruction.IPRelativeMemoryAddress;
            }
            return null;
        }

        private IntPtr FindGetTypeInfoFromTypeDefinitionIndex(bool forceICallMethod = false)
        {
            IntPtr getTypeInfoFromTypeDefinitionIndex = IntPtr.Zero;

            // il2cpp_image_get_class is added in 2018.3.0f1
            if (Il2CppInteropRuntime.Instance.UnityVersion < new Version(2018, 3, 0) || forceICallMethod)
            {
                // (Kasuromi): RuntimeHelpers.InitializeArray calls an il2cpp icall, proxy function does some magic before it invokes it
                // https://github.com/Unity-Technologies/mono/blob/unity-2018.2/mcs/class/corlib/System.Runtime.CompilerServices/RuntimeHelpers.cs#L53-L54
                IntPtr runtimeHelpersInitializeArray = InjectorHelpers.GetIl2CppMethodPointer(
                    typeof(Il2CppSystem.Runtime.CompilerServices.RuntimeHelpers)
                        .GetMethod("InitializeArray", new Type[] { typeof(Il2CppSystem.Array), typeof(IntPtr) })
                );
                Logger.Instance.LogTrace("Il2CppSystem.Runtime.CompilerServices.RuntimeHelpers::InitializeArray: 0x{RuntimeHelpersInitializeArrayAddress}", runtimeHelpersInitializeArray.ToInt64().ToString("X2"));

                var runtimeHelpersInitializeArrayICall = XrefScannerLowLevel.JumpTargets(runtimeHelpersInitializeArray).Last();
                if (XrefScannerLowLevel.JumpTargets(runtimeHelpersInitializeArrayICall).Count() == 1)
                {
                    // is a thunk function
                    Logger.Instance.LogTrace("RuntimeHelpers::thunk_InitializeArray: 0x{RuntimeHelpersInitializeArrayICallAddress}", runtimeHelpersInitializeArrayICall.ToInt64().ToString("X2"));
                    runtimeHelpersInitializeArrayICall = XrefScannerLowLevel.JumpTargets(runtimeHelpersInitializeArrayICall).Single();
                }

                Logger.Instance.LogTrace("RuntimeHelpers::InitializeArray: 0x{RuntimeHelpersInitializeArrayICallAddress}", runtimeHelpersInitializeArrayICall.ToInt64().ToString("X2"));

                var typeGetUnderlyingType = XrefScannerLowLevel.JumpTargets(runtimeHelpersInitializeArrayICall).ElementAt(1);
                Logger.Instance.LogTrace("Type::GetUnderlyingType: 0x{TypeGetUnderlyingTypeAddress}", typeGetUnderlyingType.ToInt64().ToString("X2"));

                getTypeInfoFromTypeDefinitionIndex = XrefScannerLowLevel.JumpTargets(typeGetUnderlyingType).First();
            }
            else
            {
                var imageGetClassAPI = InjectorHelpers.GetIl2CppExport(nameof(IL2CPP.il2cpp_image_get_class));
                Logger.Instance.LogTrace("il2cpp_image_get_class: 0x{ImageGetClassApiAddress}", imageGetClassAPI.ToInt64().ToString("X2"));

                var imageGetType = XrefScannerLowLevel.JumpTargets(imageGetClassAPI).First();
                Logger.Instance.LogTrace("Image::GetType: 0x{ImageGetTypeAddress}", imageGetType.ToInt64().ToString("X2"));

                var imageGetTypeXrefs = XrefScannerLowLevel.JumpTargets(imageGetType).ToArray();

                if (imageGetTypeXrefs.Length == 0)
                {
                    // (Kasuromi): Image::GetType appears to be inlined in il2cpp_image_get_class on some occasions,
                    // if the unconditional xrefs are 0 then we are in the correct method (seen on unity 2019.3.15)
                    getTypeInfoFromTypeDefinitionIndex = imageGetType;
                }
                else getTypeInfoFromTypeDefinitionIndex = imageGetTypeXrefs[0];

                if ((getTypeInfoFromTypeDefinitionIndex.ToInt64() & 0xF) != 0)
                {
                    Logger.Instance.LogTrace("Image::GetType xref wasn't aligned, attempting to resolve from icall");
                    return FindGetTypeInfoFromTypeDefinitionIndex(true);
                }

                if (imageGetTypeXrefs.Count() > 1 && UnityVersionHandler.IsMetadataV29OrHigher)
                {
                    // (Kasuromi): metadata v29 introduces handles and adds extra calls, a check for unity versions might be necessary in the future

                    Logger.Instance.LogTrace($"imageGetTypeXrefs.Length: {imageGetTypeXrefs.Length}");

                    // If the game is built as IL2CPP Master, GetAssemblyTypeHandle is inlined, xrefs length is 3 and it's the first function call,
                    // if not, it's the last call.
                    var getTypeInfoFromHandle = imageGetTypeXrefs.Length == 2 ? imageGetTypeXrefs.Last() : imageGetTypeXrefs.First();

                    Logger.Instance.LogTrace($"getTypeInfoFromHandle: {getTypeInfoFromHandle:X2}");

                    var getTypeInfoFromHandleXrefs = XrefScannerLowLevel.JumpTargets(getTypeInfoFromHandle).ToArray();

                    // If getTypeInfoFromHandle xrefs is not a single call, it's the function we want, if not, we keep xrefing until we find it
                    if (getTypeInfoFromHandleXrefs.Length != 1)
                    {
                        getTypeInfoFromTypeDefinitionIndex = getTypeInfoFromHandle;
                        Logger.Instance.LogTrace($"Xrefs length was not 1, getTypeInfoFromTypeDefinitionIndex: {getTypeInfoFromTypeDefinitionIndex:X2}");
                    }
                    else
                    {
                        // Two calls, second one (GetIndexForTypeDefinitionInternal) is inlined
                        getTypeInfoFromTypeDefinitionIndex = getTypeInfoFromHandleXrefs.Single();

                        // Xref scanner is sometimes confused about getTypeInfoFromHandle so we walk all the thunks until we hit the big method we need
                        while (XrefScannerLowLevel.JumpTargets(getTypeInfoFromTypeDefinitionIndex).ToArray().Length == 1)
                        {
                            var newTarget = XrefScannerLowLevel.JumpTargets(getTypeInfoFromTypeDefinitionIndex).Single();
                            if (newTarget == getTypeInfoFromTypeDefinitionIndex)
                                break;
                            getTypeInfoFromTypeDefinitionIndex = newTarget;
                        }
                    }
                }
            }

            // On ELF builds (GCC), GetTypeInfoFromHandle stays a function of its own: it turns the handle
            // into an index and tail-jumps to GetTypeInfoFromTypeDefinitionIndex, once from each of its two
            // division paths (64-bit and 32-bit). Image::GetType then has that single callee, so it is what
            // was picked, and the detour got a handle where it expects an index. Follow such a relay, a
            // function whose jumps all go to one target, to that target. MSVC builds emit a single jump
            // and are left as they were.
            while (getTypeInfoFromTypeDefinitionIndex != IntPtr.Zero)
            {
                var targets = XrefScannerLowLevel.JumpTargets(getTypeInfoFromTypeDefinitionIndex).ToArray();
                if (targets.Length < 2 || targets.Distinct().Count() != 1) break;
                var newTarget = targets.FirstOrDefault(x => x != IntPtr.Zero && x != getTypeInfoFromTypeDefinitionIndex);
                if (newTarget == IntPtr.Zero)
                    break;
                Logger.Instance.LogTrace("0x{From} only relays to 0x{To}, following it",
                    getTypeInfoFromTypeDefinitionIndex.ToInt64().ToString("X2"), newTarget.ToInt64().ToString("X2"));
                getTypeInfoFromTypeDefinitionIndex = newTarget;
            }

            return getTypeInfoFromTypeDefinitionIndex;
        }

        public override IntPtr FindTargetMethod()
        {
            var method = FindGetTypeInfoFromTypeDefinitionIndex();
            if (method != IntPtr.Zero && UnityVersionHandler.IsMetadataV29OrHigher && Environment.Is64BitProcess)
                _typeInfoTable = FindTypeInfoTable(method);
            return method;
        }
    }
}
