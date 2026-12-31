using System.Collections;
using Cslive.Ir;

namespace Cslive.Interpretation;

/// <summary>
/// await や yield で中断するときに、再開した後ではもう使われない変数を調べる。
/// 通常のコンパイルでは、中断をまたいで使う変数だけがヒープに残る。解釈実行ではすべての変数がフレームに残るので、
/// 使い終わったものを手放さないと、アプリが参照をなくしたつもりのオブジェクトがいつまでも回収されない。
/// </summary>
internal sealed class SlotLiveness
{
    private readonly IrNode[] _blocks;
    private readonly IrNode[] _regions;
    private readonly int _slotCount;
    private readonly IReadOnlySet<int> _boxed;

    // ブロックごとの、外から受け取った値を使う変数と、値を使う前に必ず代入する変数
    private readonly BitArray[] _used;
    private readonly BitArray[] _assigned;

    // ブロックの先頭で、この後に使われうる変数
    private readonly BitArray[] _live;

    private SlotLiveness(IrNode[] blocks, IrNode[] regions, int slotCount, IReadOnlySet<int> boxed)
    {
        _blocks = blocks;
        _regions = regions;
        _slotCount = slotCount;
        _boxed = boxed;
        _used = Array.ConvertAll(blocks, _ => new BitArray(slotCount));
        _assigned = Array.ConvertAll(blocks, _ => new BitArray(slotCount));
        _live = Array.ConvertAll(blocks, _ => new BitArray(slotCount));
    }

    /// <summary>中断する命令に、そこで手放してよいスロットを書き込む。</summary>
    /// <param name="boxed">箱に入れる変数。箱そのものを手放しても、それを捕捉した関数からは使える。</param>
    public static void Annotate(IrNode[] blocks, IrNode[] regions, int slotCount, IReadOnlySet<int> boxed)
        => new SlotLiveness(blocks, regions, slotCount, boxed).Annotate();

    private void Annotate()
    {
        int[][] successors = Array.ConvertAll(_blocks, x => GetTargets(GetEnd(x)));
        for (int i = 0; i < _blocks.Length; i++)
        {
            FindUses(i, successors);
        }

        int[][] handlers = [.. Enumerable.Range(0, _regions.Length).Select(GetHandlers)];
        for (int i = 0; i < _blocks.Length; i++)
        {
            if (GetEnd(_blocks[i]).Op == Op.EndFinally)
            {
                successors[i] = GetTargetsAfter(GetFinally(GetRegion(i)), successors);
            }
        }

        bool changed;
        do
        {
            changed = false;
            for (int i = _blocks.Length - 1; i >= 0; i--)
            {
                var live = new BitArray(_slotCount);
                foreach (int successor in successors[i])
                {
                    live.Or(_live[successor]);
                }

                live.And(new BitArray(_assigned[i]).Not()).Or(_used[i]);

                // 例外は代入する前にも起きうるので、catch や finally で使う変数は、この中ではずっと使われうる
                foreach (int handler in handlers[GetRegion(i)])
                {
                    live.Or(_live[handler]);
                }

                changed |= new BitArray(live).Xor(_live[i]).HasAnySet();
                _live[i] = live;
            }
        }
        while (changed);

        foreach (IrNode end in _blocks.Select(GetEnd))
        {
            if (end.Op is Op.Await or Op.YieldReturn)
            {
                BitArray live = _live[GetTargets(end)[0]];
                end.Operands[^1] = Enumerable.Range(0, _slotCount).Where(x => !live[x]).ToArray();
            }
        }
    }

    private static IrNode GetEnd(IrNode block) => (IrNode)block.Operands[1]!;

    private int GetRegion(int block) => (int)_blocks[block].Operands[2]!;

    private RegionKind GetKind(int region) => (RegionKind)_regions[region].Operands[0]!;

    private int GetParent(int region) => (int)_regions[region].Operands[1]!;

    private int GetFirst(int region) => (int)_regions[region].Operands[2]!;

    private int GetTry(int region) => (int)_regions[region].Operands[3]!;

    private bool Contains(int region, int inner)
    {
        while (inner >= 0 && inner != region)
        {
            inner = GetParent(inner);
        }

        return inner == region;
    }

    private static int[] GetTargets(IrNode end) => end.Op switch
    {
        Op.Jump => [(int)end.Operands[0]!],
        Op.Branch => [(int)end.Operands[1]!, (int)end.Operands[2]!],
        Op.Await => [(int)end.Operands[2]!],
        Op.YieldReturn => [(int)end.Operands[1]!],
        _ => [],
    };

