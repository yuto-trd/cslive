using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>上から順に実行される文の並び。終わりで次のブロックへ進む。</summary>
[StackTraceHidden]
internal sealed class Block(int index, Expr[] statements, int[] lines, Terminator end, Region region)
{
    public int Index { get; } = index;

    public Expr[] Statements { get; } = statements;

    public int[] Lines { get; } = lines;

    public Terminator End { get; } = end;

    /// <summary>このブロックを含む、最も内側の例外処理の領域。</summary>
    public Region Region { get; } = region;

    /// <summary>中断した後に再開するブロックで、もう使わないスロット。ほかのブロックでは空。</summary>
    public int[] Released { get; set; } = [];

    /// <summary>ループの先頭として戻ってきた回数。</summary>
    public int Iterations;
}

/// <summary>例外処理の領域。</summary>
[StackTraceHidden]
internal sealed class Region(RegionKind kind, Region? parent, int first, Type? exceptionType, int[] slots)
{
    public RegionKind Kind { get; } = kind;

    public Region? Parent { get; } = parent;

    public int First { get; } = first;

    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

    public Type? ExceptionType { get; } = exceptionType;

    public int[] Slots { get; } = slots;

    /// <summary>Try に対する catch。</summary>
    public List<Region> Catches { get; } = [];

    /// <summary>Try に対する finally。</summary>
    public Region? Finally { get; set; }

    /// <summary>catch に付いたフィルター。</summary>
    public Region? Filter { get; set; }

    /// <summary>ここで中断しても、後で同じ場所から再開できる。</summary>
    public bool CanSuspend { get; } = kind is not (RegionKind.Filter or RegionKind.Finally) && (parent?.CanSuspend ?? true);

    public bool Contains(Region other)
    {
        while (other.Depth > Depth)
        {
            other = other.Parent!;
        }

        return other == this;
    }

    /// <summary>この領域の直下にあり、指定した領域を含むもの。外側の領域なら null。</summary>
    public Region? FindChild(Region descendant)
    {
        while (descendant.Depth > Depth + 1)
        {
            descendant = descendant.Parent!;
        }

        return descendant.Parent == this ? descendant : null;
    }
}

[StackTraceHidden]
internal static class Interpreter
{
    // ブロックの番号の代わりに返す、特別な行き先
    public const int Exit = -1;
    public const int EndFinally = -2;
    public const int EndFilter = -3;
    public const int Suspended = -4;
    public const int Switched = -5;

    /// <summary>領域の中を実行し、領域の外の行き先を返す。</summary>
    public static int Run(Frame f, Region region, int index)
    {
        Block[] blocks = f.Function.Blocks;
        while (true)
        {
            Block block = blocks[index];
            int next;
            if (block.Region != region)
            {
                Region? child = region.FindChild(block.Region);
                if (child is null)
                {
                    return index;
                }

                next = RunChild(f, child, index);
            }
            else if (f.IsDisposing)
            {
                f.IsDisposing = false;
                return Exit;
            }
            else
            {
                Expr[] statements = block.Statements;
                int[] lines = block.Lines;
                for (int i = 0; i < statements.Length; i++)
                {
                    f.Line = lines[i];
                    statements[i].Eval(f);
                }

                f.Line = block.End.Line;
                next = block.End.Next(f);
            }

            if (next < 0)
            {
                return next;
            }

            // この領域の外へ戻るときは、外側の領域に出てから切り替える。先に切り替えると finally が実行されない
            if (next <= index && region.Contains(blocks[next].Region) && Jit.ShouldSwitch(f, blocks[next]))
            {
                f.Block = next;
                f.IsSuspending = true;
                return Switched;
            }

            index = next;
        }
    }

    private static int RunChild(Frame f, Region region, int index) => region.Kind switch
    {
        RegionKind.Try when region.Catches.Count > 0 => RunTryCatch(f, region, index),
        RegionKind.Try when region.Finally!.Kind == RegionKind.AsyncFinally => RunTryAsyncFinally(f, region, index),
        RegionKind.Try => RunTryFinally(f, region, index),
        RegionKind.AsyncFinally => RunAsyncFinally(f, region, index),
        _ => Run(f, region, index),
    };

    private static int RunTryCatch(Frame f, Region body, int index)
    {
        Region? handler = null;
        int start = 0;
        try
        {
            return Run(f, body, index);
        }
        catch (Exception e) when ((handler = FindHandler(f, body, e, out start)) is not null)
        {
        }

        // catch の本体は C# の catch の外で実行する。中で await しても再開できるようにするため
        SourceTrace.Apply((Exception)f.Slots[handler.Slots[0]]!, f);
        return Run(f, handler, start);
    }

    private static Region? FindHandler(Frame f, Region body, Exception exception, out int start)
    {
        foreach (Region handler in body.Catches)
        {
            if (!handler.ExceptionType!.IsInstanceOfType(exception))
            {
                continue;
            }

            f.Slots[handler.Slots[0]] = exception;
            if (handler.Filter is not { } filter)
            {
                start = handler.First;
                return handler;
            }

            int line = f.Line;
            try
            {
                f.Slots[filter.Slots[0]] = exception;
                start = Run(f, filter, filter.First);
                if (start >= 0)
                {
                    return handler;
                }
            }
            catch (Exception)
            {
                // フィルターの中で起きた例外は、条件を満たさなかったものとして扱われる
            }

            f.Line = line;
        }

        start = 0;
        return null;
    }

    private static int RunTryFinally(Frame f, Region body, int index)
    {
        try
        {
            return Run(f, body, index);
        }
        finally
        {
            if (!f.IsSuspending)
            {
                Region final = body.Finally!;
                int line = f.Line;
                Run(f, final, final.First);
                f.Line = line;
            }
        }
    }

    private static int RunTryAsyncFinally(Frame f, Region body, int index)
    {
        Region final = body.Finally!;
        Exception? error = null;
        int next = Exit;
        try
        {
            next = Run(f, body, index);
        }
        catch (Exception e)
        {
            error = e;
            SourceTrace.Hold(e, f);
        }

        if (f.IsSuspending)
        {
            return next;
        }

        f.Slots[final.Slots[0]] = error;
        f.Slots[final.Slots[1]] = next;
        return RunAsyncFinally(f, final, final.First);
    }

    private static int RunAsyncFinally(Frame f, Region final, int index)
    {
        int next = Run(f, final, index);
        if (next != EndFinally)
        {
            return next;
        }

        if (f.Slots[final.Slots[0]] is Exception error)
        {
            SourceTrace.Release(error, f);
        }

        return (int)f.Slots[final.Slots[1]]!;
    }
}
