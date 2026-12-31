using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Cslive.Runtime;

/// <summary>
/// 例外がどの行で起きたかの記録。CLR のスタックトレースから分かるのは、エンジン内部の呼び出しと、
/// 殻のメソッドの先頭の行だけなので、利用者のソースの位置を自分で覚えておき、表示するときに置き換える。
/// </summary>
[StackTraceHidden]
internal static class SourceTrace
{
    // ここまでは、エンジンの外へ出ていくたびに文字列を作り直す。.NET が大きなオブジェクトとして扱う大きさ (85,000 バイト) より小さくしておく
    private const int MaxEagerLength = 32 * 1024;

    // 長くなった後は、まだ書き込んでいない分が全体のこの割合に達するまで待つ
    private const int DeferralRatio = 8;
    private const int TypicalLineLength = 100;

    private static readonly ConditionalWeakTable<Exception, List<string>> s_traces = [];
    // 書き込みを後回しにしている例外
    [ThreadStatic]
    private static Exception? t_deferred;

    private static readonly FieldInfo? s_text = typeof(Exception).GetField("_stackTraceString", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? s_remote = typeof(Exception).GetField("_remoteStackTraceString", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? s_frames = typeof(Exception).GetField("_stackTrace", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>関数 1 つを抜けるたびに、例外フィルターの中から呼ばれる。</summary>
    /// <returns>例外を捕まえないように、常に false。</returns>
    public static bool Record(Exception exception, FunctionCode code, int line)
    {
        List<string> trace = s_traces.GetOrCreateValue(exception);
        lock (trace)
        {
            trace.Add(Format(code, line));
        }

        return false;
    }

    /// <summary>解釈実行した関数や、途中で中断しうる関数を抜けるときに呼ばれる。</summary>
    public static bool Record(Exception exception, Frame frame)
    {
        if (frame.IsRethrowing)
        {
            frame.IsRethrowing = false;
            return false;
        }

        return Record(exception, frame.Function, frame.Line);
    }

    /// <summary>await を含む finally を実行する間、例外を待たせておく。投げ直すと行番号が変わるので、今の位置を書き込んでおく。</summary>
    public static void Hold(Exception exception, Frame frame)
    {
        // この関数はまだ抜けていないので、CLR のスタックトレースには現れない
        string? own = frame.IsRethrowing ? null : Format(frame.Function, frame.Line);
        frame.IsRethrowing = false;
        s_traces.GetOrCreateValue(exception);
        Publish(exception, own);
    }

    /// <summary>待たせておいた例外を投げ直す。</summary>
    [DoesNotReturn]
    public static void Release(Exception exception, Frame frame)
    {
        frame.IsRethrowing = true;
        ExceptionDispatchInfo.Throw(exception);
    }

    /// <summary>`throw e` では、同じ例外が前に投げられたときの記録が消える。CLR が消すのは自分の記録だけなので、書き込んだ分も取り除く。</summary>
    [return: NotNullIfNotNull(nameof(exception))]
    public static Exception? Reset(Exception? exception)
    {
        if (exception is not null && s_traces.TryGetValue(exception, out List<string>? trace))
        {
            lock (trace)
            {
                trace.Clear();
                s_remote?.SetValue(exception, null);
            }
        }

        return exception;
    }

    /// <summary>JIT した関数から呼ばれる。殻から直接呼ばれるので、記録と同時に、エンジンの外から見えるようにもする。</summary>
    public static bool RecordAndPublish(Exception exception, FunctionCode code, int line)
    {
        Record(exception, code, line);
        return Publish(exception);
    }

    /// <summary>
    /// 例外がエンジンの外へ出ていくときに呼ばれる。ここまでの呼び出しを文字列にして、CLR が持っている呼び出しの一覧は空にする。
    /// この後の呼び出しは CLR が続きとして記録するので、フレームワークが捕まえた場合にも、利用者のソースの位置から順に表示される。
    /// </summary>
    /// <remarks>
    /// 深い再帰を抜けるときに毎回作り直すと、深さの 2 乗の時間がかかる。長くなった後は、ある程度溜まるまで待ち、残りは <see cref="Complete"/> で書き込む。
    /// </remarks>
    /// <param name="last">最後に加える呼び出し。</param>
    /// <returns>例外フィルターとして使ったときに例外を捕まえないように、常に false。</returns>
    public static bool Publish(Exception exception, string? last = null)
    {
        if (s_traces.TryGetValue(exception, out List<string>? trace))
        {
            Write(exception, trace, last, isFinal: false);
        }

        return false;
    }

    /// <summary>
    /// 例外で関数を抜けるときに、finally から呼ばれる。CLR は、捕まえる場所を決めてから finally を実行するので、
    /// このときには、そこまでの呼び出しがすべて記録されている。後回しにしていた分を、一度だけ書き込む。
    /// </summary>
    public static void Complete()
    {
        if (t_deferred is not { } exception)
        {
            return;
        }

        t_deferred = null;
        if (s_traces.TryGetValue(exception, out List<string>? trace))
        {
            Write(exception, trace, last: null, isFinal: true);
        }
    }

    private static void Write(Exception exception, List<string> trace, string? last, bool isFinal)
    {
        if (s_frames is null || s_remote is null || s_text is null)
        {
            return;
        }

        try
        {
            lock (trace)
            {
                string published = s_remote.GetValue(exception) as string ?? "";
                if (!isFinal && last is null && published.Length > MaxEagerLength && trace.Count * TypicalLineLength < published.Length / DeferralRatio)
                {
                    t_deferred = exception;
                    return;
                }

                StackFrame[] frames = new StackTrace(exception, fNeedFileInfo: true).GetFrames();
                if (isFinal && frames.Count(x => IsInterpreted(x.GetMethod())) > trace.Count)
                {
                    // 捕まえるのは JIT した関数で、その位置はまだ記録されていない。残りも含めて Apply が書き換える
                    return;
                }

                string text = Merge(frames, trace, last);
                if (text.Length > 0)
                {
                    s_remote.SetValue(exception, $"{published}{text}{Environment.NewLine}");
                }

                s_text.SetValue(exception, null);
                s_frames.SetValue(exception, null);
                trace.Clear();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // 表示を良くするための処理なので、失敗しても元のスタックトレースのまま続ける
        }
    }

    /// <summary>
    /// 例外のスタックトレースを、利用者のソースの位置を示すものに書き換える。
    /// 捕まえた直後に呼ぶ。投げ直されると CLR が元の内容に戻すので、そのときは次に捕まえた場所で改めて書き換える。
    /// </summary>
    public static void Apply(Exception exception, Frame frame)
    {
        Apply(exception, frame.IsRethrowing ? null : frame.Function, frame.Line, isVisible: false);
        frame.IsRethrowing = false;
    }

    /// <param name="code">例外を捕まえた関数。誰にも捕まえられなかった場合は null。</param>
    /// <param name="isVisible">捕まえた関数自身が、CLR のスタックトレースに 1 つの呼び出しとして現れるか。</param>
    public static void Apply(Exception exception, FunctionCode? code, int line, bool isVisible)
    {
        if (t_deferred == exception)
        {
            t_deferred = null;
        }

        if (s_text is null)
        {
            return;
        }

        try
        {
            List<string> recorded = [];
            if (s_traces.TryGetValue(exception, out List<string>? trace))
            {
                lock (trace)
                {
                    recorded.AddRange(trace);
                }
            }

            string? own = code is null ? null : Format(code, line);
            if (own is not null && isVisible)
            {
                recorded.Add(own);
                own = null;
            }

            if (trace is not null || own is not null)
            {
                s_text.SetValue(exception, Merge(new StackTrace(exception, fNeedFileInfo: true).GetFrames(), recorded, own));
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // 表示を良くするための処理なので、失敗しても元のスタックトレースのまま続ける
        }
    }

    private static string Format(FunctionCode code, int line) => $"   at {code.Info.Name} in {code.Info.File}:line {line}";

    /// <summary>エンジンの呼び出しを、それぞれが実行していた関数の位置に置き換える。</summary>
    private static string Merge(StackFrame[] frames, List<string> recorded, string? last)
    {
        // 同じ例外が何度も投げられると記録が溜まるので、後ろから数えて今回の分だけを使う
        int next = recorded.Count - frames.Count(x => IsInterpreted(x.GetMethod()));
        var builder = new StringBuilder();
        for (int i = 0; i < frames.Length; i++)
        {
            MethodBase? method = frames[i].GetMethod();
            if (IsInterpreted(method))
            {
                if (next >= 0 && next < recorded.Count)
                {
                    builder.AppendLine(recorded[next]);
                }

                next++;
            }

            if (!IsReflection(method) && (method?.DeclaringType is null || IsEngine(method)))
            {
                // エンジンや JIT したコードを直接呼んでいるのは殻のメソッドで、もう報告済みの関数にあたる
                bool isEntry = method is { DeclaringType: null } || method?.DeclaringType == typeof(InterpretedMethod);
                if (isEntry && i + 1 < frames.Length && frames[i + 1].GetMethod() is { DeclaringType: not null } caller && !IsEngine(caller))
                {
                    i++;
                }

                continue;
            }

            if (IsReflection(method) && Array.FindIndex(frames, i, x => !IsReflection(x.GetMethod())) is >= 0 and var first && frames[first].GetMethod() is { } target && IsEngine(target))
            {
                // エンジンが利用者のメソッドを呼ぶために使ったもの
                continue;
            }

            if (method?.DeclaringType is not null && !IsEntryPoint(method)
                && !method.IsDefined(typeof(StackTraceHiddenAttribute)) && !method.DeclaringType.IsDefined(typeof(StackTraceHiddenAttribute)))
            {
                builder.Append(new StackTrace(frames[i]).ToString());
            }
        }

        return builder.Append(last).ToString().TrimEnd('\r', '\n');
    }

    /// <summary>トップレベルのコードの殻。中身は await で待っているので、エンジンとは離れた位置に現れる。</summary>
    private static bool IsEntryPoint(MethodBase method)
        => (method.Name == "<Main>$" || method.DeclaringType!.Name.StartsWith("<<Main>$>", StringComparison.Ordinal)) && IrModule.Exists(method.Module.Assembly);

    // 何度も呼び出すと、リフレクションは `InvokeStub_` で始まるメソッドを生成して使うようになる
    private static bool IsReflection(MethodBase? method)
        => method?.DeclaringType is { } type
            ? type.Namespace == "System.Reflection" || type == typeof(RuntimeMethodHandle)
            : method?.Name.StartsWith("InvokeStub_", StringComparison.Ordinal) == true;

    /// <summary>解釈実行している関数 1 つにつき 1 回だけ現れる呼び出し。JIT した関数では、生成したメソッド自身がそれにあたる。</summary>
    private static bool IsInterpreted(MethodBase? method)
        => method is not null && !IsReflection(method) && (method.DeclaringType is null
            ? !method.Name.StartsWith(Emitter.InternalPrefix, StringComparison.Ordinal)
            : method.DeclaringType == typeof(FunctionCode) && method.Name == FunctionCode.StepMethod);

    private static bool IsEngine(MethodBase method) => method.DeclaringType?.Assembly == typeof(SourceTrace).Assembly;
}
