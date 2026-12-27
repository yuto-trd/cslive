using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Reflection.Metadata;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>
/// `cslive watch` から起動されたときに、編集されたメソッドを、アプリを止めずに差し替える。
/// </summary>
[StackTraceHidden]
internal static class LiveUpdate
{
    private const int ConnectionTimeout = 5000;

    private static readonly string? s_pipeName = Environment.GetEnvironmentVariable(LiveUpdateProtocol.PipeVariable);

    static LiveUpdate()
    {
        if (s_pipeName is not null)
        {
            // アプリが起動した別のアプリには引き継がない
            Environment.SetEnvironmentVariable(LiveUpdateProtocol.PipeVariable, null);
        }
    }

    public static bool IsEnabled => s_pipeName is not null;

    public static void Start()
    {
        if (IsEnabled)
        {
            new Thread(Listen) { IsBackground = true, Name = "cslive watch" }.Start();
        }
    }

    private static void Listen()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", s_pipeName!, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(ConnectionTimeout);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            while (reader.ReadLine() is not null)
            {
                writer.WriteLine(Apply().ReplaceLineEndings(" "));
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // cslive が先に終了した。アプリはそのまま動き続けられる
        }
    }

    private static string Apply()
    {
        try
        {
            var plan = new UpdatePlan();
            if (plan.Prepare() is { } reason)
            {
                return reason;
            }

            plan.Commit();
        }
        catch (Exception e)
        {
            return $"{LiveUpdateProtocol.Failed} {e.GetType().Name}: {e.Message}";
        }

        NotifyHandlers();
        return LiveUpdateProtocol.Applied;
    }

    /// <summary>
    /// `dotnet watch` のホットリロードと同じ方法で、差し替えたことをアプリに知らせる。画面を描き直すことなどに使われる。
    /// </summary>
    private static void NotifyHandlers()
    {
        // 標準ライブラリのものは、型の宣言が変わったときのためのキャッシュを消すだけなので呼ばない
        Type[] handlers = [.. AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => x.GetName().Name?.StartsWith("System.", StringComparison.Ordinal) == false)
            .SelectMany(GetHandlers)];
        foreach (string name in (string[])["ClearCache", "UpdateApplication"])
        {
            foreach (Type handler in handlers)
            {
                try
                {
                    // null は、どの型が変わったか分からないことを表す
                    handler.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Type[])])?.Invoke(null, [null]);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"cslive: {handler.FullName}.{name} failed: {(e as TargetInvocationException)?.InnerException ?? e}");
                }
            }
        }
    }

    private static IEnumerable<Type> GetHandlers(Assembly assembly)
    {
        try
        {
            return assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>().Select(x => x.HandlerType).ToArray();
        }
        catch (Exception e) when (e is IOException or TypeLoadException or BadImageFormatException)
        {
            // 属性の型を読み込めないアセンブリもある
            return [];
        }
    }
}

/// <summary>1 回の編集で差し替えるもの。すべてを調べ終えるまでは、動いているアプリに触れない。</summary>
[StackTraceHidden]
internal sealed class UpdatePlan
{
    private const int UseChecks = 6;
    private const int UseCheckInterval = 10;

    // 比べるために書き出すときの文字列の表
    private readonly IrStrings _strings = new();

    private readonly Dictionary<Assembly, (IrModule Module, IrFile File, HashSet<int> Functions)> _modules = [];
    private readonly Dictionary<InterpretedMethod, (FunctionCode Old, FunctionCode New)> _methods = [];

    // 編集前のラムダやローカル関数から、編集後の同じものへの対応
    private readonly Dictionary<FunctionCode, FunctionCode> _matches = [];
    private readonly List<(FunctionCode Old, FunctionReplacement Replacement)> _replacements = [];

    // 対応するものはあるが、必要な変数が揃わないもの
    private readonly List<FunctionCode> _incompatible = [];

