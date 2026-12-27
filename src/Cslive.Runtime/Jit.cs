using System.Diagnostics;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>1 つの関数についての JIT の状態。</summary>
[StackTraceHidden]
internal sealed class NativeCode
{
    private FrameUnit?[]? _units;
    private HashSet<int>? _requested;

    public int Calls;

    /// <summary>関数全体をコンパイルしたもの。ラムダとローカル関数では、捕捉したもの (<see cref="Closure.Environment"/>) を先頭の引数に取る。</summary>
    public volatile Delegate? Typed;

    public FrameUnit? GetUnit(int block) => _units?[block];

    public void SetUnit(int count, int[] entries, FrameUnit unit)
    {
        FrameUnit?[] units = _units is null ? new FrameUnit?[count] : (FrameUnit?[])_units.Clone();
        foreach (int entry in entries)
        {
            units[entry] = unit;
        }

        Volatile.Write(ref _units, units);
    }

    /// <returns>初めて要求された場合だけ true。</returns>
    public bool TryRequest(int entry)
    {
        lock (this)
        {
            return (_requested ??= []).Add(entry);
        }
    }
}

/// <summary>
/// 繰り返し実行される関数とループを見つけて、別のスレッドでネイティブコードにする。
/// コンパイルが終わるまでは解釈実行を続けるので、アプリは待たされない。
/// </summary>
[StackTraceHidden]
internal static class Jit
{
    private const int WholeFunction = -1;

    private static readonly int s_callThreshold;
    private static readonly int s_loopThreshold;
    private static readonly bool s_isSynchronous;
    private static readonly bool s_logs = Environment.GetEnvironmentVariable("CSLIVE_JIT_LOG") == "1";
    private static readonly Queue<(FunctionCode Code, int Entry)> s_queue = new();
    private static bool s_isRunning;

    static Jit()
    {
        // 例: off (JIT しない)、always (最初から JIT する)、30,1000 (呼び出し 30 回またはループ 1000 回で JIT する)
        string mode = Environment.GetEnvironmentVariable("CSLIVE_JIT") ?? "";
        string[] parts = mode.Split(',');
        (s_callThreshold, s_loopThreshold, s_isSynchronous) = mode switch
        {
            "off" => (int.MaxValue, int.MaxValue, false),
            "always" => (1, int.MaxValue, true),
            _ when parts.Length >= 2 && int.TryParse(parts[0], out int calls) && int.TryParse(parts[1], out int loops)
                => (calls, loops, parts.Length > 2),
            _ => (30, 1000, false),
        };
    }

    public static void CountCall(FunctionCode code)
    {
        if (++code.Native.Calls == s_callThreshold)
        {
            Request(code, WholeFunction);
        }
    }

    /// <summary>ループの先頭に戻るときに呼ばれる。ネイティブコードの用意ができていれば true。</summary>
    public static bool ShouldSwitch(Frame f, Block block)
    {
        if (!block.Region.CanSuspend)
        {
            return false;
        }

        FunctionCode code = f.Function;
        if (code.Native.GetUnit(block.Index) is not null)
        {
            return true;
        }

        if (++block.Iterations == s_loopThreshold)
        {
            Request(code, block.Index);
            return s_isSynchronous && code.Native.GetUnit(block.Index) is not null;
        }

        return false;
    }

    private static void Request(FunctionCode code, int entry)
    {
        if (!code.Native.TryRequest(entry))
        {
            return;
        }

        if (s_isSynchronous)
        {
            Compile(code, entry);
            return;
        }

        lock (s_queue)
        {
            s_queue.Enqueue((code, entry));
            if (s_isRunning)
            {
                return;
            }

            s_isRunning = true;
        }

        new Thread(CompileQueued, 16 * 1024 * 1024) { IsBackground = true, Name = "cslive JIT" }.Start();
    }

    private static void CompileQueued()
    {
        while (true)
        {
            (FunctionCode Code, int Entry) item;
            lock (s_queue)
            {
                if (!s_queue.TryDequeue(out item))
                {
                    s_isRunning = false;
                    return;
                }
            }

            Compile(item.Code, item.Entry);
        }
    }

    private static void Compile(FunctionCode code, int entry)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (entry != WholeFunction || code.IsResumable || !TryCompileFunction(code))
            {
                int[] entries = [.. new HashSet<int>([entry == WholeFunction ? 0 : entry, .. GetResumePoints(code)])];
                code.Native.SetUnit(code.Blocks.Length, entries, Emitter.CompileFrame(code, entries));
            }

            Log($"{code.Info.Name}{(entry == WholeFunction ? "" : $" (block {entry})")}: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        }
        catch (Exception e)
        {
            // 表せない処理があっただけで、解釈実行は続けられる
            Log($"{code.Info.Name} cannot be compiled: {e.GetType().Name}: {e.Message}{(e is JitUnsupportedException ? "" : "\n" + e.StackTrace)}");
        }
    }

    private static bool TryCompileFunction(FunctionCode code)
    {
        if (code.Owner is { } owner)
        {
            return owner.TryCompile(code);
        }

        if (Delegates.GetNativeType(code) is not { } type)
        {
            return false;
        }

        Delegate compiled = Emitter.CompileClosure(code, type);
        lock (code.Root)
        {
            code.Native.Typed = code.IsRetired ? null : compiled;
        }

        return true;
    }

    /// <summary>await や yield の後の、再開する位置。</summary>
    private static IEnumerable<int> GetResumePoints(FunctionCode code)
        => code.IsResumable ? code.Blocks.Select(x => x.End.Resume).Where(x => x >= 0) : [];

    private static void Log(string message)
    {
        if (s_logs)
        {
            Console.Error.WriteLine($"[JIT] {message}");
        }
    }
}
