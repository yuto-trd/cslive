using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Cslive.Cli;
using Cslive.Model;
using Cslive.Preparation;

namespace Cslive.Evaluation;

/// <summary>
/// MSBuild にプロジェクトを評価させ、コンパイラ引数などを取り出す。
/// 結果はキャッシュし、プロジェクトの構成が変わらない限り MSBuild は二度と起動しない。
/// </summary>
internal sealed class Evaluator(string workspaceDirectory, string sdkDirectory)
{
    private const string TargetFramework = "TargetFramework";

    private static readonly string[] s_postBuildTargets =
        ["Build", "AfterBuild", "CoreBuild", "PostBuild", "PostBuildEvent", "PrepareForRun", "CopyFilesToOutputDirectory", "Compile", "AfterCompile"];

    private readonly string _cacheFile = Path.Combine(workspaceDirectory, "evaluation.json");
    private readonly string _modelDirectory = Path.Combine(workspaceDirectory, "model");
    private readonly string _artifactsDirectory = Path.Combine(workspaceDirectory, "artifacts");
    private readonly string _dotnetRoot = Path.GetFullPath(Path.Combine(sdkDirectory, "..", ".."));

    private SolutionModel? _model;

    /// <summary>前回の評価結果。最新とは限らない。</summary>
    public SolutionModel? LastModel => _model ??= LoadCache();

    public (SolutionModel Model, EvaluationKind Kind) GetModel(PrepareRequest request, FileBasedProgram? program)
    {
        bool restore = true;
        if (LastModel is { } last && !request.ForceEvaluation && program is not { IsStale: true })
        {
            bool projectFilesUnchanged = last.ProjectFilesFingerprint == EvaluationInputs.GetProjectFilesFingerprint(last);
            if (projectFilesUnchanged && last.InputsFingerprint == EvaluationInputs.GetInputsFingerprint(last))
            {
                return (last, EvaluationKind.Unchanged);
            }

            if (projectFilesUnchanged && UpdateSources(last) is { } updated)
            {
                return (_model = updated, EvaluationKind.SourcesUpdated);
            }

            restore = !projectFilesUnchanged;
        }

        // 失敗したときに古い結果が残らないようにする
        _model = null;
        File.Delete(_cacheFile);

        if (restore)
        {
            Terminal.ShowProgress("Evaluating the project...", "プロジェクトを解析しています...",
                new LocalizedText("only the first time or after a configuration change", "初回または構成の変更時のみ"));
        }
        else
        {
            Terminal.ShowProgress("Applying added or removed files...", "ファイル構成の変化を反映しています...");
        }

        DateTime startedAt = DateTime.UtcNow;
        SolutionModel model = RunMSBuild(request, program, restore);
        SaveCache(model, startedAt);
        _model = model;
        return (model, EvaluationKind.Evaluated);
    }

    private SolutionModel? UpdateSources(SolutionModel last)
    {
        if (last.OtherInputsFingerprint.Length == 0
            || last.OtherInputsFingerprint != EvaluationInputs.GetInputsFingerprint(last, includeSources: false)
            || DefaultSources.Update(last) is not { } projects)
        {
            return null;
        }

        SolutionModel model = last with { Projects = projects };
        model.InputsFingerprint = EvaluationInputs.GetInputsFingerprint(model);
        File.WriteAllBytes(_cacheFile, JsonSerializer.SerializeToUtf8Bytes(model, ModelJsonContext.Default.SolutionModel));
        return model;
    }

