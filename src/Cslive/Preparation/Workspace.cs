using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cslive.Cli;
using Cslive.Compilation;
using Cslive.Evaluation;
using Cslive.Model;
using Cslive.Running;

namespace Cslive.Preparation;

/// <summary>
/// 1 つの起動対象 (と構成) に対応するキャッシュのフォルダー。評価、変換、配置を順に進める。
/// 前回から何も変わっていなければ、コンパイラを読み込むことなく起動の準備が終わる。
/// </summary>
internal sealed class Workspace
{
    private readonly string _directory;
    private readonly string _sourceRoot;
    private readonly SdkLocation _sdk;
    private readonly Evaluator _evaluator;
    private readonly FileBasedProgram? _program;
    private readonly string _preparedFile;

    // コンパイラを使う処理。必要になるまで読み込まない
    private object? _builder;

    private Workspace(string directory, string sourceRoot, PrepareRequest request, SdkLocation sdk)
    {
        _directory = directory;
        _sourceRoot = sourceRoot;
        _sdk = sdk;
        _evaluator = new Evaluator(directory, sdk.SdkDirectory);
        _program = Path.GetExtension(request.EntryPath).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            ? new FileBasedProgram(directory, request.EntryPath)
            : null;
        _preparedFile = Path.Combine(directory, "prepared.json");
    }

    public static Workspace Open(PrepareRequest request, SdkLocation sdk)
    {
        // 同じリポジトリの worktree では前半が同じ名前になり、後半で区別する
        string entryDirectory = Path.GetDirectoryName(request.EntryPath)!;
        GitWorktree worktree = GitWorktree.Find(request.EntryPath) ?? new GitWorktree(entryDirectory, entryDirectory);

        // 構成が違えばコンパイラ引数も違うので、別のワークスペースとして扱う
        string identity = string.Join('|',
        [
            worktree.Repository, Path.GetRelativePath(worktree.Root, request.EntryPath),
            request.Configuration, request.Framework, request.IsNative, sdk.SdkDirectory, CslivePaths.ToolStamp,
            .. request.Properties.Order(StringComparer.Ordinal),
        ]);
        string family = $"{Path.GetFileNameWithoutExtension(request.EntryPath)}-{CslivePaths.ShortHash(identity)}";
        string directory = Path.Combine(CslivePaths.WorkspacesDirectory, $"{family}-{CslivePaths.ShortHash(worktree.Root)}");
        CslivePaths.CreateCacheRoot();
        WorkspaceUse.Begin(directory);
        CacheMaintenance.Start();
        return new Workspace(directory, worktree.Root, request, sdk);
    }

    /// <summary>実行できる状態にする。コンパイルエラーなどはこの中で表示する。</summary>
    public PreparedApp Prepare(PrepareRequest request)
    {
        try
        {
            return PrepareCore(request);
        }
        finally
        {
            Terminal.ClearProgress();
        }
    }

