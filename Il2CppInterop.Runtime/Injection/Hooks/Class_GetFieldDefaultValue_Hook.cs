using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Iced.Intel;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Extensions;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.FieldInfo;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks
{
    internal unsafe class Class_GetFieldDefaultValue_Hook : Hook<Class_GetFieldDefaultValue_Hook.MethodDelegate>
    {
        public override string TargetMethodName => "Class::GetDefaultFieldValue";
        public override MethodDelegate GetDetour() => Hook;

        public override void TargetMethodNotFound()
        {
            Logger.Instance.LogWarning(
                "Class::GetDefaultFieldValue did not resolve to a function entry; skipping this hook. Injected enum defaults may be unavailable.");
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate byte* MethodDelegate(Il2CppFieldInfo* field, out Il2CppTypeStruct* type);

        private byte* Hook(Il2CppFieldInfo* field, out Il2CppTypeStruct* type)
        {
            if (EnumInjector.GetDefaultValueOverride(field, out IntPtr newDefaultPtr))
            {
                INativeFieldInfoStruct wrappedField = UnityVersionHandler.Wrap(field);
                INativeClassStruct wrappedParent = UnityVersionHandler.Wrap(wrappedField.Parent);
                INativeClassStruct wrappedElementClass = UnityVersionHandler.Wrap(wrappedParent.ElementClass);
                type = wrappedElementClass.ByValArg.TypePointer;
                return (byte*)newDefaultPtr;
            }
            return Original(field, out type);
        }

        private static readonly MemoryUtils.SignatureDefinition[] s_Signatures =
        {
            // Test Game - Unity 2021.3.4 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x48\x89\x5C\x24\x08\x48\x89\x74\x24\x10\x57\x48\x83\xEC\x20\x48\x8B\x79\x10\x48\x8B\xD9\x48\x8B\xF2\x48\x2B\x9F",
                mask = "xxxxxxxxxxxxxx?xxxxxxxxxxxxx",
                xref = false
            },
            // V Rising - Unity 2022.3.23 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x48\x89\x5C\x24\x08\x48\x89\x74\x24\x10\x57\x48\x83\xEC\x40\x48\x8B\x41\x10",
                mask = "xxxxxxxxxxxxxxxxxxx",
                xref = false
            },
            // GTFO - Unity 2019.4.21 (x64)
            // DigitalCraft Dolce 3.1.2 - Unity 2022.3.55 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x48\x89\x5C\x24\x08\x57\x48\x83\xEC\x20\x48\x8B\x41\x10\x48\x8B\xD9\x48\x8B",
                // mask the stack allocation length
                mask = "xxxxxxxxx?xxxxxxxxx",
                xref = false
            },
            // Idle Slayer - Unity 2021.3.17 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x40\x53\x48\x83\xEC\x20\x48\x8B\xDA\xE8\x00\x00\x00\x00\x4C\x8B\xC8\x48\x85\xC0",
                mask = "xxxxxxxxxx????xxxxxx",
                xref = false
            },
            // Evony - Unity 2018.4.0 (x86)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x55\x8B\xEC\x56\xFF\x75\x08\xE8\x00\x00\x00\x00\x8B\xF0\x83\xC4\x04\x85\xF6",
                mask = "xxxxxxxx????xxxxxxx",
                xref = false
            },
            // Idle Slayer - Unity 2021.3.23 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x40\x53\x48\x83\xEC\x20\x48\x8B\xDA\xE8\xCC\xCC\xCC\xCC\x4C",
                mask = "xxxxxxxxxx????x",
                xref = false
            },
            // Deep Dish Dungeon Demo - Unity 6000.3.20 (x64)
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\x48\x89\x5C\x24\x08\x57\x48\x81\xEC\x00\x00\x00\x00\x48\x8B\x41\x10\x48\x8B\xD9\x48\x8B\xFA\x48\x2B\x98",
                // mask the stack allocation length
                mask = "xxxxxxxxx????xxxxxxxxxxxxx",
                xref = false
            }
        };

        private static nint FindClassGetFieldDefaultValueXref(bool forceICallMethod = false)
        {
            nint classGetDefaultFieldValue = 0;
            if (forceICallMethod)
            {
                // MonoField isn't present on 2021.2.0+
                var monoFieldType = InjectorHelpers.Il2CppMscorlib.GetTypesSafe().SingleOrDefault((x) => x.Name is "MonoField");
                if (monoFieldType == null)
                    throw new Exception($"Unity {Il2CppInteropRuntime.Instance.UnityVersion} is not supported at the moment: MonoField isn't present in Il2Cppmscorlib.dll for unity version, unable to fetch icall");

                var monoFieldGetValueInternalThunk = InjectorHelpers.GetIl2CppMethodPointer(monoFieldType.GetMethod(nameof(Il2CppSystem.Reflection.MonoField.GetValueInternal)));
                Logger.Instance.LogTrace("Il2CppSystem.Reflection.MonoField::thunk_GetValueInternal: 0x{MonoFieldGetValueInternalThunkAddress}", monoFieldGetValueInternalThunk.ToInt64().ToString("X2"));

                var monoFieldGetValueInternal = XrefScannerLowLevel.JumpTargets(monoFieldGetValueInternalThunk).Single();
                Logger.Instance.LogTrace("Il2CppSystem.Reflection.MonoField::GetValueInternal: 0x{MonoFieldGetValueInternalAddress}", monoFieldGetValueInternal.ToInt64().ToString("X2"));

                // Field::GetValueObject could be inlined with Field::GetValueObjectForThread
                var fieldGetValueObject = XrefScannerLowLevel.JumpTargets(monoFieldGetValueInternal).Single();
                Logger.Instance.LogTrace("Field::GetValueObject: 0x{FieldGetValueObjectAddress}", fieldGetValueObject.ToInt64().ToString("X2"));

                var fieldGetValueObjectForThread = XrefScannerLowLevel.JumpTargets(fieldGetValueObject).Last();
                Logger.Instance.LogTrace("Field::GetValueObjectForThread: 0x{FieldGetValueObjectForThreadAddress}", fieldGetValueObjectForThread.ToInt64().ToString("X2"));

                var icallTargets = XrefScannerLowLevel.JumpTargets(fieldGetValueObjectForThread).ToArray();
                nint icallPreferred = icallTargets.Length > 2 ? icallTargets[2] : 0;
                classGetDefaultFieldValue = PreferFunctionEntry(icallPreferred, icallTargets);
            }
            else
            {
                var getStaticFieldValueAPI = InjectorHelpers.GetIl2CppExport(nameof(IL2CPP.il2cpp_field_static_get_value));
                Logger.Instance.LogTrace("il2cpp_field_static_get_value: 0x{GetStaticFieldValueApiAddress}", getStaticFieldValueAPI.ToInt64().ToString("X2"));

                var getStaticFieldValue = XrefScannerLowLevel.JumpTargets(getStaticFieldValueAPI).Single();
                Logger.Instance.LogTrace("Field::StaticGetValue: 0x{GetStaticFieldValueAddress}", getStaticFieldValue.ToInt64().ToString("X2"));

                var getStaticFieldValueTargets = XrefScannerLowLevel.JumpTargets(getStaticFieldValue).ToList();

                // Sometimes the compiler can do an optimization and omit 'retn' instruction,
                // which then causes code following to grab wrong function pointer. A correct match should not contain more than 4 jumps
                // This optimization also causes Field::StaticGetValueInternal method to be located right under Field::StaticGetValue method
                // Example: https://discord.com/channels/623153565053222947/754333645199900723/1104817647171932283
                if (getStaticFieldValueTargets.Count > 4)
                    return PreferFunctionEntry(getStaticFieldValueTargets[^2], getStaticFieldValueTargets);

                // On Unity 6000.3+ Field::GetDefaultFieldValue is inlined into Field::StaticGetValue, so the code before the first
                // 'retn' is only the literal field path: Class::GetDefaultFieldValue followed by BlobReader::GetConstantValueFromBlob.
                // Treating the last target as Field::StaticGetValueInternal would hook the middle of the blob reader instead.
                var unityVersion = Il2CppInteropRuntime.Instance.UnityVersion;
                if (getStaticFieldValueTargets.Count == 2 && (unityVersion.Major > 6000 || (unityVersion.Major == 6000 && unityVersion.Minor >= 3)))
                {
                    Logger.Instance.LogTrace("Field::GetDefaultFieldValue is inlined into Field::StaticGetValue");
                    return getStaticFieldValueTargets[0];
                }

                var getStaticFieldValueInternal = getStaticFieldValueTargets[^1];
                Logger.Instance.LogTrace("Field::StaticGetValueInternal: 0x{GetStaticFieldValueInternalAddress}", getStaticFieldValueInternal.ToInt64().ToString("X2"));

                var getStaticFieldValueInternalTargets = XrefScannerLowLevel.JumpTargets(getStaticFieldValueInternal).ToArray();

                if (getStaticFieldValueInternalTargets.Length == 0) return FindClassGetFieldDefaultValueXref(true);

                // Clang lays the literal-field branch out as Class::GetDefaultFieldValue(field, &type) followed by
                // BlobReader::GetConstantValueFromBlob, so the position-based choice below picks the wrong call.
                // The call that receives the address of a stack slot (the 'type' out parameter) is the one we want.
                if (!OperatingSystem.IsWindows())
                {
                    var callWithOutArgument = FindCallWithStackAddressInSecondArgument(getStaticFieldValueInternal);
                    if (callWithOutArgument != 0)
                        return callWithOutArgument;
                }

                nint preferred = getStaticFieldValueInternalTargets.Length == 3
                    ? getStaticFieldValueInternalTargets.Last()
                    : getStaticFieldValueInternalTargets.First();
                classGetDefaultFieldValue = PreferFunctionEntry(preferred, getStaticFieldValueInternalTargets);
            }
            return classGetDefaultFieldValue;
        }

        /// <summary>
        /// Xref walks can yield a jmp into an epilogue, and detouring that aborts the CLR with 0x80131506.
        /// Only hook an address the module's own unwind data calls a function entry.
        /// Follow jmp-rel32 thunks first so export stubs are not treated as the target.
        /// </summary>
        private static nint PreferFunctionEntry(nint preferred, IList<nint> candidates)
        {
            nint hit = AsFunctionEntry(preferred);
            if (hit != 0) return hit;
            if (candidates == null) return 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                hit = AsFunctionEntry(candidates[i]);
                if (hit != 0) return hit;
            }
            return 0;
        }

        /// <summary>
        ///     Find Class::GetFieldDefaultValue as the first direct call of Field::StaticGetValueInternal, which
        ///     il2cpp_field_static_get_value reaches through tail jumps
        /// </summary>
        /// <returns>Address of the call target, or 0 when the chain does not match</returns>
        private static nint FindThroughStaticGetValue()
        {
            if (!InjectorHelpers.TryGetIl2CppExport(nameof(IL2CPP.il2cpp_field_static_get_value), out var function))
                return 0;

            // Field::StaticGetValue sets an argument before its tail jump, so a few plain instructions may come first
            for (var hop = 0; hop < 4; hop++)
            {
                var decoder = DecoderAt(function);
                var next = (nint)0;
                for (var i = 0; i < 4; i++)
                {
                    decoder.Decode(out var instruction);
                    if (instruction.FlowControl == FlowControl.Next)
                        continue;
                    if (instruction.Mnemonic == Mnemonic.Jmp && instruction.Op0Kind == OpKind.NearBranch64)
                        next = (nint)instruction.NearBranch64;
                    break;
                }
                if (next == 0)
                    break;
                function = next;
            }

            var body = DecoderAt(function);
            for (var i = 0; i < 64; i++)
            {
                body.Decode(out var instruction);
                if (instruction.IsInvalid || instruction.FlowControl == FlowControl.Return)
                    return 0;
                if (instruction.Mnemonic == Mnemonic.Call && instruction.Op0Kind == OpKind.NearBranch64)
                    return (nint)instruction.NearBranch64;
            }

            return 0;
        }

        private static Decoder DecoderAt(nint code)
        {
            var decoder = Decoder.Create(64, new IL2CPP.UnmanagedCodeReader((byte*)code, 512));
            decoder.IP = (ulong)code;
            return decoder;
        }

        private static nint AsFunctionEntry(nint ptr)
        {
            ptr = FollowRel32Thunks(ptr);
            if (ptr == 0) return 0;

            // Leaf functions carry no unwind record, so fall back to the alignment guess only when the
            // exception directory has nothing to say about the address.
            switch (MemoryUtils.ClassifyFunctionEntry(InjectorHelpers.Il2CppModule, ptr))
            {
                case MemoryUtils.FunctionEntry.Yes:
                    return ptr;
                case MemoryUtils.FunctionEntry.Interior:
                    return 0;
                default:
                    return (ptr & 0xF) == 0 ? ptr : 0;
            }
        }

        private static unsafe nint FollowRel32Thunks(nint ptr)
        {
            if (ptr == 0) return 0;
            byte* fn = (byte*)ptr;
            for (int hops = 0; hops < 8; hops++)
            {
                if (fn[0] != 0xE9) break;
                fn = fn + 5 + *(int*)(fn + 1);
            }
            return (nint)fn;
        }

        /// <summary>
        /// The target of the only direct call in <paramref name="function"/> (up to its first return) whose second
        /// System V argument (rsi) was just set to the address of a stack slot (lea or mov from rsp/rbp); 0 if there is none or more than one.
        /// </summary>
        private static nint FindCallWithStackAddressInSecondArgument(nint function)
        {
            var decoder = XrefScanner.DecoderForAddress(function);
            nint found = 0;
            var secondArgumentIsStackAddress = false;
            while (true)
            {
                decoder.Decode(out var instruction);
                if (decoder.LastError == DecoderError.NoMoreBytes || instruction.Mnemonic == Mnemonic.Int3 ||
                    instruction.FlowControl == FlowControl.Return)
                    break;

                if (instruction.FlowControl == FlowControl.Call)
                {
                    if (secondArgumentIsStackAddress && instruction.Op0Kind is OpKind.NearBranch32 or OpKind.NearBranch64)
                    {
                        if (found != 0)
                            return 0;
                        found = (nint)instruction.NearBranchTarget;
                    }
                    secondArgumentIsStackAddress = false;
                }
                else if (instruction.Mnemonic == Mnemonic.Lea && instruction.Op0Register == Register.RSI)
                {
                    secondArgumentIsStackAddress = instruction.MemoryBase is Register.RSP or Register.RBP;
                }
                else if (instruction.Mnemonic == Mnemonic.Mov && instruction.Op0Register == Register.RSI &&
                         instruction.Op1Kind == OpKind.Register && instruction.Op1Register is Register.RSP or Register.RBP)
                {
                    // Some clang builds (seen on Linux, Unity 6000.0) pass the address of the slot at [rsp] as "mov rsi, rsp".
                    secondArgumentIsStackAddress = true;
                }
                else if (instruction.FlowControl != FlowControl.Next ||
                         (instruction.Op0Kind == OpKind.Register && instruction.Op0Register.GetFullRegister() == Register.RSI))
                {
                    secondArgumentIsStackAddress = false;
                }
            }
            return found;
        }

        public override IntPtr FindTargetMethod()
        {
            // The byte signatures miss some Unity 6 builds and can match an unrelated function, so the call chain goes first
            if (Il2CppInteropRuntime.Instance.UnityVersion.Major >= 6000)
            {
                var fromCallChain = AsFunctionEntry(FindThroughStaticGetValue());
                if (fromCallChain != 0)
                    return fromCallChain;
            }

            // NOTE: In some cases this pointer will be MetadataCache::GetFieldDefaultValueForField due to Field::GetDefaultFieldValue being
            // inlined but we'll treat it the same even though it doesn't receive the type parameter the RDX register
            // doesn't get cleared so we still get the same parameters
            var classGetDefaultFieldValue = s_Signatures
                .Select(s => MemoryUtils.FindSignatureInModule(InjectorHelpers.Il2CppModule, s))
                .FirstOrDefault(p => p != 0);

            if (classGetDefaultFieldValue == 0)
            {
                Logger.Instance.LogTrace("Couldn't fetch Class::GetDefaultFieldValue with signatures, using method traversal");
                classGetDefaultFieldValue = FindClassGetFieldDefaultValueXref();
            }

            return classGetDefaultFieldValue;
        }
    }
}
