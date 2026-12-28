using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Cslive.Evaluation;
using Cslive.Interpretation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cslive.Compilation;

/// <summary>ソースジェネレーターの入力。</summary>
/// <param name="Paths">動かすジェネレーターのアセンブリ。</param>
internal sealed record GeneratorInput(
    CSharpCompilation Compilation,
    string[] Paths,
    CSharpParseOptions ParseOptions,
    (string Path, FileStamp Stamp)[] AdditionalFiles,
    AnalyzerConfigOptionsProvider Options,
    LocalPaths LocalPaths);

/// <summary>ソースジェネレーターの出力を加えた結果。</summary>
/// <param name="Errors">ジェネレーターが報告したエラー。</param>
/// <param name="Crashes">ジェネレーターの異常終了。csc では警告なので、これだけでは失敗とみなさない。</param>
/// <param name="Confirmation">前回の出力を仮に使っている場合の、確認の結果。正しければ、同じ Compilation を返す。</param>
internal sealed record GeneratorRun(CSharpCompilation Compilation, IReadOnlyList<CompileError> Errors, IReadOnlyList<CompileError> Crashes, Task<GeneratorRun>? Confirmation = null);

/// <summary>
/// ソースジェネレーターを動かす。読み込んで動かすだけで、本体を 1 行編集したときの所要時間の半分以上を占めることがある。
/// ほとんどのジェネレーターは宣言だけを見るので、本体しか変わっていなければ前回の出力を使う。
/// </summary>
/// <param name="cacheFile">前回の出力を保存するファイル。</param>
internal sealed class GeneratorRunner(string cacheFile, string projectName, AnalyzerLoader loader)
{
    // 監視している間は、変わった入力だけを処理できるように、動かした組み合わせごとに状態を残しておく
    private readonly ConcurrentDictionary<string, DriverState> _drivers = new(StringComparer.Ordinal);

    public void Reset() => _drivers.Clear();

    /// <param name="key">メソッドの本体を除いた、入力を表す値。前回の出力を使ってはいけない場合は null。</param>
    public GeneratorRun Start(GeneratorInput input, string? key, CancellationToken cancellationToken)
    {
        if (key is null)
        {
            return RunAll(input, cancellationToken).Run;
        }

        if (GeneratedSources.Load(cacheFile) is not { } previous || previous.Key != key || (previous.Root.Length > 0 && previous.Root != input.LocalPaths.Root))
        {
            (GeneratorRun run, GeneratorOutput[] outputs) = RunAll(input, cancellationToken);
            Save(input, run, key, outputs);
            return run;
        }

        var assumed = new GeneratorRun(input.Compilation.AddSyntaxTrees(previous.Parse(input.ParseOptions, cancellationToken)), [], []);
        return previous.Outputs.All(x => x.Dependency == BodyDependency.Independent)
            ? assumed
            : assumed with { Confirmation = Task.Run(() => Confirm(assumed, previous, input, cancellationToken), cancellationToken) };
    }

    /// <summary>
    /// コンパイルエラーになった。本体を調べるジェネレーターを見分け損なっていても直せるように、次は必ず動かして確かめる。
    /// </summary>
    public void Distrust()
    {
        if (GeneratedSources.Load(cacheFile) is { } previous)
        {
            (previous with { Outputs = [.. previous.Outputs.Select(x => x with { Dependency = BodyDependency.Dependent })] }).Save(cacheFile);
        }
    }