    /// <summary>何をどう差し替えるかを決める。</summary>
    /// <returns>アプリを再起動する必要があれば、その理由。</returns>
    public string? Prepare()
    {
        foreach (IrModule module in IrModule.All)
        {
            IrFile file = module.Read();
            HashSet<int> functions = module.File.FindChanges(file);
            if (functions.Count > 0)
            {
                _modules.Add(module.Assembly, (module, file, functions));
            }
        }

        foreach (InterpretedMethod method in GetChangedMethods())
        {
            if (method.Code is not { } old)
            {
                continue;
            }

            var code = new FunctionCode(_modules[method.Assembly].File.GetFunction(method.Id), old.Context, method, parent: null);
            if (old.IsEntryPoint && !Write(old, IrDetail.OwnCode).AsSpan().SequenceEqual(Write(code, IrDetail.OwnCode)))
            {
                return LiveUpdateProtocol.StartupChanged;
            }

            if (!Match(old, code) && old.IsEntryPoint)
            {
                // 実行中の入口が、この後も編集前のラムダを作り続ける
                return LiveUpdateProtocol.StartupChanged;
            }

            _methods.Add(method, (old, code));
        }

        return IsAnyInUse(_incompatible) ? LiveUpdateProtocol.CapturesChanged : null;
    }

    public void Commit()
    {
        // 先に IR を替えておけば、ここから初めて呼ばれるメソッドは新しい IR から作られる
        foreach ((IrModule module, IrFile file, _) in _modules.Values)
        {
            module.File = file;
        }

        foreach (InterpretedMethod method in GetChangedMethods())
        {
            method.Replace(_methods.TryGetValue(method, out var planned) && planned.Old == method.Code ? planned.New : null);
        }

        foreach ((FunctionCode old, FunctionReplacement replacement) in _replacements)
        {
            replacement.Code.Predecessor = old;
            old.Replacement = replacement;
        }
    }

    private IEnumerable<InterpretedMethod> GetChangedMethods()
        => InterpretedMethod.Known.Where(x => _modules.TryGetValue(x.Assembly, out var module) && module.Functions.Contains(x.Id));

    /// <summary>内側のラムダとローカル関数を、編集の前後で対応させる。</summary>
    /// <returns>編集前のものすべてを、編集後のものに転送できるなら true。</returns>
    private bool Match(FunctionCode old, FunctionCode code)
    {
        if (old.Children.Count == 0)
        {
            return true;
        }

        code.Prepare();
        List<(FunctionCode Old, FunctionCode New)> pairs = Align(old.Children, code.Children);
        foreach ((FunctionCode before, FunctionCode after) in pairs)
        {
            _matches.Add(before, after);
        }

        // 対応するものがないのは、削除されたもの。まだ登録されたままのハンドラーなどは、編集前の内容で動き続ける
        bool isComplete = pairs.Count == old.Children.Count;
        foreach ((FunctionCode before, FunctionCode after) in pairs)
        {
            if (MapCaptures(before, after) is { } order)
            {
                _replacements.Add((before, new FunctionReplacement(after, order)));
            }
            else
            {
                _incompatible.Add(before);
                isComplete = false;
            }

            isComplete &= Match(before, after);
        }

        return isComplete;
    }

    private List<(FunctionCode Old, FunctionCode New)> Align(IReadOnlyList<FunctionCode> old, IReadOnlyList<FunctionCode> code)
    {
        // ローカル関数は名前で対応させる
        List<(FunctionCode, FunctionCode)> pairs = [];
        Dictionary<string, Queue<FunctionCode>> named = code.Where(x => !x.IsLambda).GroupBy(GetSignature).ToDictionary(x => x.Key, x => new Queue<FunctionCode>(x));
        foreach (FunctionCode function in old.Where(x => !x.IsLambda))
        {
            if (named.TryGetValue(GetSignature(function), out Queue<FunctionCode>? candidates) && candidates.TryDequeue(out FunctionCode? match))
            {
                pairs.Add((function, match));
            }
        }

        // ラムダには名前がないので、順序を変えずに、できるだけ似たものどうしが組になるように選ぶ
        LambdaContent[] before = [.. old.Where(x => x.IsLambda).Select(Describe)];
        LambdaContent[] after = [.. code.Where(x => x.IsLambda).Select(Describe)];
        var scores = new int[before.Length + 1, after.Length + 1];
        for (int i = before.Length - 1; i >= 0; i--)
        {
            for (int j = after.Length - 1; j >= 0; j--)
            {
                int skipped = Math.Max(scores[i + 1, j], scores[i, j + 1]);
                int score = before[i].Compare(after[j]);
                scores[i, j] = score == 0 ? skipped : Math.Max(skipped, scores[i + 1, j + 1] + score);
            }
        }

        for (int i = 0, j = 0; i < before.Length && j < after.Length;)
        {
            int score = before[i].Compare(after[j]);
            if (score > 0 && scores[i, j] == scores[i + 1, j + 1] + score)
            {
                pairs.Add((before[i++].Code, after[j++].Code));
            }
            else if (scores[i, j] == scores[i + 1, j])
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return pairs;
    }

    /// <summary>編集後の関数が捕捉する変数のそれぞれが、編集前に捕捉していた変数のどれにあたるか。</summary>
    /// <returns>編集前には捕捉していなかったものがあれば null。</returns>
    private int[]? MapCaptures(FunctionCode old, FunctionCode code)
    {
        var order = new int[code.Info.CapturedNames.Length];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = Array.IndexOf(old.Info.CapturedNames, code.Info.CapturedNames[i]);
            if (order[i] < 0)
            {
                return null;
            }

            int before = old.Info.CapturedTo[order[i]];
            int after = code.Info.CapturedTo[i];
            bool isSame = old.LocalFunctions.TryGetValue(before, out FunctionCode? function)
                ? code.LocalFunctions.TryGetValue(after, out FunctionCode? other) && _matches.GetValueOrDefault(function) == other
                : old.SlotTypes[before] == code.SlotTypes[after] && old.Boxed[before] == code.Boxed[after];
            if (!isSame)
            {
                return null;
            }
        }

        return order;
    }

