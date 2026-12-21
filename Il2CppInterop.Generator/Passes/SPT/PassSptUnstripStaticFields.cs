using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Il2CppInterop.Common;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.Utils;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Generator.Passes.SPT;

// SPT addition. A static field il2cpp removed has no storage left, so it lives in a managed class nested in its type.
// A class of its own keeps a failing initializer away from the methods that never needed the field
public static class PassSptUnstripStaticFields
{
    private const string HolderName = "RestoredStatics";

    public static void DoPass(RewriteGlobalContext context)
    {
        Dictionary<string, RemovedFields> pending = [];
        foreach (var unityAssembly in context.UnityAssemblies.Assemblies)
        {
            var processedAssembly = context.TryGetAssemblyByName(unityAssembly.Name);
            if (processedAssembly == null)
                continue;

            foreach (var unityType in unityAssembly.ManifestModule!.GetAllTypes())
            {
                var processedType = processedAssembly.TryGetTypeByName(unityType.FullName);
                if (processedType == null || unityType.IsEnum || unityType.GenericParameters.Count > 0)
                    continue;

                var fields = unityType.Fields.Where(it => IsRemoved(it, processedType)).ToList();
                if (fields.Count > 0 && !pending.ContainsKey(unityType.FullName))
                    pending.Add(unityType.FullName, new RemovedFields(unityType, processedType, fields, processedAssembly.Imports));
            }
        }

        var total = pending.Values.Sum(it => it.Fields.Count);
        var restored = 0;
        while (pending.Count > 0)
            restored += RestoreWithDependencies(pending.Keys.First(), pending);

        Logger.Instance.LogInformation("Restored {Restored} static fields, {Refused} have no usable type or initializer", restored, total - restored);
    }

    internal static FieldDefinition? Find(TypeDefinition type, string? name) =>
        type.NestedTypes.FirstOrDefault(it => it.Name == HolderName)?.Fields.FirstOrDefault(it => it.Name == name);

    private static bool IsRemoved(FieldDefinition field, TypeRewriteContext processedType) =>
        field.IsStatic && !field.IsLiteral && !field.HasFieldRva && processedType.Fields.All(it => it.OriginalField.Name != field.Name);

    // An initializer can read the removed fields of another type, which have to exist by then
    private static int RestoreWithDependencies(string typeName, Dictionary<string, RemovedFields> pending)
    {
        if (!pending.TryGetValue(typeName, out var removed))
            return 0;

        pending.Remove(typeName);
        var restored = 0;
        foreach (var instruction in FindInitializer(removed.UnityType)?.Instructions.ToArray() ?? [])
        {
            if (instruction.Operand is IFieldDescriptor { DeclaringType: { } declarer })
                restored += RestoreWithDependencies(declarer.FullName, pending);
        }

        return restored + Restore(removed.UnityType, removed.ProcessedType, removed.Fields, removed.Imports);
    }

    private static CilMethodBody? FindInitializer(TypeDefinition type) =>
        type.Methods.FirstOrDefault(it => it is { IsConstructor: true, IsStatic: true })?.CilMethodBody;

    private static int Restore(TypeDefinition unityType, TypeRewriteContext processedType, List<FieldDefinition> fields, RuntimeAssemblyReferences imports)
    {
        Dictionary<string, TypeSignature> types = [];
        foreach (var field in fields)
        {
            var type = Pass80UnstripMethods.ResolveTypeInNewAssemblies(processedType.AssemblyContext.GlobalContext, field.Signature!.FieldType, imports);
            // The engine or a removed method would have to call a delegate kept here, so a subscriber would wait forever
            if (type == null || IsDelegate(type) || field.CustomAttributes.Any(it => it.Constructor?.DeclaringType?.Name == "ThreadStaticAttribute"))
                continue;

            types.Add(field.Name!, type);
        }

        var initializer = FindInitializer(unityType);
        var statements = initializer == null ? [] : SplitStatements(initializer, unityType);
        if (statements == null)
        {
            foreach (var name in initializer!.Instructions.Select(it => StaticFieldName(it, unityType)).OfType<string>())
                types.Remove(name);
            statements = [];
        }

        // Dropping a field can break the initializer of another one, so every round starts over with what is left
        while (types.Count > 0)
        {
            var holder = CreateHolder(types, imports);
            processedType.NewType.NestedTypes.Add(holder);
            var needed = statements.Where(it => it.Assigned.Any(types.ContainsKey)).ToList();
            var broken = needed.FirstOrDefault(it => !it.Assigned.All(types.ContainsKey) || Translate(it.Instructions, holder, processedType, imports) == null);
            if (broken == null && AddInitializer(needed, holder, types, processedType, imports))
            {
                AddProperties(fields, holder, processedType.NewType);
                return types.Count;
            }

            processedType.NewType.NestedTypes.Remove(holder);
            if (broken == null)
                return 0;

            foreach (var name in broken.Assigned)
            {
                Logger.Instance.LogTrace("Static field {UnityType}::{Field} was not restored, its initializer failed at {Failure}", unityType.FullName, name, UnstripTranslator.LastFailure);
                types.Remove(name);
            }
        }

        return 0;
    }

    private static bool IsDelegate(TypeSignature type) =>
        type.Resolve()?.BaseType?.FullName is "System.MulticastDelegate" or "Il2CppSystem.MulticastDelegate";

