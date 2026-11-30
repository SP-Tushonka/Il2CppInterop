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
            if (InjectorHelpers.s_InjectedIndices.TryGetValue(index, out IntPtr classPtr))
                return (Il2CppClass*)classPtr;
            if (InjectorHelpers.s_InjectedClasses.TryGetValue(index, out classPtr))
                return (Il2CppClass*)classPtr;

            return Original(index);
        }

        private readonly Lock _layoutLock = new();
        private long _typeDefStart;
        private long _typeDefStride;
        private IntPtr _tableGlobal;
        private IntPtr _table;
        private IntPtr* _slots;
        private int _slotsUsed = SlotsPerBlock;
        private const int SlotBlockSize = 0x10000;
        private const int SlotsPerBlock = SlotBlockSize / 8;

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

                            // Original(0) and Original(1) just filled the table's first two slots
                            var table = _tableGlobal == IntPtr.Zero ? IntPtr.Zero : *(IntPtr*)_tableGlobal;
                            if (table != IntPtr.Zero && ((Il2CppClass**)table)[0] == first && ((Il2CppClass**)table)[1] == second)
                                _table = table;
                            else if (_tableGlobal != IntPtr.Zero || OperatingSystem.IsWindows())
                                Logger.Instance.LogWarning("The class table of {MethodName} was not found, the runtime may crash formatting the names of injected types",
                                    TargetMethodName);
                        }
                    }
                }

                start = _typeDefStart;
                stride = _typeDefStride;
                return stride > 0;
            }
        }

        // Some callers inline this routine's table read, so on v29 an injected class needs a typedef pointer that decodes
        // to an index whose table slot holds the class. The table is allocated once and never moves, and the index is
        // 32 bit, so a slot within 16 GB of it is reachable.
        internal bool TryCreateSlotToken(IntPtr classPointer, out long token)
        {
            token = 0;
            if (!TryGetTypeDefLayout(out long start, out long stride))
                return false;

            lock (_layoutLock)
            {
                if (_table == IntPtr.Zero)
                    return false;

                if (_slotsUsed == SlotsPerBlock)
                {
                    _slots = (IntPtr*)AllocateNear(_table);
                    if (_slots == null)
                    {
                        _table = IntPtr.Zero;
                        Logger.Instance.LogWarning("No memory was found near the class table, the runtime may crash formatting the names of injected types");
                        return false;
                    }
                    _slotsUsed = 0;
                }

                var slot = _slots + _slotsUsed++;
                // Written before the token is published, since a reader that finds the slot empty reads the typedef
                *slot = classPointer;
                long index = ((long)slot - (long)_table) / IntPtr.Size;
                InjectorHelpers.s_InjectedIndices[(int)index] = classPointer;
                token = start + index * stride;
                return true;
            }
        }

        private static IntPtr AllocateNear(IntPtr target)
        {
            var anchor = (long)target & ~(long)(SlotBlockSize - 1);
            // A margin under the 16 GB an int32 index reaches
            for (long distance = SlotBlockSize; distance < 0x300000000; distance += SlotBlockSize)
            {
                foreach (var candidate in new[] { anchor - distance, anchor + distance })
                {
                    var block = VirtualAlloc((IntPtr)candidate, SlotBlockSize, MemCommitReserve, PageReadWrite);
                    if (block != IntPtr.Zero)
                        return block;
                }
            }

            return IntPtr.Zero;
        }

        // The routine loads the table with mov reg, [rip+x] and indexes it with [reg+index*8]
        private static IntPtr FindTableGlobal(IntPtr code)
        {
            var decoder = Decoder.Create(64, new IL2CPP.UnmanagedCodeReader((byte*)code, 128));
            decoder.IP = (ulong)code;
            var tableRegister = Register.None;
            ulong global = 0;
            while (decoder.LastError == DecoderError.None)
            {
                decoder.Decode(out var instruction);
                if (decoder.LastError != DecoderError.None || instruction.FlowControl == FlowControl.Return ||
                    instruction.Mnemonic == Mnemonic.Int3)
                    break;

                if (tableRegister != Register.None && instruction.OpCount == 2 && instruction.Op1Kind == OpKind.Memory &&
                    instruction.MemoryBase == tableRegister && instruction.MemoryIndexScale == 8)
                    return (IntPtr)global;

                if (instruction.Mnemonic == Mnemonic.Mov && instruction.Op0Kind == OpKind.Register &&
                    instruction.Op0Register.GetSize() == 8 && instruction.Op1Kind == OpKind.Memory && instruction.IsIPRelativeMemoryOperand)
                {
                    tableRegister = instruction.Op0Register;
                    global = instruction.IPRelativeMemoryAddress;
                }
            }

            return IntPtr.Zero;
        }

        private const uint MemCommitReserve = 0x3000;
        private const uint PageReadWrite = 0x04;

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint allocationType, uint protect);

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
                            getTypeInfoFromTypeDefinitionIndex = XrefScannerLowLevel.JumpTargets(getTypeInfoFromTypeDefinitionIndex).Single();
                        }
                    }
                }
            }

            return getTypeInfoFromTypeDefinitionIndex;
        }

        public override IntPtr FindTargetMethod()
        {
            var method = FindGetTypeInfoFromTypeDefinitionIndex();
            // Read before the detour overwrites the entry
            if (method != IntPtr.Zero && UnityVersionHandler.IsMetadataV29OrHigher && OperatingSystem.IsWindows() &&
                RuntimeInformation.ProcessArchitecture == Architecture.X64)
                _tableGlobal = FindTableGlobal(method);
            return method;
        }
    }
}