    private PreparedApp PrepareCore(PrepareRequest request)
    {
        using FileStream _ = WorkspaceLock.Acquire(_directory);
        CacheMaintenance.MarkUsed(_directory);
        WorkspaceTarget.Save(_directory, _sourceRoot, request.EntryPath);
        long started = Stopwatch.GetTimestamp();
        _program?.Update(_evaluator, _evaluator.LastModel);
        (SolutionModel model, EvaluationKind kind) = _evaluator.GetModel(request, _program);
        if (kind == EvaluationKind.Evaluated)
        {
            _program?.Commit(model);
            if (model.SkippedTargets.Length > 0)
            {
                Terminal.Write(MessageKind.Notice,
                    $"Post-build steps are not run: {string.Join(", ", model.SkippedTargets)}",
                    $"ビルド後に行う処理は実行されません: {string.Join(", ", model.SkippedTargets)}");
            }
        }

        Log.Trace("evaluate");
        ProjectModel app = model.Projects.First(x => x.Id == model.App.ProjectId);
        TestProject.Validate(model.App, app, request);
        TimeSpan evaluation = Stopwatch.GetElapsedTime(started);
        started = Stopwatch.GetTimestamp();

        var layout = new AppLayout(_directory, app.ProjectPath, model.App.OutputDirectory);
        if (!request.CheckOnly)
        {
            layout.Prepare();
        }

        PreparedState? prepared = request.ForceEvaluation || kind != EvaluationKind.Unchanged ? null : PreparedState.Load(_preparedFile);
        bool isUpToDate = prepared?.IsUpToDate() == true && (request.CheckOnly || prepared.BuildId.Length > 0);
        BuildSummary? summary = null;
        if (!isUpToDate)
        {
            File.Delete(_preparedFile);
            if (!request.IsNative)
            {
                WorktreeCache.Inherit(_directory);
            }

            (prepared, summary, int errorCount) = Build(request, model, app, layout);
            if (prepared is null)
            {
                return CreateApp(errorCount, model, app, layout, request, prepared: null);
            }

            prepared.Save(_preparedFile);
        }

        if (Terminal.IsVerbose)
        {
            LocalizedText work = (summary ?? BuildSummary.None).Describe();
            string evaluationTime = $"{Terminal.FormatTime(evaluation)}{(kind == EvaluationKind.Evaluated ? " (MSBuild)" : "")}";
            string conversionTime = Terminal.FormatTime(Stopwatch.GetElapsedTime(started));
            Terminal.Write(
                MessageKind.Detail,
                $"Evaluation {evaluationTime}, conversion {conversionTime} ({work.English})",
                $"解析 {evaluationTime}, 変換 {conversionTime} ({work.Japanese})");
        }

        return CreateApp(errorCount: 0, model, app, layout, request, prepared);
    }

