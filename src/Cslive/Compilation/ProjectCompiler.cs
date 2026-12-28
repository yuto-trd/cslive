using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Cslive.Cli;
using Cslive.Evaluation;
using Cslive.Interpretation;
using Cslive.Interpretation.Incremental;
using Cslive.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Compilation;

/// <summary>参照元のコンパイルに必要な情報。</summary>
/// <param name="Path">参照アセンブリ。</param>
/// <param name="Hash">公開 API の内容を表す値。</param>
/// <param name="Xaml">XAML から見える内容を表す値。XAML を組み込むプロジェクトにだけ影響する。</param>
internal sealed record ReferenceOutput(string Path, string Hash, string Xaml);

/// <summary>1 プロジェクト分のコンパイル結果。</summary>
/// <param name="Files">アプリのフォルダーに置くべき成果物。先頭は必ずアセンブリ本体。</param>
/// <param name="Fingerprint">入力全体を表す値。成果物の同一性の判定に使う。</param>
/// <param name="Inputs">入力のファイルと、読み込む前の時点での状態。</param>
internal sealed record ProjectOutput(
    bool Success, bool Compiled, IReadOnlyList<FileCopy> Files, string Fingerprint, IReadOnlyList<(string Path, FileStamp Stamp)> Inputs)
{
    public string AssemblyPath => Files[0].Source;

    /// <summary>XML ドキュメント。なければ null。</summary>
    public string? DocumentationPath { get; init; }

    /// <summary>アセンブリとそのデバッグ情報、IR、XML ドキュメント。メソッドの本体やコメントだけを編集したときに変わりうるもの。</summary>
    public IEnumerable<FileCopy> ReplaceableFiles
        => Files.Where(x => Path.GetFileNameWithoutExtension(x.Source) == Path.GetFileNameWithoutExtension(AssemblyPath) || Path.GetExtension(x.Source) == ".xml");

    /// <summary>解釈実行のエンジンを必要とするか。</summary>
    public bool IsInterpreted { get; init; }

    /// <summary>アプリの実行中には差し替えられない部分を表す値。これが同じなら、メソッドの本体だけが変わった。</summary>
    public string FixedKey { get; init; } = "";

    /// <summary>今回変換し直したメソッドの数。</summary>
    public int LoweredMethods { get; init; }

    public int MethodCount { get; init; }

    public IReadOnlyList<NativeMethod> NativeMethods { get; init; } = [];
}

/// <summary>
/// 1 プロジェクトの変換状態を保持し、変更された部分だけを作り直す。
/// 通常は、宣言だけを持つ「殻」のアセンブリと、解釈実行用の IR を出力する。
/// </summary>
internal sealed class ProjectCompiler
{
    private readonly MetadataReferenceCache _referenceCache;
    private readonly AnalyzerLoader _analyzerLoader;
    private readonly string _outputDirectory;
    private readonly string _stateFile;

    private readonly bool _allowsInterpretation;
    private readonly ModuleInterpreter _interpreter;
    private readonly GeneratorRunner _generators;

    private LocalPaths _paths;
    private ContentHashes _contents;
    private ProjectModel _model;
    private CSharpCommandLineArguments _arguments;
    private string[] _mutableReferences;
    private string[] _additionalFiles = [];
    private AvaloniaXamlCompiler? _xaml;

    private readonly CompilerState _state;
    private InterpretedModule? _module;

    // 生成コードは毎回ほぼ同じなので、圧縮済みの結果を構文木に紐付けて使い回す
    private readonly ConditionalWeakTable<SyntaxTree, EmbeddedText> _embeddedTexts = [];

    // メモリ上の状態。最初に必要になった時点で作る
    private readonly Dictionary<string, SourceFile> _sources = new(StringComparer.Ordinal);
    private CSharpCompilation? _compilation;
    private ImmutableArray<MetadataReference> _references = [];
    private AnalyzerConfig _analyzerConfig = AnalyzerConfig.Empty;
    private string _analyzerConfigKey = "";

    public ProjectCompiler(
        ProjectModel model,
        IReadOnlyCollection<string> immutableRoots,
        string outputRoot,
        LocalPaths paths,
        MetadataReferenceCache referenceCache,
        AnalyzerLoader analyzerLoader,
        bool allowsInterpretation)
    {
        _model = model;
        _paths = paths;
        _referenceCache = referenceCache;
        _analyzerLoader = analyzerLoader;
        _arguments = ParseArguments(model);
        _mutableReferences = GetMutableReferences(immutableRoots);
        _xaml = CreateXamlCompiler(model);
        _outputDirectory = Path.Combine(outputRoot, $"{model.AssemblyName}-{CslivePaths.ShortHash(paths.Normalize(model.Id))}");
        _stateFile = Path.Combine(_outputDirectory, "state.json");
        _interpreter = new ModuleInterpreter(Path.Combine(_outputDirectory, "module.cache"), IrPath, paths);
        _generators = new GeneratorRunner(Path.Combine(_outputDirectory, "generated.cache"), model.AssemblyName, analyzerLoader);
        _allowsInterpretation = allowsInterpretation;
        _state = CompilerState.Load(_stateFile);
        _contents = new ContentHashes(_state.Contents, paths);
    }

    public ProjectModel Model => _model;

    private string AssemblyFileName => _arguments.OutputFileName ?? _model.AssemblyName + ".dll";

    private string AssemblyPath => Path.Combine(_outputDirectory, AssemblyFileName);

    private string SymbolsPath => Path.ChangeExtension(AssemblyPath, ".pdb");

    private string ReferencePath => Path.Combine(_outputDirectory, "ref", AssemblyFileName);

    private string IrPath => Path.ChangeExtension(AssemblyPath, Cslive.Ir.IrFile.Extension);

    /// <summary>XML ドキュメント。GenerateDocumentationFile を指定していないプロジェクトでは null。</summary>
    private string? DocumentationPath => _arguments.DocumentationPath is { } path ? Path.Combine(_outputDirectory, Path.GetFileName(path)) : null;

    /// <summary>
    /// エンジンは .NET 8 以降のアプリで動く。殻のコードは C# 11 の機能を使うので、古い言語バージョンを指定したプロジェクトも対象外にする。
    /// </summary>
    private bool IsInterpreted => _allowsInterpretation
        && _model.TargetFramework.StartsWith("net", StringComparison.Ordinal)
        && Version.TryParse(_model.TargetFramework[3..].Split('-')[0], out Version? version) && version.Major is >= 8 and < 40
        && _arguments.ParseOptions.LanguageVersion >= LanguageVersion.CSharp11;