    private SolutionModel RunMSBuild(PrepareRequest request, FileBasedProgram? program, bool restore)
    {
        if (Directory.Exists(_modelDirectory))
        {
            Directory.Delete(_modelDirectory, recursive: true);
        }

        Directory.CreateDirectory(_modelDirectory);
        string importsFile = Path.Combine(_modelDirectory, "imports.txt");

        List<string> arguments =
        [
            "msbuild",
            program?.ProjectPath ?? request.EntryPath,
            "-target:CsliveCollectApp",
            "-nologo",
            "-maxCpuCount",
            // 評価が終わった後に、MSBuild の作業プロセスを残さない
            "-nodeReuse:false",
            "-verbosity:quiet",
            "-terminalLogger:off",
            $"-logger:Cslive.MSBuild.ImportLogger,{MSBuildAddIn.TasksAssembly};{importsFile}",
        ];

        List<(string Name, string Value)> properties =
        [
            ("Configuration", request.Configuration),
            ("CsliveTasksAssembly", MSBuildAddIn.TasksAssembly),
            ("CsliveModelDirectory", _modelDirectory + Path.DirectorySeparatorChar),
            ("CustomAfterMicrosoftCommonTargets", MSBuildAddIn.Targets),
            ("CustomAfterMicrosoftCommonCrossTargetingTargets", MSBuildAddIn.CrossTargetingTargets),
            // obj や bin をソースツリーに作らせない
            ("UseArtifactsOutput", "true"),
            ("ArtifactsPath", _artifactsDirectory),
            // 参照先もビルドはせず、csc の引数だけを取り出す (Cslive.targets を参照)
            ("BuildProjectReferences", "false"),
            // WPF の準備では C# のコンパイラも動く。終わった後に、コンパイラのサーバーを残さない
            ("UseSharedCompilation", "false"),
            // IL の書き換えはコンパイル後に cslive が行う
            ("EnableAvaloniaXamlCompilation", "false"),
            .. request.Framework.Length > 0 ? [(TargetFramework, request.Framework)] : ((string, string)[])[],
            .. request.Properties.Select(static x => (x[..x.IndexOf('=')], x[(x.IndexOf('=') + 1)..])),
        ];
        arguments.AddRange(properties.Select(static x => Property("property", x.Name, x.Value)));

        if (restore)
        {
            arguments.Add("-restore");

            // 参照先のプロジェクトは、別のフレームワークで使うことがある。`dotnet build -f` と同じく、復元するフレームワークは絞らない。
            // -restoreProperty を 1 つでも指定すると、復元では -property が使われなくなる
            if (properties.Any(static x => IsTargetFramework(x.Name)))
            {
                arguments.AddRange(properties.Where(static x => !IsTargetFramework(x.Name)).Select(static x => Property("restoreProperty", x.Name, x.Value)));
            }
        }

        (int exitCode, string output) = RunDotnet(arguments, Path.GetDirectoryName(request.EntryPath)!);

        string appFile = Path.Combine(_modelDirectory, "app.json");
        if (exitCode != 0 || !File.Exists(appFile))
        {
            throw ReportFailure(output, request.WorkingDirectory);
        }

        return ReadModel(appFile, importsFile);
    }

    private SolutionModel ReadModel(string appFile, string importsFile)
    {
        AppModel app = Read(appFile, ModelJsonContext.Default.AppModel);
        ProjectModel[] projects = [.. Directory.GetFiles(_modelDirectory, "project-*.json")
            .Select(x => Read(x, ModelJsonContext.Default.ProjectModel))
            .OrderBy(x => x.Id, StringComparer.Ordinal)];

        string[] immutableRoots = [_dotnetRoot, CslivePaths.CacheRoot, .. app.NuGetPackageRoot is { Length: > 0 } root ? [root] : (string[])[]];
        string[] projectFiles = [.. File.ReadAllLines(importsFile)
            .Select(Path.GetFullPath)
            .Where(x => !PathUtility.IsUnderAny(x, immutableRoots))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

        return new SolutionModel
        {
            App = app,
            Projects = projects,
            ProjectFiles = projectFiles,
            SkippedTargets = [.. projectFiles.SelectMany(FindSkippedTargets).Distinct(StringComparer.Ordinal)],
            ExternalSourceDirectories =
            [
                .. projects.SelectMany(GetExternalSourceDirectories)
                    .Where(x => !PathUtility.IsUnderAny(x, immutableRoots))
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
            ],
            ImmutableRoots = immutableRoots,
        };
    }

    /// <summary>ビルドの完了を待って動くターゲットを、利用者自身のプロジェクトファイルから探す。</summary>
    private static IEnumerable<string> FindSkippedTargets(string projectFile)
    {
        XElement root;
        try
        {
            root = XDocument.Load(projectFile).Root!;
        }
        catch (Exception e) when (e is XmlException or IOException)
        {
            return [];
        }

        return root.Elements()
            .Where(x => x.Name.LocalName == "Target")
            .Where(x => s_postBuildTargets.Contains((string?)x.Attribute("Name"), StringComparer.OrdinalIgnoreCase)
                || ((string?)x.Attribute("AfterTargets") ?? "").Split(';', StringSplitOptions.TrimEntries)
                    .Any(y => s_postBuildTargets.Contains(y, StringComparer.OrdinalIgnoreCase)))
            .Select(x => (string?)x.Attribute("Name"))
            .OfType<string>();
    }

    private static IEnumerable<string> GetExternalSourceDirectories(ProjectModel project)
    {
        string projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        return project.CommandLineArgs
            .Where(x => !x.StartsWith('/') || File.Exists(x))
            .Select(x => Path.GetDirectoryName(Path.GetFullPath(x.Trim('"'), projectDirectory))!)
            .Where(x => x != projectDirectory && !PathUtility.IsUnder(x, projectDirectory));
    }

    private void SaveCache(SolutionModel model, DateTime startedAt)
    {
        model.ProjectFilesFingerprint = EvaluationInputs.GetProjectFilesFingerprint(model);
        foreach (ProjectModel project in model.Projects)
        {
            project.FilesHash = DirectoryListing.GetHash(Path.GetDirectoryName(project.ProjectPath)!, recursive: true);
        }

        model.InputsFingerprint = EvaluationInputs.GetInputsFingerprint(model);
        model.OtherInputsFingerprint = EvaluationInputs.GetInputsFingerprint(model, includeSources: false);
        model.DefaultSourceProjects = DefaultSources.FindProjects(model);

        // 評価中に編集されたファイルは反映されたか分からないので、次回もう一度評価する
        if (model.ProjectFiles.Concat(model.Projects.SelectMany(x => x.EvaluationInputs)).Any(x => File.GetLastWriteTimeUtc(x) > startedAt))
        {
            (model.InputsFingerprint, model.OtherInputsFingerprint) = ("", "");
        }

        File.WriteAllBytes(_cacheFile, JsonSerializer.SerializeToUtf8Bytes(model, ModelJsonContext.Default.SolutionModel));
    }

    private SolutionModel? LoadCache()
    {
        try
        {
            return File.Exists(_cacheFile) ? Read(_cacheFile, ModelJsonContext.Default.SolutionModel) : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Log.Write($"Could not read the cached evaluation: {e.Message}");
            return null;
        }
    }

    internal (int ExitCode, string Output) RunDotnet(IEnumerable<string> arguments, string workingDirectory, string? input = null)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(_dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };

        // 別の MSBuild から cslive が呼ばれた場合に、その内部用の設定を持ち込まない
        foreach (string name in (string[])["MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBuildLoadMicrosoftTargetsReadOnly"])
        {
            startInfo.Environment.Remove(name);
        }

        // 利用者が MSBuild サーバーを有効にしていても、cslive が起動した分は常駐させない
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
        startInfo.Environment["MSBUILDUSESERVER"] = "0";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["MSBUILDLOGIMPORTS"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        using Process process = Process.Start(startInfo) ?? throw new CsliveException("Could not start dotnet.", "dotnet を起動できませんでした。");
        if (input is not null)
        {
            process.StandardInput.WriteLine(input);
        }

        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.Result + error.Result);
    }

