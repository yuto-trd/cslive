using System.Collections.Concurrent;
using Cslive.Cli;
using Cslive.Compilation;
using Cslive.Evaluation;
using Cslive.Interpretation;
using Cslive.Model;
using Cslive.Running;

namespace Cslive.Preparation;

/// <summary>参照関係に従ってプロジェクトを順に変換し、アプリのフォルダーに配置する。</summary>
/// <param name="sourceRoot">ソースの一番上のフォルダー。</param>
internal sealed class SolutionBuilder(string directory, string sourceRoot, bool isNative)
{
    private const int MaxReportedErrors = 50;
    private const int MaxReportedNativeMethods = 200;

    // 参照アセンブリとジェネレーターは、プロジェクトをまたいで共有できる
    private readonly MetadataReferenceCache _references = new();
    private readonly AnalyzerLoader _analyzerLoader = new();
    private readonly Dictionary<string, ProjectCompiler> _compilers = new(StringComparer.Ordinal);
    private Dictionary<string, ProjectModel> _projects = [];

    // デバッガーが PDB を検証しても問題がないように、--native では後から書き換える必要のない形で出力する
    private LocalPaths _paths = new(sourceRoot, directory, "", !isNative);

    private string GeneratorsDirectory { get; } = Path.Combine(directory, "generators");

    /// <returns>結果。エラーがあれば表示して null を返す。</returns>
    public (PreparedState State, BuildSummary Summary)? Build(PrepareRequest request, SolutionModel model, ProjectModel app, AppLayout layout)
    {
        _projects = model.Projects.ToDictionary(x => x.Id, StringComparer.Ordinal);
        _paths = new LocalPaths(sourceRoot, directory, app.SourceRevision, !isNative);
        Validate(model.App, app, request.CheckOnly);
        Log.Trace("load compiler");
        UpdateCompilers(model);
        Log.Trace("parse arguments");
        if (CompileAsync(app, request).GetAwaiter().GetResult() is not { } outputs)
        {
            return null;
        }

        Log.Trace("convert");

        // 次回はこれらが変わっていないことだけを確認すれば、何もせずに起動できる
        FileCopy[] files = [.. GetLayout(model, app, outputs)];
        (string, FileStamp)[] inputs = [.. outputs.Values.SelectMany(x => x.Inputs)
            .Concat(files.Where(x => !PathUtility.IsUnderAny(x.Source, model.ImmutableRoots)).Select(x => (x.Source, FileStamp.Get(x.Source))))];
        Dictionary<string, string> fixedKeys = outputs.Values
            .Where(x => x.FixedKey.Length > 0)
            .SelectMany(x => x.ReplaceableFiles.Select(y => (y.Source, x.FixedKey)))
            .ToDictionary(StringComparer.Ordinal);
        (string buildId, string fixedId) = request.CheckOnly ? ("", "") : layout.Update(files, _paths, fixedKeys);
        var state = PreparedState.Create(inputs, buildId, fixedId);

        ReportNativeMethods(outputs);
        return (state, new BuildSummary(
            outputs.Values.Count(x => x.Compiled),
            outputs.Count,
            outputs.Values.Sum(x => x.LoweredMethods),
            outputs.Values.Sum(x => x.MethodCount - x.NativeMethods.Count),
            outputs.Values.Sum(x => x.NativeMethods.Count)));
    }