    /// <summary>参照先の XML ドキュメントを、ソースジェネレーターで読むか。</summary>
    /// <param name="outputPath">参照先の出力パス。</param>
    public bool ReadsDocumentation(string outputPath)
        => _arguments.AdditionalFiles.Any(x => x.Path == Path.ChangeExtension(outputPath, ".xml"));

    /// <summary>再評価の結果を反映する。引数が変わっていなければ、メモリ上の状態をそのまま使い続ける。</summary>
    public void Update(ProjectModel model, IReadOnlyCollection<string> immutableRoots, LocalPaths paths)
    {
        _paths = paths;
        _contents = new ContentHashes(_state.Contents, paths);
        if (ReferenceEquals(model, _model))
        {
            return;
        }

        bool sameArguments = model.CommandLineArgs.AsSpan().SequenceEqual(_model.CommandLineArgs);
        _model = model;
        _xaml = CreateXamlCompiler(model);
        if (sameArguments)
        {
            return;
        }

        CSharpParseOptions previousOptions = _arguments.ParseOptions;
        _arguments = ParseArguments(model);
        _mutableReferences = GetMutableReferences(immutableRoots);
        _compilation = null;
        _generators.Reset();
        if (!_arguments.ParseOptions.Equals(previousOptions))
        {
            _sources.Clear();
        }
    }

    /// <param name="dependencies">参照先の出力パスから、参照先のコンパイル結果への対応。</param>
    /// <param name="generators">このソリューション内のソースジェネレーターの出力パスから、コンパイル結果への対応。</param>
    /// <param name="documentation"><see cref="ReadsDocumentation"/> が true の参照先の出力パスから、XML ドキュメントへの対応。なければ null。</param>
    /// <param name="onReferenceReady">
    /// 公開 API が確定した時点で呼ばれる。メソッド本体のコンパイルを待たずに、参照元の処理を始められる。
    /// どこからも参照されていないプロジェクトでは null にして、参照アセンブリの生成を省く。
    /// </param>
    /// <param name="getAssembliesAsync">
    /// 参照先のコンパイルがすべて終わるのを待ち、出力パスから最終的なアセンブリへの対応を返す。参照先が失敗していれば null。
    /// </param>
    public async Task<ProjectOutput> CompileAsync(
        IReadOnlyDictionary<string, ReferenceOutput> dependencies,
        IReadOnlyDictionary<string, string> generators,
        IReadOnlyDictionary<string, string?> documentation,
        Action<ReferenceOutput>? onReferenceReady,
        Func<Task<IReadOnlyDictionary<string, string>?>> getAssembliesAsync,
        Action<CompileError> onError,
        CancellationToken cancellationToken)
    {
        var timer = new PhaseTimer();
        Dictionary<string, string?> documents = documentation.ToDictionary(x => Path.ChangeExtension(x.Key, ".xml"), x => x.Value, StringComparer.Ordinal);
        _additionalFiles = [.. _arguments.AdditionalFiles.Select(x => documents.TryGetValue(x.Path, out string? actual) ? actual : x.Path).OfType<string>().Distinct(StringComparer.Ordinal)];
        string fingerprint = GetFingerprint(generators, out Dictionary<string, FileStamp> stamps);
        Dictionary<string, ReferenceVersion> references = dependencies.ToDictionary(x => _paths.Normalize(x.Key), x => new ReferenceVersion(x.Value.Hash, _xaml is null ? "" : x.Value.Xaml), StringComparer.Ordinal);
        bool hasOutput = File.Exists(AssemblyPath) && (onReferenceReady is null || File.Exists(ReferencePath)) && (DocumentationPath is null || File.Exists(DocumentationPath));
        bool isUnchanged = hasOutput && fingerprint == _state.Fingerprint;
        string contentFingerprint = "";
        if (!isUnchanged)
        {
            // ブランチを切り替えて戻した場合や、別の worktree の結果を引き継いだ場合は、更新日時が違うだけのことがある
            contentFingerprint = GetContentFingerprint(generators);
            isUnchanged = hasOutput && contentFingerprint == _state.ContentFingerprint && IsUsableHere(_state.AssemblyRoot) && IsUsableHere(_state.IrRoot);
        }

        if (isUnchanged && (IsSame(references, _state.References) || !IsAffected(dependencies)))
        {
            if (fingerprint != _state.Fingerprint || !IsSame(references, _state.References))
            {
                _state.Fingerprint = fingerprint;
                _state.References = references;
                _state.Save(_stateFile);
            }

            onReferenceReady?.Invoke(CreateReference());
            return CreateOutput(success: true, compiled: false, stamps);
        }

        // 途中で失敗したり強制終了したりしたときに、前回の状態を最新とみなさないようにする
        Directory.CreateDirectory(Path.GetDirectoryName(ReferencePath)!);
        contentFingerprint = contentFingerprint.Length > 0 ? contentFingerprint : _state.ContentFingerprint;
        (_state.Fingerprint, _state.ContentFingerprint) = ("", "");
        _state.Save(_stateFile);
        timer.Mark("check changes");
        if (_xaml is not null && !_xaml.TryUpdateResources(_arguments.BaseDirectory!, onError))
        {
            return CreateOutput(success: false, compiled: true, stamps);
        }

        UpdateAnalyzerConfig();
        CSharpCompilation compilation = UpdateCompilation(dependencies, stamps, cancellationToken);
        timer.Mark("parse");
        if (IsInterpreted && _xaml is not null && (CompareReferences(dependencies) is not { } changes || _xaml.IsAffected(changes)))
        {
            _state.XamlEpoch++;
        }

        // ジェネレーターの出力は、メソッドの本体だけの編集ではまず変わらない。前回の出力のまま先へ進み、必要なら並行して確かめる
        GeneratorRun run = StartGenerators(compilation, generators, references, stamps, cancellationToken);
        timer.Mark("generators");
        CSharpCompilation source;
        while (true)
        {
            source = run.Compilation;
            List<CompileError> errors = [.. run.Errors];
            bool succeeded = TryConvert(source, dependencies, errors.Count > 0, run.Confirmation is null ? onReferenceReady : null, onReferenceReady is not null, errors.Add, timer, cancellationToken);
            if (run.Confirmation is { } confirmation)
            {
                GeneratorRun confirmed = await confirmation;
                timer.Mark("confirm generators");
                if (confirmed.Compilation != run.Compilation)
                {
                    run = confirmed;
                    continue;
                }

                if (_state.ReferenceHash.Length > 0)
                {
                    onReferenceReady?.Invoke(CreateReference());
                }
            }

            errors.ForEach(onError);
            if (succeeded)
            {
                break;
            }

            // ほかのエラーは、生成されるはずのコードが足りないせいで起きていることが多い
            run.Crashes.ToList().ForEach(onError);
            _generators.Distrust();
            return CreateOutput(success: false, compiled: true, stamps);
        }

        Task documentationTask = UpdateDocumentationAsync(source, _module is null ? fingerprint : GetDocumentationKey(source, references, cancellationToken), cancellationToken);

        // 殻もリソースも XAML も前回と同じなら、アセンブリは作り直さなくてよい
        if ((_module is null || GetAssemblyKey(dependencies) != _state.AssemblyKey || !File.Exists(AssemblyPath))
            && !await TryBuildAssemblyAsync(source, compilation, dependencies, getAssembliesAsync, onError, timer, cancellationToken))
        {
            _interpreter.Discard();
            await documentationTask;
            return CreateOutput(success: false, compiled: true, stamps);
        }

        await documentationTask;
        if (_module is not null)
        {
            WriteAtomically(IrPath, _module.Ir);
            _interpreter.Save();
        }

        _state.Fingerprint = fingerprint;
        _state.ContentFingerprint = contentFingerprint;
        _state.References = references;
        _state.Save(_stateFile);
        timer.Mark("finish");
        Log.Write($"{_model.AssemblyName}: {timer}");
        return CreateOutput(success: true, compiled: true, stamps);
    }