    /// <summary>MSBuild のエラーを表示し、最後に見せる例外を返す。</summary>
    private static CsliveException ReportFailure(string output, string workingDirectory)
    {
        string[] lines = [.. output.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct()];
        string[] errors = [.. lines.Where(x => x.Contains(": error ", StringComparison.Ordinal))];
        CsliveException? ownError = null;
        foreach (string line in errors.Length > 0 ? errors : lines)
        {
            if (DescribeOwnError(line) is { } description)
            {
                ownError = new CsliveException(description);
                continue;
            }

            Terminal.WriteLine(SourceError.Parse(line)?.Format(workingDirectory, Terminal.IsStyled, showsSource: true) ?? line);
        }

        return ownError ?? new CsliveException("Could not evaluate the project.", "プロジェクトを解析できませんでした。");
    }

    /// <summary>cslive 自身のターゲットが出したエラーを文にする。ターゲットは番号と値だけを出す。それ以外の行なら null。</summary>
    private static string? DescribeOwnError(string line)
    {
        const string Prefix = "error CSLIVE";
        int start = line.IndexOf(Prefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        string code = line.Substring(start + Prefix.Length, 4);
        string value = line[(line.IndexOf(": ", start, StringComparison.Ordinal) + 2)..line.LastIndexOf(" [", StringComparison.Ordinal)];
        return code switch
        {
            "1001" => UserLanguage.Select(
                $"This project targets more than one framework ({value}). Specify one of them with --framework.",
                $"このプロジェクトは複数のフレームワーク ({value}) を対象にしています。--framework で 1 つ指定してください。"),
            "1002" => UserLanguage.Select(
                $"Projects for {value} are not supported. Use `dotnet run` instead.",
                $"{value} 向けのプロジェクトには対応していません。`dotnet run` を使ってください。"),
            _ => null,
        };
    }

    private static bool IsTargetFramework(string name) => name.Equals(TargetFramework, StringComparison.OrdinalIgnoreCase);

    // MSBuild のコマンドラインでは ; と , が区切り、% がエスケープの開始文字になる
    private static string Property(string option, string name, string value)
        => $"-{option}:{name}={value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C")}";

    private static T Read<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => JsonSerializer.Deserialize(File.ReadAllBytes(path), typeInfo) ?? throw new JsonException($"{path} is empty.");
}