    private static TypeDefinition CreateHolder(Dictionary<string, TypeSignature> types, RuntimeAssemblyReferences imports)
    {
        var holder = new TypeDefinition(null, HolderName,
            TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            imports.Module.Object().ToTypeDefOrRef());
        foreach (var field in types)
            holder.Fields.Add(new FieldDefinition(field.Key, FieldAttributes.Public | FieldAttributes.Static, new FieldSignature(field.Value)));

        return holder;
    }

    private static bool AddInitializer(List<Statement> statements, TypeDefinition holder, Dictionary<string, TypeSignature> types,
        TypeRewriteContext processedType, RuntimeAssemblyReferences imports)
    {
        var initializer = Translate(statements.SelectMany(it => it.Instructions), holder, processedType, imports);
        if (initializer == null)
            return false;

        var instructions = initializer.CilMethodBody!.Instructions;
        foreach (var field in holder.Fields.Where(it => types[it.Name!].IsWrappedStruct()))
        {
            instructions.Insert(0, OpCodes.Stsfld, field);
            instructions.Insert(0, OpCodes.Newobj, imports.Module.DefaultImporter.ImportMethod(
                ReferenceCreator.CreateInstanceMethodReference(".ctor", imports.Module.Void(), types[field.Name!].ToTypeDefOrRef())));
        }

        if (instructions.Count > 1)
            holder.Methods.Add(initializer);
        return true;
    }

    private static MethodDefinition? Translate(IEnumerable<CilInstruction> source, TypeDefinition holder, TypeRewriteContext processedType,
        RuntimeAssemblyReferences imports)
    {
        var original = new MethodDefinition("Initialize", MethodAttributes.Static, MethodSignature.CreateStatic(imports.Module.Void()));
        original.CilMethodBody = new CilMethodBody { InitializeLocals = true };
        Dictionary<CilLocalVariable, CilLocalVariable> locals = [];
        foreach (var instruction in source)
        {
            var operand = instruction.Operand;
            if (operand is CilLocalVariable local)
            {
                if (!locals.TryGetValue(local, out var copy))
                {
                    copy = new CilLocalVariable(local.VariableType);
                    original.CilMethodBody.LocalVariables.Add(copy);
                    locals.Add(local, copy);
                }

                operand = copy;
            }

            original.CilMethodBody.Instructions.Add(new CilInstruction(instruction.OpCode, operand));
        }

        original.CilMethodBody.Instructions.Add(OpCodes.Ret);

        var target = new MethodDefinition(".cctor",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RuntimeSpecialName,
            MethodSignature.CreateStatic(imports.Module.Void()));
        holder.Methods.Add(target);
        var translated = UnstripTranslator.TranslateMethod(original, target, processedType, imports);
        holder.Methods.Remove(target);
        return translated ? target : null;
    }

    private static List<Statement>? SplitStatements(CilMethodBody body, TypeDefinition type)
    {
        body.Instructions.ExpandMacros();
        if (body.ExceptionHandlers.Count > 0 || body.Instructions.Any(it => it.IsBranch() || it.OpCode.Code == CilCode.Switch))
            return null;

        List<Statement> statements = [];
        List<CilInstruction> current = [];
        var depth = 0;
        foreach (var instruction in body.Instructions)
        {
            if (instruction.OpCode.Code == CilCode.Ret)
                break;

            current.Add(instruction);
            depth += instruction.GetStackPushCount() - instruction.GetStackPopCount(body);
            // A struct built in a local spans several statements and ends with the store to its field
            if (depth != 0 || (instruction.OpCode.Code != CilCode.Stsfld && current.Any(it => it.Operand is CilLocalVariable)))
                continue;

            var stored = current.Where(it => it.OpCode.Code == CilCode.Stsfld).Select(it => StaticFieldName(it, type)).OfType<string>().ToList();
            if (stored.Count == 0)
                stored = current.Select(it => StaticFieldName(it, type)).OfType<string>().Distinct().ToList();
            statements.Add(new Statement(current, stored));
            current = [];
        }

        return statements;
    }

    private static string? StaticFieldName(CilInstruction instruction, TypeDefinition type) =>
        instruction.OpCode.Code is CilCode.Ldsfld or CilCode.Ldsflda or CilCode.Stsfld && instruction.Operand is IFieldDescriptor field &&
        field.DeclaringType?.FullName == type.FullName
            ? field.Name?.Value
            : null;

    private static void AddProperties(List<FieldDefinition> fields, TypeDefinition holder, TypeDefinition type)
    {
        foreach (var field in holder.Fields)
        {
            var name = field.Name!.Value;
            if (!fields.Single(it => it.Name == name).IsPublic || type.IsInterface || type.Fields.Any(it => it.Name == name) ||
                type.Methods.Any(it => it.Name == name || it.Name == $"get_{name}") || type.Properties.Any(it => it.Name == name) ||
                type.NestedTypes.Any(it => it.Name == name))
                continue;

            var fieldType = field.Signature!.FieldType;
            var getter = new MethodDefinition($"get_{name}",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                MethodSignature.CreateStatic(fieldType));
            getter.CilMethodBody = new CilMethodBody();
            getter.CilMethodBody.Instructions.Add(OpCodes.Ldsfld, field);
            getter.CilMethodBody.Instructions.Add(OpCodes.Ret);
            type.Methods.Add(getter);
            type.Properties.Add(new PropertyDefinition(name, PropertyAttributes.None, PropertySignature.CreateStatic(fieldType)) { GetMethod = getter });
        }
    }

    private sealed record RemovedFields(TypeDefinition UnityType, TypeRewriteContext ProcessedType, List<FieldDefinition> Fields, RuntimeAssemblyReferences Imports);

    private sealed record Statement(List<CilInstruction> Instructions, List<string> Assigned);
}