    /// <summary>エラーを確認し、メソッドを変換する。</summary>
    /// <param name="onReferenceReady">公開 API が確定したことを、ここで知らせてよい場合だけ渡す。</param>
    private bool TryConvert(
        CSharpCompilation source,
        IReadOnlyDictionary<string, ReferenceOutput> dependencies,
        bool hasGeneratorErrors,
        Action<ReferenceOutput>? onReferenceReady,
        bool isReferenced,
        Action<CompileError> onError,
        PhaseTimer timer,
        CancellationToken cancellationToken)
    {
        if (IsInterpreted)
        {
            _interpreter.Analyze(source, GetSourceTrees(), GetEnvironmentKey(), CompareReferences(dependencies), _referenceCache.Get(CslivePaths.EngineAssembly, MetadataReferenceProperties.Assembly));
            timer.Mark("analyze impact");
        }

        if (isReferenced)
        {
            // 参照アセンブリの生成はメソッド本体を見ないので速い。先に済ませて参照元を待たせない
            bool isKept = IsInterpreted && File.Exists(ReferencePath) && _interpreter.KeepsReference(_state.ReferenceHash);
            if (!isKept && !TryEmitReference(source, onError, cancellationToken))
            {
                return false;
            }

            onReferenceReady?.Invoke(CreateReference());
            timer.Mark("reference assembly");
        }

        // 生成されるはずのコードが足りないので、続けても無関係なエラーが増えるだけになる
        if (hasGeneratorErrors)
        {
            return false;
        }

        _module = null;
        if (!IsInterpreted)
        {
            return true;
        }

        if (!Report(_interpreter.GetDiagnostics(cancellationToken), onError))
        {
            return false;
        }

        timer.Mark("check errors");
        _interpreter.Lower(cancellationToken);
        _module = _interpreter.CreateModule(_state.ReferenceHash, cancellationToken);
        _state.IrRoot = _paths.IsLocal(_module.Ir) ? _paths.Root : "";
        timer.Mark("lower to IR");
        return true;
    }

    private SyntaxTree[] GetSourceTrees() => [.. _arguments.SourceFiles.Select(x => _sources[x.Path].Tree).Distinct()];

    /// <param name="root">結果に含まれる絶対パスの、ソースの場所。含まれなければ空。</param>
    private bool IsUsableHere(string root) => root.Length == 0 || root == _paths.Root;

    /// <summary>参照先の変更が、このプロジェクトに関係するか。関係しないと言い切れない場合も true を返す。</summary>
    private bool IsAffected(IReadOnlyDictionary<string, ReferenceOutput> dependencies)
        => !IsInterpreted

            // ジェネレーターは、参照先の型を調べてコードを生成することがある
            || _state.UsesGenerators
            || _xaml is not null
            || CompareReferences(dependencies) is not { } changes
            || _interpreter.IsAffected(changes);

    /// <summary>前回から変わった、参照先の公開 API を調べる。</summary>
    /// <returns>前回の情報が残っておらず、比べられない場合は null。</returns>
    private NameChanges? CompareReferences(IReadOnlyDictionary<string, ReferenceOutput> dependencies)
    {
        if (dependencies.Count != _state.References.Count || !dependencies.Keys.All(x => _state.References.ContainsKey(_paths.Normalize(x))))
        {
            return null;
        }

        var changes = new NameChanges();
        if (dependencies.All(x => _state.References[_paths.Normalize(x.Key)].Hash == x.Value.Hash))
        {
            return changes;
        }

        List<DeclarationSet> current = [];
        foreach ((string path, ReferenceOutput output) in dependencies.DistinctBy(x => x.Value.Path))
        {
            if (PublicSurfaceStore.Load(output.Path, output.Hash) is not { } after || PublicSurfaceStore.Load(output.Path, _state.References[_paths.Normalize(path)].Hash) is not { } before)
            {
                return null;
            }

            current.Add(after);
            changes.Compare(
                new Dictionary<string, DeclarationSet> { [path] = before },
                new Dictionary<string, DeclarationSet> { [path] = after });
        }

        // 変わっていない参照先にも、変わった型を継承したり、引数や戻り値に使ったりしている宣言がある
        changes.Propagate(current);
        return changes;
    }

    private static bool IsSame(Dictionary<string, ReferenceVersion> left, Dictionary<string, ReferenceVersion> right)
        => left.Count == right.Count && left.All(x => right.TryGetValue(x.Key, out ReferenceVersion? version) && version == x.Value);