    /// <summary>LINQ に渡したラムダのように、もう使われていないものは、転送できなくても困らない。</summary>
    private static bool IsAnyInUse(List<FunctionCode> functions)
    {
        if (functions.Count == 0)
        {
            return false;
        }

        FunctionCode[] all = [.. functions.SelectMany(GetGenerations)];
        foreach (FunctionCode function in all)
        {
            function.SharedDelegate = null;
        }

        // ちょうど実行している最中のこともあるので、少し待って確かめ直す
        for (int i = 0; i < UseChecks; i++)
        {
            Thread.Sleep(i * UseCheckInterval);
            GC.Collect();
            if (!Array.Exists(all, x => x.Uses.IsAlive))
            {
                return false;
            }
        }

        return true;

        static IEnumerable<FunctionCode> GetGenerations(FunctionCode function)
        {
            for (FunctionCode? current = function; current is not null; current = current.Predecessor)
            {
                yield return current;
            }
        }
    }

    private LambdaContent Describe(FunctionCode code)
        => new(code, GetSignature(code), string.Join(',', code.Info.CapturedNames), Write(code, IrDetail.WithoutLines));

    /// <summary>外から見える形。これが同じなら、同じデリゲートから呼び出せる。</summary>
    private static string GetSignature(FunctionCode code)
        => $"{code.Info.Name} {code.Info.ReturnType} {code.HasReferenceParameters} "
            + string.Join(' ', code.Info.SlotTypes.Skip(code.FirstParameter).Take(code.Info.ParameterCount));

    private byte[] Write(FunctionCode code, IrDetail detail) => IrSerializer.Write(code.Node, _strings, detail);

    private sealed record LambdaContent(FunctionCode Code, string Signature, string Captures, byte[] Content)
    {
        /// <returns>どれだけ似ているか。組にできないなら 0。</returns>
        public int Compare(LambdaContent other)
            => Signature != other.Signature ? 0
                : Content.AsSpan().SequenceEqual(other.Content) ? 1000
                : Captures == other.Captures ? 2
                : 1;
    }
}

/// <summary>編集後の関数。</summary>
/// <param name="order">捕捉する変数のそれぞれが、編集前の配列の何番目にあるか。</param>
[StackTraceHidden]
internal sealed class FunctionReplacement(FunctionCode code, int[] order)
{
    public FunctionCode Code { get; } = code;

    public object?[] Rearrange(object?[] captured) => Array.ConvertAll(order, x => captured[x]);
}

/// <summary>
/// 使っているものがまだあるかどうか。使う側に共通の目印を持たせておき、それがガベージコレクションで消えたかどうかで判断する。
/// </summary>
[StackTraceHidden]
internal sealed class UseMark
{
    private WeakReference<object>? _mark;

    public bool IsAlive => _mark?.TryGetTarget(out _) == true;

    /// <returns>使い終わるまで参照しておく目印。</returns>
    public object Add()
    {
        if (_mark?.TryGetTarget(out object? current) == true)
        {
            return current;
        }

        lock (this)
        {
            if (_mark?.TryGetTarget(out current) == true)
            {
                return current;
            }

            object created = new();
            _mark = new WeakReference<object>(created);
            return created;
        }
    }
}
