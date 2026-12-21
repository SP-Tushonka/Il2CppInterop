using AsmResolver.DotNet.Code.Cil;
using AsmResolver.PE.DotNet.Cil;

namespace Il2CppInterop.Generator.Utils;

internal static class StackUses
{
    public static List<StackUse> Find(CilMethodBody body, CilInstruction producer)
    {
        List<StackUse> uses = [];
        HashSet<int> visited = [];
        Stack<StackPath> pending = new();
        pending.Push(new StackPath(body.Instructions.IndexOf(producer) + 1, [0]));
        while (pending.Count > 0)
        {
            var path = pending.Pop();
            if (path.Index >= body.Instructions.Count || !visited.Add(path.Index))
                continue;

            var current = body.Instructions[path.Index];
            var isDup = current.OpCode.Code == CilCode.Dup;
            var popped = isDup ? 0 : current.GetStackPopCount(body);
            var pushed = isDup ? 1 : current.GetStackPushCount();
            List<int> depths = [];
            foreach (var depth in path.Depths)
            {
                if (depth < popped)
                    uses.Add(new StackUse(current, popped - 1 - depth));
                else
                    depths.Add(depth - popped + pushed);
            }

            if (isDup && path.Depths.Contains(0))
                depths.Add(0);
            if (depths.Count == 0)
                continue;

            foreach (var target in BranchTargets(current))
                pending.Push(new StackPath(body.Instructions.IndexOf(target), depths));
            if (current.OpCode.FlowControl is not (CilFlowControl.Branch or CilFlowControl.Return or CilFlowControl.Throw))
                pending.Push(new StackPath(path.Index + 1, depths));
        }

        return uses;
    }

    private static IEnumerable<CilInstruction> BranchTargets(CilInstruction instruction)
    {
        IEnumerable<ICilLabel> labels = instruction.Operand switch
        {
            ICilLabel label => [label],
            IReadOnlyList<ICilLabel> many => many,
            _ => [],
        };
        return labels.OfType<CilInstructionLabel>().Select(it => it.Instruction).OfType<CilInstruction>();
    }

    private readonly record struct StackPath(int Index, List<int> Depths);
}

internal readonly record struct StackUse(CilInstruction Consumer, int Argument);