    /// <summary>前回の出力が、今回も正しいかどうかを確かめる。</summary>
    private GeneratorRun Confirm(GeneratorRun assumed, GeneratedSources previous, GeneratorInput input, CancellationToken cancellationToken)
    {
        GeneratorOutput[] outputs = Classify(previous.Outputs, input, cancellationToken);
        GeneratorOutput[] dependent = [.. outputs.Where(x => x.Dependency == BodyDependency.Dependent)];
        if (dependent.Length > 0)
        {
            // 本体を調べるものだけを動かす。ほかのジェネレーターが用意する属性などがないせいで結果が変わることもあるので、
            // 違っていたら、すべてを動かして判断する
            GeneratorOutput[] current = [.. dependent.AsParallel().WithDegreeOfParallelism(Math.Min(dependent.Length, Environment.ProcessorCount))
                .SelectMany(x => Run(input, x.Type, GetPaths([x], input), y => y == x.Type, cancellationToken).Outputs)];
            if (!HasSameFiles(dependent, current))
            {
                (GeneratorRun run, GeneratorOutput[] actual) = RunAll(input, cancellationToken);
                GeneratorOutput[] classified = [.. actual.Select(x => x with { Dependency = outputs.FirstOrDefault(y => y.Type == x.Type)?.Dependency ?? BodyDependency.Unknown })];
                Save(input, run, previous.Key, classified);
                return run.Errors.Count == 0 && HasSameFiles(outputs, actual) ? assumed : run;
            }
        }

        if (!outputs.SequenceEqual(previous.Outputs))
        {
            (previous with { Outputs = outputs }).Save(cacheFile);
        }

        return assumed;
    }

    /// <summary>まだ調べていないジェネレーターが、本体を調べるものかどうかを見分ける。</summary>
    private GeneratorOutput[] Classify(GeneratorOutput[] outputs, GeneratorInput input, CancellationToken cancellationToken)
    {
        GeneratorOutput[] unknown = [.. outputs.Where(x => x.Dependency == BodyDependency.Unknown)];
        if (unknown.Length == 0)
        {
            return outputs;
        }

        HashSet<string> candidates = [.. unknown.AsParallel().Where(x =>
        {
            string? reason = GeneratorInspector.FindBodyAccess(input.LocalPaths.Restore(x.Assembly), x.Type);
            if (reason is not null)
            {
                Log.Write($"{projectName}: {x.Type} runs on every edit ({reason})");
            }

            return reason is null;
        }).Select(x => x.Type)];
        GeneratorOutput[] tested = [];
        if (candidates.Count > 0)
        {
            // 本体をすべて取り除いても出力が同じなら、次からは本体を編集しても動かさなくてよい
            var trees = new SyntaxTree[input.Compilation.SyntaxTrees.Length];
            Parallel.For(0, trees.Length, i => trees[i] = MethodBody.RemoveBodies(input.Compilation.SyntaxTrees[i], cancellationToken));
            GeneratorInput empty = input with { Compilation = input.Compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees) };
            tested = CreateDriver(empty, GetPaths([.. unknown.Where(x => candidates.Contains(x.Type))], input), candidates.Contains).Run(empty, cancellationToken).Outputs;
        }