    /// <param name="source">利用者のコードと、ソースジェネレーターの出力。</param>
    /// <param name="original">ソースジェネレーターを動かす前のコンパイル。</param>
    private async Task<bool> TryBuildAssemblyAsync(
        CSharpCompilation source,
        CSharpCompilation original,
        IReadOnlyDictionary<string, ReferenceOutput> dependencies,
        Func<Task<IReadOnlyDictionary<string, string>?>> getAssembliesAsync,
        Action<CompileError> onError,
        PhaseTimer timer,
        CancellationToken cancellationToken)
    {
        // XAML を組み込む場合、C# のコンパイル結果はまだ完成品ではないので別の場所に書く
        string emitPath = _xaml is null ? AssemblyPath : Path.Combine(_outputDirectory, "xaml", "in", AssemblyFileName);
        if (_module is null || GetEmitKey() != _state.EmitKey || !File.Exists(emitPath))
        {
            (_state.EmitKey, _state.AssemblyKey) = ("", "");
            _state.Save(_stateFile);
            CSharpCompilation output = _module is null ? source : _module.Shell ?? _interpreter.CreateShell(cancellationToken);
            EmitResult result = EmitAssembly(emitPath, output, original, cancellationToken);
            while (!result.Success && _module is not null)
            {
                output = RepairShell(result.Diagnostics, cancellationToken) ?? source;
                result = EmitAssembly(emitPath, output, original, cancellationToken);
            }

            if (!Report(result.Diagnostics, onError))
            {
                return false;
            }

            EmitSatellites(output, cancellationToken);
            _state.EmitKey = GetEmitKey();
            timer.Mark("assembly");
        }

        if (_xaml is not null)
        {
            IReadOnlyDictionary<string, string>? assemblies = await getAssembliesAsync();
            timer.Mark("wait for references");
            if (assemblies is null || !TryCompileXaml(_xaml, emitPath, assemblies, onError))
            {
                return false;
            }

            timer.Mark("XAML");
        }

        // 絶対パスが含まれるかどうかは、出力してみるまで分からない。キーにも影響するので、最後に計算する
        _state.EmitKey = GetEmitKey();
        _state.AssemblyKey = GetAssemblyKey(dependencies);
        _state.FixedKey = _module is null ? "" : GetAssemblyKey(GetEmitKey(_module.FixedKey), dependencies);
        return true;
    }

    /// <summary>
    /// 殻をコンパイルできなかった。利用者のコードに誤りがないことは確認済みなので、殻を作るときの想定漏れになる。
    /// 原因になったメソッドだけをネイティブに回して作り直す。
    /// </summary>
    /// <returns>作り直した殻。原因を特定できず、プロジェクト全体を通常どおりコンパイルするしかないなら null。</returns>
    private CSharpCompilation? RepairShell(IEnumerable<Diagnostic> diagnostics, CancellationToken cancellationToken)
    {
        Diagnostic[] errors = [.. diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)];
        foreach (Diagnostic error in errors.Take(10))
        {
            Log.Write($"Could not compile the shell of {_model.AssemblyName}: {error}");
        }

        if (_interpreter.TryExclude(errors, cancellationToken))
        {
            _module = _interpreter.CreateModule(_state.ReferenceHash, cancellationToken);
            return _module.Shell ?? _interpreter.CreateShell(cancellationToken);
        }