    /// <summary>正しく動かないと分かっている構成を、実行する前に知らせる。</summary>
    private void Validate(AppModel run, ProjectModel app, bool checkOnly)
    {
        if (!checkOnly && app.OutputType is not ("Exe" or "WinExe"))
        {
            throw new CsliveException(
                $"{Path.GetFileName(app.ProjectPath)} is not an executable project (OutputType: {app.OutputType}).",
                $"{Path.GetFileName(app.ProjectPath)} は実行可能なプロジェクトではありません (OutputType: {app.OutputType})。");
        }

        if (!checkOnly && run.CustomRunCommand is { Length: > 0 } command)
        {
            throw new CsliveException(
                $"Projects that start with their own run command are not supported ({command}).\nUse `dotnet run` instead.",
                $"独自の起動コマンドを使う種類のプロジェクトには対応していません ({command})。\n`dotnet run` を使ってください。");
        }

        foreach (ProjectModel project in GetReferencedProjects(app, includeGenerators: true))
        {
            string name = Path.GetFileName(project.ProjectPath);
            if (!Path.GetExtension(project.ProjectPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                throw new CsliveException(
                    $"Cannot run because a project that is not C# is referenced: {name}\nUse `dotnet run` instead.",
                    $"C# 以外のプロジェクトを参照しているため実行できません: {name}\n`dotnet run` を使ってください。");
            }

            if (project.Weavers.Length > 0)
            {
                string weavers = string.Join(", ", project.Weavers);
                Terminal.Write(
                    MessageKind.Warning,
                    $"cslive: {name} runs without the changes that {weavers} would make after compilation. The app may behave differently from `dotnet run`.",
                    $"cslive: {name} が使う {weavers} によるコンパイル後の書き換えは適用されません。`dotnet run` と動作が変わる可能性があります。");
            }
        }
    }

    private void UpdateCompilers(SolutionModel model)
    {
        // 参照をたどって必要になったものだけを対象にする
        ProjectModel app = _projects[model.App.ProjectId];
        ProjectModel[] targets = [.. GetReferencedProjects(app, includeGenerators: true)];
        HashSet<string> libraries = [.. GetReferencedProjects(app, includeGenerators: false).Select(x => x.Id)];
        foreach (ProjectModel project in targets)
        {
            if (_compilers.TryGetValue(project.Id, out ProjectCompiler? compiler))
            {
                compiler.Update(project, model.ImmutableRoots, _paths);
            }
            else
            {
                // ジェネレーターはアプリではなくコンパイラの中で動くので、解釈実行の対象にしない
                _compilers[project.Id] = new ProjectCompiler(
                    project, model.ImmutableRoots, Path.Combine(directory, "out"), _paths, _references, _analyzerLoader, !isNative && libraries.Contains(project.Id));
            }
        }

        foreach (string removed in _compilers.Keys.Except(targets.Select(x => x.Id)).ToArray())
        {
            _compilers.Remove(removed);
        }
    }

    /// <returns>プロジェクトの ID から結果への対応。エラーがあれば表示して null を返す。</returns>
    private async Task<Dictionary<string, ProjectOutput>?> CompileAsync(ProjectModel app, PrepareRequest request)
    {
        ProjectCompiler[] targets = [.. GetReferencedProjects(app, includeGenerators: true).Select(x => _compilers[x.Id])];
        var references = targets.ToDictionary(x => x.Model.Id, _ => NewCompletion<ReferenceOutput?>(), StringComparer.Ordinal);
        var completions = targets.ToDictionary(x => x.Model.Id, _ => NewCompletion<ProjectOutput?>(), StringComparer.Ordinal);
        var errors = new ConcurrentQueue<(ProjectModel Project, CompileError Error)>();
        HashSet<string> referenced = [.. targets
            .SelectMany(x => x.Model.References)
            .Where(x => x.ReferenceOutputAssembly && !IsGenerator(x))
            .Select(x => x.Id)];

        await Task.WhenAll(targets.Select(compiler => Task.Run(async () =>
        {
            ProjectModel project = compiler.Model;
            try
            {
                completions[project.Id].SetResult(await CompileProjectAsync(compiler));
            }
            catch (Exception e)
            {
                completions[project.Id].SetException(e);
                _ = completions[project.Id].Task.Exception;
                throw;
            }
            finally
            {
                // 失敗した場合に、待っている参照元を必ず解放する
                references[project.Id].TrySetResult(null);
            }
        })));

        if (!errors.IsEmpty)
        {
            ReportErrors(errors, request);
            return null;
        }

        if (completions.Values.Any(x => x.Task.Result is not { Success: true }))
        {
            throw new CsliveException(
                $"Compilation failed, but the cause could not be determined. Check the log: {CslivePaths.LogFile}",
                $"コンパイルに失敗しましたが、原因を特定できませんでした。ログを確認してください: {CslivePaths.LogFile}");
        }

        Dictionary<string, ProjectOutput> outputs = targets.ToDictionary(x => x.Model.Id, x => completions[x.Model.Id].Task.Result!, StringComparer.Ordinal);
        RemoveOldGenerators(outputs.Values);
        return outputs;

        async Task<ProjectOutput?> CompileProjectAsync(ProjectCompiler compiler)
        {
            var dependencies = new Dictionary<string, ReferenceOutput>(StringComparer.Ordinal);
            var generators = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (ProjectReferenceModel reference in compiler.Model.References)
            {
                if (IsGenerator(reference))
                {
                    if (await completions[reference.Id].Task is not { Success: true } output)
                    {
                        return null;
                    }

                    string path = PublishGenerator(_compilers[reference.Id].Model, output);
                    foreach (string outputPath in _compilers[reference.Id].Model.OutputPaths)
                    {
                        generators[outputPath] = path;
                    }
                }
                else if (reference.ReferenceOutputAssembly)
                {
                    if (await references[reference.Id].Task is not { } output)
                    {
                        // 参照先のエラーだけを見せる。ここで続けても、連鎖したエラーが増えるだけになる
                        return null;
                    }

                    foreach (string outputPath in _compilers[reference.Id].Model.OutputPaths)
                    {
                        dependencies[outputPath] = output;
                    }
                }
            }

            return await compiler.CompileAsync(
                dependencies,
                generators,
                referenced.Contains(compiler.Model.Id) ? x => references[compiler.Model.Id].TrySetResult(x) : null,
                () => GetAssembliesAsync(compiler.Model),
                x => errors.Enqueue((compiler.Model, x)),
                CancellationToken.None);
        }

        async Task<IReadOnlyDictionary<string, string>?> GetAssembliesAsync(ProjectModel project)
        {
            var assemblies = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (ProjectReferenceModel reference in project.References.Where(x => !IsGenerator(x) && x.ReferenceOutputAssembly))
            {
                if (await completions[reference.Id].Task is not { Success: true } output)
                {
                    return null;
                }

                foreach (string outputPath in _compilers[reference.Id].Model.OutputPaths)
                {
                    assemblies[outputPath] = output.AssemblyPath;
                }
            }

            return assemblies;
        }
    }

    /// <summary>
    /// 一度読み込んだアセンブリは差し替えられないため、ソリューション内のジェネレーターは内容ごとに別のフォルダーへ置く。
    /// </summary>
    private string PublishGenerator(ProjectModel project, ProjectOutput output)
    {
        string target = Path.Combine(GeneratorsDirectory, output.Fingerprint);
        AtomicDirectory.EnsureCreated(target, temporary =>
        {
            foreach (FileCopy dependency in project.CopyLocal)
            {
                File.Copy(dependency.Source, Path.Combine(temporary, Path.GetFileName(dependency.Target)), overwrite: true);
            }

            File.Copy(output.AssemblyPath, Path.Combine(temporary, Path.GetFileName(output.AssemblyPath)), overwrite: true);
        });
        return Path.Combine(target, Path.GetFileName(output.AssemblyPath));
    }

    /// <summary>今回使わなかった古い版を消す。</summary>
    private void RemoveOldGenerators(IEnumerable<ProjectOutput> outputs)
    {
        if (!Directory.Exists(GeneratorsDirectory))
        {
            return;
        }

        HashSet<string> current = [.. outputs.Select(x => x.Fingerprint)];
        foreach (string old in Directory.GetDirectories(GeneratorsDirectory).Where(x => !current.Contains(Path.GetFileName(x))))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Windows では、監視を始めてから読み込んだ版を消せない。次に起動して変換したときに消える
            }
        }
    }

    private static bool IsGenerator(ProjectReferenceModel reference)
        => reference.OutputItemType.Equals("Analyzer", StringComparison.OrdinalIgnoreCase);

    /// <summary>自分自身と、直接または間接に参照しているプロジェクト。</summary>
    private IEnumerable<ProjectModel> GetReferencedProjects(ProjectModel root, bool includeGenerators)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var pending = new Queue<ProjectModel>([root]);
        while (pending.TryDequeue(out ProjectModel? project))
        {
            yield return project;
            foreach (ProjectReferenceModel reference in project.References)
            {
                bool needed = IsGenerator(reference) ? includeGenerators : reference.ReferenceOutputAssembly;
                if (needed && _projects.TryGetValue(reference.Id, out ProjectModel? target) && visited.Add(reference.Id))
                {
                    pending.Enqueue(target);
                }
            }
        }
    }

    private IEnumerable<FileCopy> GetLayout(SolutionModel model, ProjectModel app, Dictionary<string, ProjectOutput> outputs)
    {
        bool usesEngine = false;
        foreach (ProjectModel project in GetReferencedProjects(app, includeGenerators: false))
        {
            usesEngine |= outputs[project.Id].IsInterpreted;
            foreach (FileCopy file in outputs[project.Id].Files)
            {
                yield return file;
            }
        }

        if (usesEngine)
        {
            yield return new FileCopy(CslivePaths.EngineAssembly, Path.GetFileName(CslivePaths.EngineAssembly));
        }

        ProjectModel[] projects = [.. GetReferencedProjects(app, includeGenerators: false)];
        foreach (ProjectModel project in projects)
        {
            if (project.Host is not { } host)
            {
                continue;
            }

            (string depsFile, string runtimeConfigFile) = usesEngine
                ? EngineConfiguration.Create(host, Path.Combine(directory, "host", project.AssemblyName), projects, _paths)
                : (host.DepsFile, host.RuntimeConfigFile);
            yield return new FileCopy(depsFile, project.AssemblyName + ".deps.json");
            yield return new FileCopy(runtimeConfigFile, project.AssemblyName + ".runtimeconfig.json");
            if (host.AppHostFile.Length > 0)
            {
                yield return new FileCopy(host.AppHostFile, project.AssemblyName);
            }
        }

        foreach (FileCopy file in app.CopyLocal.Concat(model.App.Content))
        {
            yield return file;
        }
    }

    private static void ReportErrors(IEnumerable<(ProjectModel Project, CompileError Error)> errors, PrepareRequest request)
    {
        string[] lines = [.. errors
            .OrderBy(x => x.Error.Path, StringComparer.Ordinal)
            .ThenBy(x => x.Error.Line)
            .ThenBy(x => x.Error.Column)
            .Select(x => Format(x.Project, x.Error))
            .Distinct()];

        foreach (string line in lines.Take(MaxReportedErrors))
        {
            Terminal.Write(MessageKind.Error, line);
        }

        if (lines.Length > MaxReportedErrors)
        {
            Terminal.Write(MessageKind.Error, $"... and {lines.Length - MaxReportedErrors} more", $"... ほか {lines.Length - MaxReportedErrors} 件のエラー");
        }

        // `dotnet build` と同じ書式にして、エディターや端末のリンク機能がそのまま使えるようにする
        string Format(ProjectModel project, CompileError error)
        {
            string message = $"error {error.Code}: {error.GetMessage(UserLanguage.Culture)}";
            if (error.Path.Length == 0)
            {
                return $"{project.AssemblyName}: {message}";
            }

            string relative = Path.GetRelativePath(request.WorkingDirectory, error.Path);
            string path = relative.StartsWith("..", StringComparison.Ordinal) ? error.Path : relative;
            return error.Line > 0 ? $"{path}({error.Line},{error.Column}): {message}" : $"{path}: {message}";
        }
    }

    private static void ReportNativeMethods(Dictionary<string, ProjectOutput> outputs)
    {
        if (!Terminal.IsVerbose)
        {
            return;
        }

        NativeMethod[] methods = [.. outputs.Values.Where(x => x.Compiled).SelectMany(x => x.NativeMethods)];
        foreach (NativeMethod method in methods.Take(MaxReportedNativeMethods))
        {
            Terminal.Write(MessageKind.Detail,
                $"cslive: Running natively: {method.Location}: {method.Reason.English}",
                $"cslive: ネイティブのまま実行します: {method.Location}: {method.Reason.Japanese}");
        }

        if (methods.Length > MaxReportedNativeMethods)
        {
            Terminal.Write(MessageKind.Detail,
                $"cslive: ... and {methods.Length - MaxReportedNativeMethods} more",
                $"cslive: ... ほか {methods.Length - MaxReportedNativeMethods} 件");
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