    /// <summary>領域の中で例外が起きたときや、領域を抜けるときに実行されうる、catch や finally の先頭のブロック。</summary>
    private int[] GetHandlers(int region)
    {
        List<int> handlers = [];
        for (int current = region; current >= 0; current = GetParent(current))
        {
            if (GetKind(current) == RegionKind.Try)
            {
                handlers.AddRange(Enumerable.Range(0, _regions.Length).Where(x => GetTry(x) == current).Select(GetFirst));
            }
        }

        return [.. handlers];
    }

    private int GetFinally(int region)
    {
        while (GetKind(region) is not (RegionKind.Finally or RegionKind.AsyncFinally))
        {
            region = GetParent(region);
        }

        return region;
    }

    /// <summary>finally が終わった後の行き先。try の中から外へ出る分岐の行き先のどれかになる。</summary>
    private int[] GetTargetsAfter(int final, int[][] successors)
    {
        int body = GetTry(final);
        return [.. Enumerable.Range(0, _blocks.Length)
            .Where(x => Contains(body, GetRegion(x)))
            .SelectMany(x => successors[x])
            .Where(x => !Contains(body, GetRegion(x)))
            .Distinct()];
    }

    private void FindUses(int index, int[][] successors)
    {
        IrNode end = GetEnd(_blocks[index]);
        for (int region = 0; region < _regions.Length; region++)
        {
            // 例外などは、catch や finally に入るときにエンジンが代入する。先頭がループで戻ってくる場所になっていれば、入るときとは限らない
            if (GetKind(region) is not (RegionKind.Root or RegionKind.Try) && GetFirst(region) == index
                && !Enumerable.Range(0, _blocks.Length).Any(x => successors[x].Contains(index) && Contains(region, GetRegion(x))))
            {
                Array.ForEach((int[])_regions[region].Operands[5]!, x => _assigned[index][x] = true);
            }
        }

        foreach (IrNode statement in (IrNode[])_blocks[index].Operands[0]!)
        {
            Visit(index, statement);
            foreach (int slot in GetAssigned(statement))
            {
                _assigned[index][slot] = true;
            }
        }

        Visit(index, end);
        if (end.Op == Op.EndFinally && GetFinally(GetRegion(index)) is var final && GetKind(final) == RegionKind.AsyncFinally)
        {
            Array.ForEach((int[])_regions[final].Operands[5]!, x => Use(index, x));
        }
    }

    /// <summary>文を最後まで実行すれば、必ず代入されているスロット。</summary>
    private int[] GetAssigned(IrNode statement) => statement.Op switch
    {
        Op.Assign when IsPlainLocal(statement.Operands[0]) => [(int)((IrNode)statement.Operands[0]!).Operands[0]!],
        Op.LocalFunction when !_boxed.Contains((int)statement.Operands[0]!) => [(int)statement.Operands[0]!],
        Op.Box => (int[])statement.Operands[0]!,
        _ => [],
    };

    /// <summary>箱に入っていない変数。箱に入っているものは、代入するときにも箱が必要になる。</summary>
    private bool IsPlainLocal(object? operand) => operand is IrNode { Op: Op.Local } local && !_boxed.Contains((int)local.Operands[0]!);

    private void Use(int block, int slot) => _used[block][slot] |= !_assigned[block][slot];

    private void Visit(int block, object? operand)
    {
        if (operand is IrNode[] nodes)
        {
            Array.ForEach(nodes, x => Visit(block, x));
            return;
        }

        if (operand is not IrNode node)
        {
            return;
        }

        object?[] operands = node.Operands;
        switch (node.Op)
        {
            case Op.Local or Op.Rethrow or Op.LocalFunctionCall:
                Use(block, (int)operands[0]!);
                break;
            case Op.LocalFunctionDelegate:
                Use(block, (int)operands[1]!);
                break;
            case Op.LocalFunction when _boxed.Contains((int)operands[0]!):
                Use(block, (int)operands[0]!);
                break;
            case Op.Assign when IsPlainLocal(operands[0]):
                Visit(block, operands[1]);
                return;
            case Op.RefArgument when (RefKind)operands[1]! == RefKind.Out && IsPlainLocal(operands[0]):
                return;
            case Op.Update:
                // 元の値は、新しい値を計算する前に代入される
                Visit(block, operands[0]);
                int old = (int)operands[1]!;
                bool wasAssigned = _assigned[block][old];
                _assigned[block][old] = true;
                Visit(block, operands[2]);
                _assigned[block][old] = wasAssigned;
                return;
            case Op.Function:
                // 内側の関数。作るときに変数を捕捉する
                Array.ForEach(((FunctionInfo)operands[0]!).CapturedFrom, x => Use(block, x));
                return;
        }

        foreach (object? child in operands)
        {
            Visit(block, child);
        }
    }
}