        _interpreter.Discard();
        _module = null;
        File.Delete(IrPath);
        return null;
    }

    /// <summary>ソースファイルとプロジェクト参照を除いた、コンパイル結果に影響する入力。</summary>
    private string GetEnvironmentKey()
    {
        using var fingerprint = new Fingerprint();

        // ソースの増減は、宣言の増減として扱う。ここに含めると、すべてを変換し直すことになる
        HashSet<string> sources = [.. _arguments.SourceFiles.Select(x => x.Path)];
        foreach (string argument in _model.CommandLineArgs.Where(x => !sources.Contains(Path.GetFullPath(x.Trim('"'), _arguments.BaseDirectory!))))
        {
            fingerprint.Add(_paths.Normalize(argument));
        }

        AddExternalReferenceContents(fingerprint);
        return fingerprint.ToHexString();
    }

    /// <summary>C# のコンパイル結果の内容を表す値。殻のほかに、埋め込むリソースにも左右される。</summary>
    private string GetEmitKey() => _module is null ? "" : GetEmitKey(_module.ShellKey);

    private string GetEmitKey(string shellKey)
    {
        using var fingerprint = new Fingerprint();
        fingerprint.Add(shellKey).Add(_state.AssemblyRoot.Length > 0 ? _paths.Root : "");
        AddResourceContents(fingerprint);
        return fingerprint.ToHexString();
    }

    /// <summary>XAML の組み込みまで含めた、アセンブリの内容を表す値。</summary>
    private string GetAssemblyKey(IReadOnlyDictionary<string, ReferenceOutput> dependencies) => GetAssemblyKey(GetEmitKey(), dependencies);

    private string GetAssemblyKey(string emitKey, IReadOnlyDictionary<string, ReferenceOutput> dependencies)
    {
        if (_module is null || _xaml is null)
        {
            return emitKey;
        }

        using var fingerprint = new Fingerprint();
        fingerprint.Add(emitKey).Add(_state.XamlEpoch);
        foreach ((string path, ReferenceOutput output) in dependencies.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            fingerprint.Add(_paths.Normalize(path)).Add(output.Xaml);
        }

        return fingerprint.ToHexString();
    }

    private bool TryCompileXaml(
        AvaloniaXamlCompiler xaml, string input, IReadOnlyDictionary<string, string> assemblies, Action<CompileError> onError)
    {
        string output = Path.Combine(_outputDirectory, "xaml", "out", AssemblyFileName);
        IEnumerable<string> references = _arguments.MetadataReferences
            .Select(x => assemblies.GetValueOrDefault(x.Reference, x.Reference));
        if (!xaml.TryCompile(input, output, references, onError))
        {
            return false;
        }

        string outputSymbols = Path.ChangeExtension(output, ".pdb");
        byte[] assembly = File.ReadAllBytes(output);
        RemoveSymbolsDirectory(assembly, outputSymbols);
        if (_paths.IsLocal(assembly) || _paths.HasLocalDocuments(File.ReadAllBytes(outputSymbols)))
        {
            _state.AssemblyRoot = _paths.Root;
        }

        WriteAtomically(SymbolsPath, File.ReadAllBytes(outputSymbols));
        WriteAtomically(AssemblyPath, assembly);
        File.Delete(outputSymbols);
        File.Delete(output);
        return true;
    }

    /// <summary>
    /// タスクは、DLL のデバッグ情報に PDB の出力先を絶対パスで書く。実際には DLL の隣から読まれるので、C# のコンパイラと同じくファイル名だけにする。
    /// </summary>
    private static void RemoveSymbolsDirectory(byte[] assembly, string symbolsPath)
    {
        byte[] path = Encoding.UTF8.GetBytes(symbolsPath);
        int start = assembly.AsSpan().IndexOf(path);
        if (start >= 0)
        {
            Array.Clear(assembly, start, path.Length);
            Encoding.UTF8.GetBytes(Path.GetFileName(symbolsPath)).CopyTo(assembly, start);
        }
    }

    private AvaloniaXamlCompiler? CreateXamlCompiler(ProjectModel model)
        => model.Avalonia is null ? null : new AvaloniaXamlCompiler(model.Avalonia, _analyzerLoader, _paths);

    private ReferenceOutput CreateReference() => new(ReferencePath, _state.ReferenceHash, _xaml?.GetPublicSurface() ?? "");

    private ProjectOutput CreateOutput(bool success, bool compiled, Dictionary<string, FileStamp> stamps)
    {
        bool isInterpreted = IsInterpreted && File.Exists(IrPath);
        return new ProjectOutput(
            success,
            compiled,
            [
                new FileCopy(AssemblyPath, Path.GetFileName(AssemblyPath)),
                new FileCopy(SymbolsPath, Path.GetFileName(SymbolsPath)),
                .. isInterpreted ? [new FileCopy(IrPath, Path.GetFileName(IrPath))] : (FileCopy[])[],
                .. DocumentationPath is { } documentation ? [new FileCopy(documentation, Path.GetFileName(documentation))] : (FileCopy[])[],
                .. _model.SatelliteResources.Select(x => x.Culture).Distinct()
                    .Select(GetSatelliteFileName)
                    .Select(x => new FileCopy(Path.Combine(_outputDirectory, x), x)),
            ],
            GetOutputId(),
            [
                .. stamps.Where(x => !IsGeneratedResource(x.Key)).Select(x => (x.Key, x.Value)),
                .. (_model.Avalonia?.Resources ?? []).Select(x => (x.Path, FileStamp.Get(x.Path))),
                .. (_model.Avalonia?.AnalyzerConfigFiles ?? []).Select(x => (x, FileStamp.Get(x))),
            ])
        {
            DocumentationPath = DocumentationPath,
            IsInterpreted = isInterpreted,
            FixedKey = isInterpreted ? _state.FixedKey : "",
            LoweredMethods = compiled ? _module?.LoweredMethods.Count ?? 0 : 0,
            MethodCount = _module?.MethodCount ?? 0,
            NativeMethods = _module?.NativeMethods ?? [],
        };
    }

    private string GetOutputId()
    {
        using var fingerprint = new Fingerprint();
        fingerprint.Add(_state.ContentFingerprint).Add(_state.AssemblyRoot);
        foreach ((string path, ReferenceVersion version) in _state.References.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            fingerprint.Add(path).Add(version.Hash);
        }

        return fingerprint.ToHexString();
    }

    private string GetSatelliteFileName(string culture) => Path.Combine(culture, _model.AssemblyName + ".resources.dll");

    /// <summary>参照先のプロジェクトを除く、入力全体を表す値。中身は読まず、更新日時と大きさで表す。</summary>
    private string GetFingerprint(
        IReadOnlyDictionary<string, string> generators,
        out Dictionary<string, FileStamp> stamps)
    {
        using var fingerprint = new Fingerprint();
        stamps = new Dictionary<string, FileStamp>(StringComparer.Ordinal);

        foreach (string argument in _model.CommandLineArgs)
        {
            fingerprint.Add(argument);
        }

        foreach (string path in _arguments.SourceFiles.Select(x => x.Path)
            .Concat(_additionalFiles)
            .Concat(_arguments.AnalyzerConfigPaths)
            .Concat(GetResourcePaths())
            .Concat(_model.SatelliteResources.Select(x => x.Path)))
        {
            FileStamp stamp = FileStamp.Get(path);
            stamps[path] = stamp;
            if (!IsGeneratedResource(path))
            {
                fingerprint.AddFile(path, stamp);
            }
        }

        AddExternalReferences(fingerprint);
        foreach (string reference in _mutableReferences.Where(File.Exists))
        {
            stamps[reference] = FileStamp.Get(reference);
        }

        if (_xaml is not null)
        {
            fingerprint.Add(_xaml.GetInputsFingerprint());
        }

        foreach ((string path, string assembly) in generators.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            fingerprint.Add(path).Add(assembly);
        }

        return fingerprint.ToHexString();
    }

    /// <summary><see cref="GetFingerprint"/> と同じ入力を、中身で表す値。</summary>
    private string GetContentFingerprint(IReadOnlyDictionary<string, string> generators)
    {
        using var fingerprint = new Fingerprint();
        fingerprint.Add(GetEnvironmentKey());
        string[] files = [.. _arguments.SourceFiles.Select(x => x.Path), .. _additionalFiles, .. _arguments.AnalyzerConfigPaths];
        var hashes = new string[files.Length];
        Parallel.For(0, files.Length, i => hashes[i] = _contents.Compute(files[i]));
        for (int i = 0; i < files.Length; i++)
        {
            fingerprint.Add(_paths.Normalize(files[i])).Add(hashes[i]);
        }

        AddResourceContents(fingerprint);
        foreach ((string path, string assembly) in generators.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            fingerprint.Add(_paths.Normalize(path)).Add(_paths.Normalize(assembly));
        }

        return fingerprint.ToHexString();
    }

    private void AddResourceContents(Fingerprint fingerprint)
    {
        foreach (string path in GetResourcePaths().Concat(_model.SatelliteResources.Select(x => x.Path)).Where(x => !IsGeneratedResource(x)))
        {
            fingerprint.Add(_paths.Normalize(path)).Add(_contents.Get(path));
        }

        if (_xaml is not null)
        {
            fingerprint.Add(_xaml.GetContentFingerprint(_contents));
        }
    }

    private void AddExternalReferenceContents(Fingerprint fingerprint)
    {
        foreach (string reference in _mutableReferences)
        {
            fingerprint.Add(_paths.Normalize(reference)).Add(File.Exists(reference) ? _contents.Get(reference) : "");
        }
    }

    /// <summary>HintPath で指定された DLL。プロジェクト参照は、宣言の単位で比べるのでここには含めない。</summary>
    private void AddExternalReferences(Fingerprint fingerprint)
    {
        foreach (string reference in _mutableReferences)
        {
            fingerprint.Add(reference);
            if (File.Exists(reference))
            {
                fingerprint.AddFile(reference);
            }
        }
    }

    /// <summary>
    /// 中身が変わりうる参照 (プロジェクト参照と、HintPath で指定された DLL)。
    /// 数百個あるフレームワークやパッケージの DLL を、実行のたびに確認しないで済ませる。
    /// </summary>
    private string[] GetMutableReferences(IReadOnlyCollection<string> immutableRoots)
    {
        // プロジェクト参照のパスはキャッシュ内を指すが、そこにファイルは作られないので実在するかどうかで見分けられる
        return [.. _arguments.MetadataReferences
            .Select(x => x.Reference)
            .Where(x => !PathUtility.IsUnderAny(x, immutableRoots) || !File.Exists(x))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Avalonia のリソースの束。材料のファイルから cslive が作るものなので、これ自体の変化は入力の変化とみなさない。
    /// </summary>
    private bool IsGeneratedResource(string path)
        => _model.Avalonia is { } avalonia && Path.GetFileName(path) == Path.GetFileName(avalonia.ResourcesOutput) && Path.GetFullPath(path) == avalonia.ResourcesOutput;

    // ResourceDescription はファイルのパスを公開していないので、引数から直接取り出す
    private IEnumerable<string> GetResourcePaths()
    {
        string baseDirectory = Path.GetDirectoryName(_model.ProjectPath)!;
        foreach (string argument in _model.CommandLineArgs)
        {
            if (argument.StartsWith("/resource:", StringComparison.Ordinal))
            {
                string value = argument["/resource:".Length..];
                string path = value.StartsWith('"')
                    ? value[1..value.IndexOf('"', 1)]
                    : value.Split(',', 2)[0];
                yield return Path.GetFullPath(path, baseDirectory);
            }
        }
    }

    private CSharpCompilation UpdateCompilation(
        IReadOnlyDictionary<string, ReferenceOutput> dependencies,
        Dictionary<string, FileStamp> stamps,
        CancellationToken cancellationToken)
    {
        CommandLineSourceFile[] files = [.. _arguments.SourceFiles.DistinctBy(x => x.Path)];
        if (files.FirstOrDefault(x => !stamps[x.Path].Exists) is { Path: not null } missing)
        {
            throw new CsliveException($"Source file not found: {missing.Path}", $"ソースファイルが見つかりません: {missing.Path}");
        }

        var updated = new SourceFile[files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            string path = files[i].Path;
            updated[i] = _sources.TryGetValue(path, out SourceFile? existing) && existing.Stamp == stamps[path]
                ? existing
                : SourceFile.Load(path, stamps[path], existing, _arguments, _paths, cancellationToken);
        });

        ImmutableArray<MetadataReference> references = GetReferences(dependencies);
        if (_compilation is null)
        {
            _compilation = CSharpCompilation.Create(
                _arguments.CompilationName, updated.Select(x => x.Tree), references, CreateCompilationOptions());
        }
        else
        {
            for (int i = 0; i < files.Length; i++)
            {
                SyntaxTree previous = _sources[files[i].Path].Tree;
                if (previous != updated[i].Tree)
                {
                    _compilation = _compilation.ReplaceSyntaxTree(previous, updated[i].Tree);
                }
            }

            if (!references.SequenceEqual(_references))
            {
                _compilation = _compilation.WithReferences(references);
            }
        }

        _references = references;
        _sources.Clear();
        foreach (SourceFile source in updated)
        {
            _sources[source.Tree.FilePath] = source;
        }

        return _compilation;
    }

    private ImmutableArray<MetadataReference> GetReferences(IReadOnlyDictionary<string, ReferenceOutput> dependencies)
    {
        ImmutableArray<MetadataReference>.Builder references = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (CommandLineReference reference in _arguments.MetadataReferences)
        {
            string path = dependencies.TryGetValue(reference.Reference, out ReferenceOutput? output) ? output.Path : reference.Reference;
            references.Add(_referenceCache.Get(path, reference.Properties));
        }

        return references.ToImmutable();
    }

    private CSharpCompilationOptions CreateCompilationOptions()
    {
        CSharpCompilationOptions options = _arguments.CompilationOptions;

        // 開発中の実行を警告で止めない。抑止の指定 (NoWarn) だけは引き継ぐ
        ImmutableDictionary<string, ReportDiagnostic> suppressions = options.SpecificDiagnosticOptions
            .Where(x => x.Value == ReportDiagnostic.Suppress)
            .ToImmutableDictionary();

        return options
            .WithGeneralDiagnosticOption(ReportDiagnostic.Default)
            .WithSpecificDiagnosticOptions(suppressions)
            .WithConcurrentBuild(true)
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
            .WithXmlReferenceResolver(new XmlFileResolver(_arguments.BaseDirectory))
            .WithSourceReferenceResolver(new SourceFileResolver([], _arguments.BaseDirectory, _paths.PathMap))
            .WithStrongNameProvider(new DesktopStrongNameProvider(_arguments.KeyFileSearchPaths))
            .WithSyntaxTreeOptionsProvider(_analyzerConfig.TreeOptions);
    }

    private void UpdateAnalyzerConfig()
    {
        using var fingerprint = new Fingerprint();
        foreach (string path in _arguments.AnalyzerConfigPaths)
        {
            fingerprint.AddFile(path);
        }

        string key = fingerprint.ToHexString();
        if (key == _analyzerConfigKey)
        {
            return;
        }

        _analyzerConfig = AnalyzerConfig.Load(_arguments.AnalyzerConfigPaths);
        _analyzerConfigKey = key;
        _compilation = _compilation?.WithOptions(CreateCompilationOptions());
    }

    /// <summary>ソースジェネレーターの出力を加える。</summary>
    private GeneratorRun StartGenerators(
        CSharpCompilation compilation,
        IReadOnlyDictionary<string, string> generators,
        Dictionary<string, ReferenceVersion> references,
        Dictionary<string, FileStamp> stamps,
        CancellationToken cancellationToken)
    {
        string[] paths = GeneratorFilter.Select(
            _arguments.AnalyzerReferences.Select(x => generators.GetValueOrDefault(x.FilePath, x.FilePath)),
            compilation.SyntaxTrees,
            _additionalFiles);
        _state.UsesGenerators = paths.Length > 0;
        if (!_state.UsesGenerators)
        {
            return new GeneratorRun(compilation, [], []);
        }

        var input = new GeneratorInput(
            compilation, paths, _arguments.ParseOptions, [.. _additionalFiles.Select(x => (x, stamps[x]))], _analyzerConfig.Options, _paths);
        return _generators.Start(input, IsInterpreted ? GetGeneratorKey(paths, references) : null, cancellationToken);
    }

    /// <summary>メソッドの本体を除いた、ソースジェネレーターの入力を表す値。</summary>
    private string GetGeneratorKey(string[] generators, Dictionary<string, ReferenceVersion> references)
    {
        using var fingerprint = new Fingerprint();
        fingerprint.Add(GetEnvironmentKey()).Add(_interpreter.GetSurfaceKey(GetSourceTrees()));
        foreach (string path in generators)
        {
            fingerprint.Add(_paths.Normalize(path));
        }

        foreach (string path in _additionalFiles.Concat(_arguments.AnalyzerConfigPaths))
        {
            fingerprint.Add(_paths.Normalize(path)).Add(_contents.Compute(path));
        }

        foreach ((string path, ReferenceVersion version) in references.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            fingerprint.Add(path).Add(version.Hash);
        }

        return fingerprint.ToHexString();
    }

    private bool TryEmitReference(
        CSharpCompilation compilation, Action<CompileError> onError, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        if (!TryEmitFixedBuffers(compilation, stream, cancellationToken))
        {
            stream.SetLength(0);
            EmitResult result = compilation.Emit(
                stream,
                options: new EmitOptions(metadataOnly: true, includePrivateMembers: false, outputNameOverride: AssemblyFileName),
                cancellationToken: cancellationToken);
            if (!Report(result.Diagnostics, onError))
            {
                return false;
            }
        }

        // deterministic なので、公開 API が同じなら内容もバイト単位で一致する
        ReadOnlySpan<byte> bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes).AsSpan(0, 16));
        if (hash != _state.ReferenceHash || !File.Exists(ReferencePath))
        {
            _state.ReferenceHash = "";
            _state.Save(_stateFile);
            WriteAtomically(ReferencePath, bytes);
            PublicSurfaceStore.Add(ReferencePath, hash, bytes.ToArray());
            _state.ReferenceHash = hash;
            _state.Save(_stateFile);
        }

        return true;
    }

    /// <summary>
    /// 固定サイズバッファー (`fixed int x[4]`) を公開しているプロジェクトの参照アセンブリ。
    /// 宣言だけを出力すると、Roslyn はバッファーの型の中身を省いてしまい、参照元でエラーになる。本体を空にして、最後までコンパイルする。
    /// </summary>
    /// <returns>バッファーがないか、この方法ではコンパイルできなければ false。</returns>
    private static bool TryEmitFixedBuffers(CSharpCompilation compilation, MemoryStream stream, CancellationToken cancellationToken)
    {
        if (!compilation.Options.AllowUnsafe || !compilation.SyntaxTrees.AsParallel().Any(HasFixedBuffer))
        {
            return false;
        }

        ImmutableArray<SyntaxTree> trees = compilation.SyntaxTrees;
        var stubs = new SyntaxTree[trees.Length];
        Parallel.For(0, stubs.Length, i => stubs[i] = MethodBody.StubBodies(trees[i], cancellationToken));
        EmitResult result = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(stubs).Emit(
            new MemoryStream(),
            options: new EmitOptions(includePrivateMembers: false),
            metadataPEStream: stream,
            cancellationToken: cancellationToken);
        foreach (Diagnostic error in result.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Take(10))
        {
            Log.Write($"Could not compile the declarations of {compilation.AssemblyName} with fixed-size buffers: {error}");
        }

        return result.Success;

        static bool HasFixedBuffer(SyntaxTree tree)
            => tree.GetRoot().DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
                .Any(x => x is FieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.FixedKeyword)
                    && field.Modifiers.Any(y => y.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword));
    }

    private EmitResult EmitAssembly(
        string path, CSharpCompilation compilation, CSharpCompilation original, CancellationToken cancellationToken)
    {
        string symbolsPath = Path.ChangeExtension(path, ".pdb");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var assembly = new MemoryStream();
        using var symbols = new MemoryStream();

        // 生成されたコードはディスク上に存在しないので、デバッガーで開けるように PDB へ埋め込む
        IEnumerable<EmbeddedText> generatedSources = compilation.SyntaxTrees
            .Except(original.SyntaxTrees)
            .Where(x => x.GetText(cancellationToken).CanBeEmbedded)
            .Select(x => _embeddedTexts.GetValue(x, static tree => EmbeddedText.FromSource(tree.FilePath, tree.GetText())));

        EmitResult result = compilation.Emit(
            assembly,
            symbols,
            manifestResources: _arguments.ManifestResources,
            options: _arguments.EmitOptions
                .WithDebugInformationFormat(DebugInformationFormat.PortablePdb)
                .WithPdbFilePath(Path.GetFileName(SymbolsPath))
                .WithOutputNameOverride(AssemblyFileName),
            embeddedTexts: generatedSources,
            cancellationToken: cancellationToken);
        if (!result.Success)
        {
            return result;
        }

        (byte[] assemblyBytes, byte[] symbolsBytes) = (assembly.ToArray(), symbols.ToArray());
        _state.AssemblyRoot = _paths.IsLocal(assemblyBytes) || _paths.HasLocalDocuments(symbolsBytes) ? _paths.Root : "";
        WriteAtomically(symbolsPath, symbolsBytes);
        WriteAtomically(path, assemblyBytes);
        return result;
    }

    /// <summary>XML ドキュメントを作り直す必要があれば、アセンブリの出力と並行して進める。</summary>
    /// <param name="compilation">利用者のコードと、ソースジェネレーターの出力。</param>
    /// <param name="key">XML ドキュメントの内容を表す値。</param>
    private Task UpdateDocumentationAsync(CSharpCompilation compilation, string key, CancellationToken cancellationToken)
    {
        if (DocumentationPath is not { } path || (key == _state.DocumentationKey && File.Exists(path)))
        {
            return Task.CompletedTask;
        }

        return Task.Run(
            () =>
            {
                WriteAtomically(path, DocumentationFile.Create(compilation, Path.GetFileNameWithoutExtension(AssemblyFileName), cancellationToken));
                _state.DocumentationKey = key;
            },
            cancellationToken);
    }

    /// <summary>XML ドキュメントの内容を表す値。メソッドの本体だけを編集したときは変わらない。</summary>
    /// <param name="compilation">利用者のコードと、ソースジェネレーターの出力。</param>
    private string GetDocumentationKey(CSharpCompilation compilation, Dictionary<string, ReferenceVersion> references, CancellationToken cancellationToken)
    {
        if (DocumentationPath is null)
        {
            return "";
        }

        // cref の書き方は、参照先の型にも左右される
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SyntaxTree[] sources = GetSourceTrees();
        MethodBody.AddText(hash, $"{GetEnvironmentKey()} {_interpreter.GetSurfaceKey(sources)}");
        foreach ((string reference, ReferenceVersion version) in references.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            MethodBody.AddText(hash, $"{reference} {version.Hash}");
        }

        foreach (byte[] comments in sources.AsParallel().AsOrdered().WithCancellation(cancellationToken).Select(x => DocumentationFile.HashComments(x.GetText(cancellationToken))))
        {
            hash.AppendData(comments);
        }

        foreach (SyntaxTree tree in compilation.SyntaxTrees.Except(sources))
        {
            hash.AppendData(tree.GetText(cancellationToken).GetContentHash().AsSpan());
        }

        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }

    /// <summary>言語別のリソースだけを含むアセンブリ (ja/App.resources.dll など) を作る。</summary>
    private void EmitSatellites(Microsoft.CodeAnalysis.Compilation main, CancellationToken cancellationToken)
    {
        // バージョンと署名が本体と一致しないと、ResourceManager に読み込まれない
        CSharpCompilationOptions options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true)
            .WithCryptoKeyFile(main.Options.CryptoKeyFile)
            .WithCryptoPublicKey(main.Options.CryptoPublicKey)
            .WithDelaySign(main.Options.DelaySign)
            .WithPublicSign(main.Options.PublicSign)
            .WithStrongNameProvider(main.Options.StrongNameProvider);

        foreach (IGrouping<string, SatelliteResource> resources in _model.SatelliteResources.GroupBy(x => x.Culture))
        {
            string path = Path.Combine(_outputDirectory, GetSatelliteFileName(resources.Key));
            CSharpCompilation compilation = CSharpCompilation.Create(
                Path.GetFileNameWithoutExtension(path),
                [CSharpSyntaxTree.ParseText($"""
                    [assembly: System.Reflection.AssemblyCulture("{resources.Key}")]
                    [assembly: System.Reflection.AssemblyVersion("{main.Assembly.Identity.Version}")]
                    """, cancellationToken: cancellationToken)],
                _references,
                options);

            using var stream = new MemoryStream();
            EmitResult result = compilation.Emit(
                stream,
                manifestResources: resources.Select(x => new ResourceDescription(x.Name, () => File.OpenRead(x.Path), isPublic: true)),
                cancellationToken: cancellationToken);
            if (!result.Success)
            {
                string errors = string.Join(" / ", result.Diagnostics
                    .Where(x => x.Severity == DiagnosticSeverity.Error)
                    .Select(x => $"{x.Id}: {x.GetMessage(UserLanguage.Culture)}"));
                throw new CsliveException(
                    $"Could not create the satellite resources ({resources.Key}) of {_model.AssemblyName}: {errors}",
                    $"{_model.AssemblyName} の言語別リソース ({resources.Key}) を作成できませんでした: {errors}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteAtomically(path, stream.GetBuffer().AsSpan(0, (int)stream.Length));
        }
    }

    /// <returns>エラーがなければ true。</returns>
    private static bool Report(IEnumerable<Diagnostic> diagnostics, Action<CompileError> onError)
    {
        bool succeeded = true;
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error && !diagnostic.IsSuppressed)
            {
                succeeded = false;
                onError(CompileError.FromDiagnostic(diagnostic));
            }
        }

        return succeeded;
    }

    /// <summary>
    /// 実行中のアプリが使っているファイルを壊さないよう、別名で書いてから置き換える。
    /// 内容が同じなら触らない。保存し直しただけで watch が再起動するのを防げる。
    /// </summary>
    private static void WriteAtomically(string path, ReadOnlySpan<byte> content)
    {
        if (File.Exists(path) && new FileInfo(path).Length == content.Length && content.SequenceEqual(File.ReadAllBytes(path)))
        {
            return;
        }

        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    private static CSharpCommandLineArguments ParseArguments(ProjectModel model)
    {
        string directory = Path.GetDirectoryName(model.ProjectPath)!;

        // null 許容の解析は警告を出すためだけのもので、生成される IL には影響しない。
        // 警告はエディターに任せているので省く (コンパイルの CPU 時間が 2 割以上減る)
        CSharpCommandLineArguments arguments = CSharpCommandLineParser.Default.Parse(
            [.. model.CommandLineArgs, "/features:run-nullable-analysis=never"], directory, sdkDirectory: null);
        Diagnostic? error = arguments.Errors.FirstOrDefault(x => x.Severity == DiagnosticSeverity.Error);
        if (error is not null)
        {
            string message = error.GetMessage(UserLanguage.Culture);
            throw new CsliveException(
                $"Could not parse the compiler arguments of {model.ProjectPath}: {message}",
                $"{model.ProjectPath} のコンパイラ引数を解釈できませんでした: {message}");
        }

        return arguments;
    }

    private sealed record SourceFile(FileStamp Stamp, SyntaxTree Tree)
    {
        public static SourceFile Load(
            string path, FileStamp stamp, SourceFile? previous, CSharpCommandLineArguments arguments, LocalPaths paths, CancellationToken cancellationToken)
        {
            SourceText text;
            using (FileStream stream = File.OpenRead(path))
            {
                text = SourceText.From(stream, arguments.Encoding, arguments.ChecksumAlgorithm);
            }

            if (paths.IsGenerated(path) && text.ToString() is var original && paths.HideRevision(original) is var hidden && hidden != original)
            {
                text = SourceText.From(hidden, text.Encoding, arguments.ChecksumAlgorithm);
            }

            // 保存し直しただけで中身が同じなら、構文木を差し替えずに済ませる
            return previous is not null && previous.Tree.GetText(cancellationToken).ContentEquals(text)
                ? previous with { Stamp = stamp }
                : new SourceFile(stamp, CSharpSyntaxTree.ParseText(text, arguments.ParseOptions, path, cancellationToken));
        }
    }
}