    // Roslyn の型に触れるコードは、SdkAssemblyResolver の登録より後に JIT される必要がある
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (PreparedState? State, BuildSummary Summary, int ErrorCount) Build(PrepareRequest request, SolutionModel model, ProjectModel app, AppLayout layout)
    {
        if (_builder is null)
        {
            CompilerCulture.UseInvariant();
            SdkAssemblyResolver.Register(_sdk.SdkDirectory);
            _builder = CreateBuilder(request);
        }

        return ((SolutionBuilder)_builder).Build(request, model, app, layout);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SolutionBuilder CreateBuilder(PrepareRequest request) => new(_directory, _sourceRoot, request.IsNative);

    private PreparedApp CreateApp(int errorCount, SolutionModel model, ProjectModel app, AppLayout layout, PrepareRequest request, PreparedState? prepared)
    {
        LaunchProfile profile = errorCount == 0 && !request.CheckOnly && request.UseLaunchProfile
            ? LaunchProfile.Load(request.EntryPath, request.LaunchProfile)
            : LaunchProfile.Empty;

        KeyValuePair<string, string>[] environment =
        [
            // apphost は DOTNET_ROOT か既定の場所からランタイムを探す。それ以外の場所に入れている環境のために補う
            .. HasDotnetRoot() ? [] : (KeyValuePair<string, string>[])[new("DOTNET_ROOT", _sdk.DotnetRoot)],
            .. request.IsNative ? [] : AppStack.GetEnvironment(app.TargetFramework),
            .. profile.Environment,
        ];

        string assembly = Path.Combine(layout.Directory, app.AssemblyName + ".dll");
        bool usesTestHost = request.IsTest && TestProject.UsesTestHost(model.App, app, request.UsesTestFilter);
        // Windows の実行ファイルには、アイコンやマニフェストなどが入っていない。テストのアダプターのためだけに置いてある
        bool useAppHost = app.Host?.AppHostFile.Length > 0 && !usesTestHost && !OperatingSystem.IsWindows();
        string[] projectDirectories = [.. model.Projects
            .Select(x => Path.GetDirectoryName(x.ProjectPath)!)
            .Where(x => !x.StartsWith(_directory, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)];

        return new PreparedApp
        {
            ErrorCount = errorCount,
            Executable = useAppHost ? Path.Combine(layout.Directory, app.AssemblyName) : _sdk.DotnetPath,
            HostArguments =
            [
                .. usesTestHost ? TestProject.GetArguments(model.App, assembly) : useAppHost ? [] : ["exec", assembly],
                .. usesTestHost ? [] : LaunchProfile.SplitArguments(model.App.RunArguments),
            ],
            DefaultArguments = profile.Arguments,
            WorkingDirectory = usesTestHost ? "" : model.App.RunWorkingDirectory,
            Environment = environment,
            IsInterpreted = !request.IsNative,
            BuildId = GetRunId(prepared?.BuildId),
            FixedId = GetRunId(prepared?.FixedId),
            WatchDirectories = projectDirectories,
            ShallowWatchDirectories = [.. model.ProjectFiles.Select(x => Path.GetDirectoryName(x)!)
                .Concat(model.ExternalSourceDirectories)
                .Distinct(StringComparer.Ordinal)],
        };

        // 起動のしかたが変わったときにも、起動し直す必要がある
        string GetRunId(string? id)
            => CslivePaths.ShortHash(string.Join('\n', [id ?? "", .. profile.Environment.Select(x => $"{x.Key}={x.Value}"), .. profile.Arguments]));
    }

    private static bool HasDotnetRoot()
        => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(x => x.StartsWith("DOTNET_ROOT", StringComparison.Ordinal));
}

/// <summary>前回の準備に使ったファイルの一覧と、その時点の状態。</summary>
internal sealed class PreparedState
{
    public required string[] Inputs { get; init; }

    public required string Fingerprint { get; init; }

    /// <summary>配置した内容を表す値。確認だけで配置していない場合は空。</summary>
    public required string BuildId { get; init; }

    /// <summary>配置した内容のうち、アプリの実行中には差し替えられないものを表す値。</summary>
    public required string FixedId { get; init; }

    /// <param name="inputs">入力のファイルと、読み込む前の時点での状態。</param>
    public static PreparedState Create(IEnumerable<(string Path, FileStamp Stamp)> inputs, string buildId, string fixedId)
    {
        (string Path, FileStamp Stamp)[] files = [.. inputs.DistinctBy(x => x.Path, StringComparer.Ordinal)];
        return new PreparedState { Inputs = [.. files.Select(x => x.Path)], Fingerprint = GetFingerprint(files), BuildId = buildId, FixedId = fixedId };
    }

    public bool IsUpToDate() => GetFingerprint(Inputs.Select(x => (x, FileStamp.Get(x)))) == Fingerprint;

    private static string GetFingerprint(IEnumerable<(string Path, FileStamp Stamp)> inputs)
    {
        using var fingerprint = new Fingerprint();
        foreach ((string path, FileStamp stamp) in inputs)
        {
            fingerprint.AddFile(path, stamp);
        }

        return fingerprint.ToHexString();
    }

    public static PreparedState? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), PreparedStateJsonContext.Default.PreparedState) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Save(string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(this, PreparedStateJsonContext.Default.PreparedState));
}

[JsonSerializable(typeof(PreparedState))]
internal sealed partial class PreparedStateJsonContext : JsonSerializerContext;

/// <summary>今回の変換で行ったこと。</summary>
internal sealed record BuildSummary(int CompiledProjects, int TotalProjects, int LoweredMethods, int InterpretedMethods, int NativeMethods)
{
    public static BuildSummary None { get; } = new(0, 0, 0, 0, 0);

    public LocalizedText Describe()
        => CompiledProjects == 0
            ? new("no changes", "変更なし")
            : new(
                $"{CompiledProjects}/{TotalProjects} projects, {LoweredMethods} methods converted, {InterpretedMethods} interpreted / {NativeMethods} native",
                $"{CompiledProjects}/{TotalProjects} プロジェクト, {LoweredMethods} メソッドを変換, 解釈実行 {InterpretedMethods} / ネイティブ {NativeMethods}");
}