        return [.. outputs.Select(x => x.Dependency != BodyDependency.Unknown ? x : x with
        {
            Dependency = tested.FirstOrDefault(y => y.Type == x.Type)?.HasSameFiles(x) == true ? BodyDependency.Independent : BodyDependency.Dependent,
        })];
    }

    private static bool HasSameFiles(GeneratorOutput[] expected, GeneratorOutput[] actual)
        => expected.Length == actual.Length && expected.All(x => actual.FirstOrDefault(y => y.Type == x.Type)?.HasSameFiles(x) == true);

    private static string[] GetPaths(GeneratorOutput[] outputs, GeneratorInput input)
        => [.. outputs.Select(x => input.LocalPaths.Restore(x.Assembly)).Distinct(StringComparer.Ordinal)];

    private void Save(GeneratorInput input, GeneratorRun run, string key, GeneratorOutput[] outputs)
    {
        if (run.Errors.Count > 0 || run.Crashes.Count > 0)
        {
            File.Delete(cacheFile);
            return;
        }

        GeneratedSources.Create(key, input.LocalPaths, outputs).Save(cacheFile);
    }

    private (GeneratorRun Run, GeneratorOutput[] Outputs) RunAll(GeneratorInput input, CancellationToken cancellationToken)
        => Run(input, string.Join('\n', input.Paths), input.Paths, static _ => true, cancellationToken);

    /// <param name="key">動かすジェネレーターの組を区別する名前。</param>
    /// <param name="filter">動かすクラスを、名前で選ぶ。</param>
    private (GeneratorRun Run, GeneratorOutput[] Outputs) Run(GeneratorInput input, string key, string[] paths, Func<string, bool> filter, CancellationToken cancellationToken)
    {
        DriverState state = _drivers.GetOrAdd(key, _ => CreateDriver(input, paths, filter));
        (CSharpCompilation compilation, ImmutableArray<Diagnostic> diagnostics, GeneratorOutput[] outputs) = state.Run(input, cancellationToken);
        List<CompileError> errors = [];
        List<CompileError> crashes = [];
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                errors.Add(CompileError.FromDiagnostic(diagnostic));
            }
            else if (diagnostic.Id is "CS8784" or "CS8785")
            {
                // スタックトレースまで含まれるので、全体はログに残し、最初の行だけを見せる
                Log.Write($"{projectName}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}");
                CompileError crash = CompileError.FromDiagnostic(diagnostic);
                crashes.Add(crash with { GetMessage = x => crash.GetMessage(x).Split('\n')[0].TrimEnd() });
            }
        }

        return (new GeneratorRun(compilation, errors, crashes), outputs);
    }

    private DriverState CreateDriver(GeneratorInput input, string[] paths, Func<string, bool> filter)
    {
        foreach (string path in paths)
        {
            loader.AddDependencyLocation(path);
        }

        List<(string Path, ISourceGenerator Generator)> generators = [];
        foreach (string path in paths)
        {
            var reference = new AnalyzerFileReference(path, loader);
            reference.AnalyzerLoadFailed += (_, e) => Log.Write($"Could not load {path}: {e.Message}");
            generators.AddRange(reference.GetGenerators(LanguageNames.CSharp).Where(x => filter(x.GetGeneratorType().FullName!)).Select(x => (path, x)));
        }

        return new DriverState(generators, input);
    }

    /// <summary>ジェネレーターの組と、その処理の途中の状態。</summary>
    private sealed class DriverState
    {
        private readonly Dictionary<ISourceGenerator, string> _paths;
        private readonly Dictionary<string, (FileStamp Stamp, AdditionalFile File)> _additionalFiles;
        private AnalyzerConfigOptionsProvider _options;
        private GeneratorDriver _driver;

        public DriverState(List<(string Path, ISourceGenerator Generator)> generators, GeneratorInput input)
        {
            _paths = generators.ToDictionary(x => x.Generator, x => x.Path);
            _additionalFiles = input.AdditionalFiles.ToDictionary(x => x.Path, x => (x.Stamp, new AdditionalFile(x.Path)), StringComparer.Ordinal);
            _options = input.Options;
            _driver = CSharpGeneratorDriver.Create(
                generators.Select(x => x.Generator), _additionalFiles.Values.Select(x => x.File), input.ParseOptions, input.Options);
        }

        public (CSharpCompilation Compilation, ImmutableArray<Diagnostic> Diagnostics, GeneratorOutput[] Outputs) Run(GeneratorInput input, CancellationToken cancellationToken)
        {
            if (!ReferenceEquals(_options, input.Options))
            {
                _options = input.Options;
                _driver = _driver.WithUpdatedAnalyzerConfigOptions(input.Options);
            }

            foreach ((string path, FileStamp stamp) in input.AdditionalFiles)
            {
                (FileStamp previous, AdditionalFile file) = _additionalFiles[path];
                if (previous != stamp)
                {
                    var replacement = new AdditionalFile(path);
                    _driver = _driver.ReplaceAdditionalText(file, replacement);
                    _additionalFiles[path] = (stamp, replacement);
                }
            }

            (_driver, CSharpCompilation compilation, ImmutableArray<Diagnostic> diagnostics) = CompilerCulture.RunWithUserCulture(() =>
            {
                GeneratorDriver driver = _driver.RunGeneratorsAndUpdateCompilation(
                    input.Compilation, out Microsoft.CodeAnalysis.Compilation output, out ImmutableArray<Diagnostic> reported, cancellationToken);
                return (driver, (CSharpCompilation)output, reported);
            });
            return (compilation, diagnostics, [.. _driver.GetRunResult().Results.Select(x => new GeneratorOutput(
                input.LocalPaths.Normalize(_paths[x.Generator]),
                x.Generator.GetGeneratorType().FullName!,
                BodyDependency.Unknown,
                x.GeneratedSources.IsDefault ? [] : [.. x.GeneratedSources.Select(y => (y.SyntaxTree.FilePath, y.SourceText.ToString()))]))]);
        }
    }
}
