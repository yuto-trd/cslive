using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Cslive.Interpretation.Incremental;
using Cslive.Compilation;
using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Interpretation;

/// <summary>ネイティブコードのまま実行するメソッドと、その理由。</summary>
internal sealed record NativeMethod(string Location, LocalizedText Reason);

/// <summary>1 つのモジュールを解釈実行用に変換した結果。</summary>
/// <param name="Shell">殻のコンパイル。前回のものをそのまま使えるなら null。</param>
/// <param name="ShellKey">殻の内容を表す値。</param>
/// <param name="FixedKey">殻の内容のうち、アプリの実行中には差し替えられないものを表す値。</param>
/// <param name="Ir">IR のファイルの中身。</param>
/// <param name="LoweredMethods">今回変換し直したメソッドの場所。</param>
internal sealed record InterpretedModule(
    CSharpCompilation? Shell, string ShellKey, string FixedKey, byte[] Ir, int MethodCount, IReadOnlyList<NativeMethod> NativeMethods, IReadOnlyList<string> LoweredMethods);

/// <summary>
/// モジュールを殻と IR に変換する。結果をメソッドごとに保存しておき、編集の影響を受けるものだけを変換し直す。
/// </summary>
/// <param name="irFile">IR のファイル。<see cref="Save"/> の前に、呼び出し元が書いておく。</param>
/// <param name="paths">保存する内容では、ファイルのパスを worktree によらない形にする。</param>
internal sealed class ModuleInterpreter(string cacheFile, string irFile, LocalPaths paths)
{
    // cslive 自体の開発用。変換した結果を標準エラーに出す
    private static readonly bool s_dumps = Environment.GetEnvironmentVariable("CSLIVE_DUMP") == "1";

    private ModuleCache? _cache;
    private Analysis? _analysis;
    private (ModuleCache Cache, byte[] Ir)? _next;

    /// <summary>
    /// 宣言の部分は前回と同じ意味のままで、参照アセンブリを作り直しても内容は変わらない。
    /// </summary>
    /// <param name="referenceHash">今ある参照アセンブリの内容を表す値。</param>
    public bool KeepsReference(string referenceHash) => _analysis!.KeepsDeclarations && _cache!.ReferenceHash == referenceHash;

    /// <summary>ソースの、メソッドの本体を除いた内容を表す値。</summary>
    public string GetSurfaceKey(SyntaxTree[] sources)
    {
        _cache ??= ModuleCache.Load(cacheFile, irFile);
        SourceFile[] files = [.. sources.Select(x => new SourceFile(x, paths.Normalize(x.FilePath), IsGenerated: false))];
        Parallel.ForEach(files, x => x.Load(_cache?.Files.GetValueOrDefault(x.Path)));
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (SourceFile file in files)
        {
            MethodBody.AddText(hash, $"{file.Path} {file.Cache.Surface}");
        }

        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }

    /// <summary>参照先の変更が、このモジュールに関係するか。ソースが変わっていないときに、読み込まずに調べる。</summary>
    public bool IsAffected(NameChanges changes)
        => (_cache ??= ModuleCache.Load(cacheFile, irFile)) is not { } cache || changes.IsUnbounded
            || cache.Files.Values.Any(x => changes.Affects(x.Names) || x.Methods.Any(y => changes.Affects(y.Names)));

    /// <summary>前回の結果と見比べて、変換し直す必要のあるメソッドを決める。</summary>
    /// <param name="compilation">ソースジェネレーターの出力も含むコンパイル。</param>
    /// <param name="sources">利用者のソースファイル。生成されたコードは含まない。</param>
    /// <param name="environment">コンパイラ引数など、ソース以外の入力を表す値。</param>
    /// <param name="references">参照先の変更。前回と比べられなければ null。</param>
    public void Analyze(CSharpCompilation compilation, SyntaxTree[] sources, string environment, NameChanges? references, MetadataReference engine)
    {
        _cache ??= ModuleCache.Load(cacheFile, irFile);
        environment = $"{typeof(ModuleInterpreter).Module.ModuleVersionId} {environment}";
        IReadOnlyDictionary<string, FileCache> previous = _cache?.Files ?? [];
        SourceFile[] files = [.. sources.Select(x => new SourceFile(x, paths.Normalize(x.FilePath), IsGenerated: false)),
            .. compilation.SyntaxTrees.Except(sources).Select(x => new SourceFile(x, paths.Normalize(x.FilePath), IsGenerated: true))];
        Parallel.ForEach(files, x => x.Load(previous.GetValueOrDefault(x.Path)));

        // 参照先の変更が宣言や、殻に残るコードに関係するなら、殻も作り直す
        bool isFull = _cache is null || _cache.Environment != environment || references is null;
        bool affectsShell = isFull || references!.IsUnbounded || files.Any(x => references.Affects(x.Cache.Names) || x.Methods.Any(y => y.Ir is null && references.Affects(y.Names)));
        bool keepsDeclarations = !isFull && !affectsShell && files.Length == previous.Count
            && files.All(x => previous.TryGetValue(x.Path, out FileCache? y) && x.Cache.Surface == y.Surface);
        NameChanges changes = references ?? new NameChanges();
        if (!isFull)
        {
            Dictionary<string, DeclarationSet> current = files.ToDictionary(x => x.Path, x => x.Cache.Declarations, StringComparer.Ordinal);
            changes.Compare(previous.ToDictionary(x => x.Key, x => x.Value.Declarations, StringComparer.Ordinal), current);
            changes.Propagate(current.Values);
            isFull = changes.IsUnbounded;
        }

        int nextId = isFull ? 0 : _cache!.NextId;
        List<(SourceFile File, int Index)> targets = [];
        foreach (SourceFile file in files.Where(x => !x.IsGenerated))
        {
            if (isFull || file.IsChanged)
            {
                file.AssignIds(isFull ? null : previous.GetValueOrDefault(file.Path), ref nextId);
            }

            for (int i = 0; i < file.Methods.Length; i++)
            {
                if (isFull || file.IsChanged || changes.Affects(file.Methods[i].Names))
                {
                    targets.Add((file, i));
                }
            }
        }

        _analysis = new Analysis(compilation, files, targets, environment, isFull, keepsDeclarations, (_cache?.Epoch ?? 0) + (affectsShell ? 1 : 0), nextId,
            isFull ? new Lazy<IrStrings>(() => new IrStrings()) : _cache!.Strings, engine);
    }

    /// <summary>エラーを探す。宣言の変更で起きるエラーは、殻をコンパイルするときにも見つかるので、変換し直すメソッドのあるファイルだけを調べれば足りる。</summary>
    public IEnumerable<Diagnostic> GetDiagnostics(CancellationToken cancellationToken)
    {
        Analysis analysis = _analysis!;
        return analysis.IsFull
            ? analysis.Compilation.GetDiagnostics(cancellationToken)
            : analysis.Files.Where(x => !x.IsGenerated && x.IsChanged).Concat(analysis.Targets.Select(x => x.File)).Distinct()
                .SelectMany(x => analysis.Compilation.GetSemanticModel(x.Tree).GetDiagnostics(cancellationToken: cancellationToken));
    }

    /// <summary>影響のあるメソッドを IR に変換する。エラーがないことを確認した後に呼ぶ。</summary>
    public void Lower(CancellationToken cancellationToken)
    {
        Analysis analysis = _analysis!;
        var context = new LoweringContext(analysis.Compilation, new SymbolNames(analysis.Compilation.Assembly, analysis.CreateIdResolver()), analysis.Strings, paths);
        Dictionary<SourceFile, SemanticModel> models = analysis.Targets.Select(x => x.File).Distinct().ToDictionary(x => x, x => analysis.Compilation.GetSemanticModel(x.Tree));
        Parallel.ForEach(
            Partitioner.Create(analysis.Targets, EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { CancellationToken = cancellationToken },
            target => target.File.Methods[target.Index] = Lower(
                context, models[target.File], target.File.Bodies[target.Index], target.File.Methods[target.Index], cancellationToken));
    }

    /// <summary>変換した結果を、出力する形にまとめる。</summary>
    /// <param name="referenceHash">参照アセンブリの内容を表す値。参照されないプロジェクトでは空。</param>
    public InterpretedModule CreateModule(string referenceHash, CancellationToken cancellationToken)
    {
        Analysis analysis = _analysis!;
        string shellKey = analysis.GetShellKey(includesLocations: true);
        CSharpCompilation? shell = shellKey == _cache?.ShellKey ? null : CreateShell(cancellationToken);
        var next = new ModuleCache(
            analysis.Environment, referenceHash, shellKey, analysis.Epoch, analysis.NextId, analysis.Strings,
            analysis.Files.ToDictionary(x => x.Path, x => x.Cache with { Methods = x.Methods }, StringComparer.Ordinal));

        MethodCache[] methods = [.. analysis.Files.SelectMany(x => x.Methods)];
        var functions = new ReadOnlyMemory<byte>[analysis.NextId];
        foreach (MethodCache method in methods)
        {
            functions[method.Id] = method.Ir ?? default;
        }

        byte[] ir = IrFile.Write(functions, analysis.Strings.Value);
        _next = (next, ir);
        return new InterpretedModule(
            shell,
            shellKey,
            analysis.GetShellKey(includesLocations: false),
            ir,
            methods.Length,
            [.. methods.Where(x => x.Ir is null).Select(x => new NativeMethod(x.Location, x.Reason))],
            [.. analysis.Targets.Select(x => x.File.Methods[x.Index].Location)]);
    }

    /// <summary>殻のコンパイルエラーの原因になったメソッドを、解釈実行の対象から外す。</summary>
    /// <returns>1 つでも特定できたら true。</returns>
    public bool TryExclude(IEnumerable<Diagnostic> errors, CancellationToken cancellationToken)
    {
        bool found = false;
        foreach (Diagnostic error in errors)
        {
            if (ShellBuilder.FindMethodId(error.Location, cancellationToken) is not { } id)
            {
                continue;
            }

            SourceFile file = _analysis!.Files.First(x => Array.Exists(x.Methods, y => y.Id == id));
            int index = Array.FindIndex(file.Methods, x => x.Id == id);
            if (file.Methods[index].Ir is not null)
            {
                file.Methods[index] = CreateNative(file.Methods[index], file.Tree, file.Bodies[index],
                    new($"declaration that the shell cannot contain ({error.Id})", $"殻に変換できない宣言 ({error.Id})"));
                found = true;
            }
        }

        return found;
    }

    /// <summary>成果物をすべて書き終えた後に呼ぶ。途中で失敗したときに、書かれていない殻を最新とみなさないようにする。</summary>
    public void Save()
    {
        (_cache, byte[] ir) = _next!.Value;
        _cache.Save(cacheFile, ir);
    }

    public void Discard()
    {
        _cache = null;
        File.Delete(cacheFile);
    }

    public CSharpCompilation CreateShell(CancellationToken cancellationToken)
    {
        Analysis analysis = _analysis!;
        SourceFile[] files = [.. analysis.Files.Where(x => !x.IsGenerated)];
        var trees = new SyntaxTree[files.Length];
        Parallel.For(0, trees.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            SourceFile file = files[i];
            SemanticModel model = analysis.Compilation.GetSemanticModel(file.Tree);
            IEnumerable<InterpretedBody> interpreted = file.Methods
                .Select((x, j) => (Method: x, Body: file.Bodies[j]))
                .Where(x => x.Method.Ir is not null)
                .Select(x => new InterpretedBody(x.Method.Id, GetSymbol(model, x.Body, cancellationToken)!, x.Body, x.Method.Facades));
            SourceText text = ShellBuilder.Build(file.Tree, interpreted, cancellationToken);
            trees[i] = CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)file.Tree.Options, file.Tree.FilePath, cancellationToken);
        });

        SyntaxTree table = CSharpSyntaxTree.ParseText(
            ShellBuilder.BuildTable(analysis.NextId), (CSharpParseOptions)files[0].Tree.Options, "__cslive.cs", Encoding.UTF8, cancellationToken);

        // partial クラスの静的フィールドは、ファイルの順に初期化される。順番が変わると、まだ初期化していないフィールドを使ってしまう
        Dictionary<SyntaxTree, SyntaxTree> replacements = files.Select((x, i) => (x.Tree, Shell: trees[i])).ToDictionary(x => x.Tree, x => x.Shell);
        return analysis.Compilation
            .RemoveAllSyntaxTrees()
            .AddSyntaxTrees(analysis.Compilation.SyntaxTrees.Select(x => replacements.GetValueOrDefault(x, x)))
            .AddSyntaxTrees(table)
            .AddReferences(analysis.Engine)
            .WithOptions(analysis.Compilation.Options.WithSyntaxTreeOptionsProvider(new ShellDiagnosticOptions()));
    }

    private static MethodCache Lower(LoweringContext context, SemanticModel model, MethodBody body, MethodCache method, CancellationToken cancellationToken)
    {
        SyntaxTree tree = body.Declaration.SyntaxTree;
        try
        {
            IMethodSymbol symbol = GetSymbol(model, body, cancellationToken) ?? throw new UnsupportedException("declaration not found", "宣言が見つかりません");
            if (!ShellBuilder.IsSupported(symbol))
            {
                return CreateNative(method, tree, body, new("declaration with ref, Span or similar", "宣言に ref や Span などを含む"));
            }

            (IrNode node, string facades) = FunctionLowerer.LowerMethod(context, model, symbol, method.Id, body.Body, cancellationToken);
            if (s_dumps)
            {
                Console.Error.WriteLine(node);
            }

            return method with
            {
                Ir = IrSerializer.Write(node, context.Strings.Value),
                Shell = $"{body.IsIterator} {string.Join(' ', body.GetPrimaryConstructorNames())}",
                Location = GetLocation(tree, body),
                Reason = default,
                Facades = facades,
            };
        }
        catch (UnsupportedException e)
        {
            return CreateNative(method, tree, body, e.Reason);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 変換側の想定漏れがあっても、通常どおりコンパイルすれば正しく動く
            Log.Write($"Could not convert {GetLocation(tree, body)}: {e}");
            return CreateNative(method, tree, body,
                new($"conversion failed: {e.GetType().Name}: {e.Message}", $"変換できませんでした: {e.GetType().Name}: {e.Message}"));
        }
    }

    /// <summary>ネイティブのまま残すメソッド。本体も殻の一部になる。デバッグ情報の行番号も変わるので、位置も含めて比べる。</summary>
    private static MethodCache CreateNative(MethodCache method, SyntaxTree tree, MethodBody body, LocalizedText reason)
    {
        string location = GetLocation(tree, body);
        string content = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tree.GetText().ToString(body.Span))).AsSpan(0, 16));
        return method with { Ir = null, Shell = $"{location} {content}", Location = location, Reason = reason, Facades = "" };
    }

    private static string GetLocation(SyntaxTree tree, MethodBody body)
        => $"{Path.GetFileName(tree.FilePath)}:{tree.GetLineSpan(body.Span).StartLinePosition.Line + 1}";

    private static IMethodSymbol? GetSymbol(SemanticModel model, MethodBody body, CancellationToken cancellationToken) => body.Declaration switch
    {
        CompilationUnitSyntax x => model.GetDeclaredSymbol(x, cancellationToken),
        BaseMethodDeclarationSyntax x => model.GetDeclaredSymbol(x, cancellationToken),
        AccessorDeclarationSyntax x => model.GetDeclaredSymbol(x, cancellationToken),
        PropertyDeclarationSyntax x => model.GetDeclaredSymbol(x, cancellationToken)?.GetMethod,
        IndexerDeclarationSyntax x => model.GetDeclaredSymbol(x, cancellationToken)?.GetMethod,
        _ => null,
    };

    /// <summary>今回の変換で扱うファイル。</summary>
    /// <param name="Path">worktree によらない形のパス。</param>
    private sealed record SourceFile(SyntaxTree Tree, string Path, bool IsGenerated)
    {
        private readonly Lazy<List<MethodBody>> _bodies = new(() => MethodBody.Find(Tree));

        public FileCache Cache { get; private set; } = null!;

        /// <summary>変換結果。前回の結果を書き換えないように、写しに対して変更する。</summary>
        public MethodCache[] Methods { get; private set; } = [];

        /// <summary>前回から内容が変わった。</summary>
        public bool IsChanged { get; private set; }

        /// <summary>メソッドの本体。Methods と同じ順に並ぶ。</summary>
        public List<MethodBody> Bodies => _bodies.Value;

        public void Load(FileCache? previous)
        {
            string content = Convert.ToHexString(Tree.GetText().GetContentHash().AsSpan());
            if (previous?.Content == content)
            {
                Cache = previous;
                Methods = [.. previous.Methods];
                return;
            }

            IsChanged = true;
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            uint[] names = MethodBody.ReadSurface(hash, Tree, IsGenerated ? [] : Bodies);
            if (IsGenerated)
            {
                // 生成されたコードは本体も含めて殻に残る
                MethodBody.AddText(hash, content);
            }

            Cache = new FileCache(content, Convert.ToHexString(hash.GetHashAndReset()), DeclarationReader.Read(Tree, Bodies), names, []);
            Methods = IsGenerated ? [] : [.. Bodies.Select(x => new MethodCache(-1, x.GetKey(), x.GetUsedNames(), null, "", "", default, ""))];
        }

        /// <summary>前回と同じメソッドには同じ番号を付ける。ほかのファイルの IR が、番号でメソッドを指していることがある。</summary>
        public void AssignIds(FileCache? previous, ref int nextId)
        {
            Dictionary<string, Queue<int>> known = (previous?.Methods ?? []).GroupBy(x => x.Key).ToDictionary(x => x.Key, x => new Queue<int>(x.Select(y => y.Id)));
            for (int i = 0; i < Methods.Length; i++)
            {
                int id = known.TryGetValue(Methods[i].Key, out Queue<int>? ids) && ids.TryDequeue(out int found) ? found : nextId++;
                Methods[i] = Methods[i] with { Id = id };
            }
        }
    }

    /// <param name="Targets">変換し直すメソッド。</param>
    /// <param name="IsFull">すべてを変換し直す。</param>
    /// <param name="KeepsDeclarations">宣言の内容も、そこで使っている参照先の API も変わっていない。</param>
    private sealed record Analysis(
        CSharpCompilation Compilation,
        SourceFile[] Files,
        List<(SourceFile File, int Index)> Targets,
        string Environment,
        bool IsFull,
        bool KeepsDeclarations,
        int Epoch,
        int NextId,
        Lazy<IrStrings> Strings,
        MetadataReference Engine)
    {
        /// <summary>メソッドのシンボルから番号を求める。宣言の位置が、列挙した本体のどれに当たるかで決まる。</summary>
        public Func<IMethodSymbol, int> CreateIdResolver()
        {
            Dictionary<SyntaxTree, SourceFile> files = Files.Where(x => !x.IsGenerated).ToDictionary(x => x.Tree);
            var positions = new ConcurrentDictionary<SyntaxTree, Dictionary<int, int>>();
            return method =>
            {
                IMethodSymbol target = method.PartialImplementationPart ?? method;
                if (target.DeclaringSyntaxReferences is not [var reference, ..] || !files.TryGetValue(reference.SyntaxTree, out SourceFile? file))
                {
                    return -1;
                }

                Dictionary<int, int> map = positions.GetOrAdd(
                    reference.SyntaxTree,
                    _ => file.Bodies.Select((x, i) => (x.Body.SpanStart, file.Methods[i].Id)).DistinctBy(x => x.SpanStart).ToDictionary(x => x.SpanStart, x => x.Id));
                return map.GetValueOrDefault(reference.Span.Start, -1);
            };
        }

        /// <summary>殻の内容を表す値。解釈実行する本体は殻に含まれないので、そこだけを編集した場合は変わらない。</summary>
        /// <param name="includesLocations">ネイティブのまま残すメソッドの、行番号の違いも区別する。</param>
        public string GetShellKey(bool includesLocations)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            MethodBody.AddText(hash, $"{Environment} {Epoch} {NextId}");
            foreach (SourceFile file in Files)
            {
                MethodBody.AddText(hash, $"{file.Path} {file.Cache.Surface}");
                foreach (MethodCache method in file.Methods)
                {
                    string shell = method.Ir is null && !includesLocations ? method.Shell[method.Location.Length..] : method.Shell;
                    MethodBody.AddText(hash, $"{method.Id} {method.Ir is null} {shell} {method.Facades}");
                }
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    /// <summary>
    /// 殻では、警告のほか、`#pragma` で抑止できるエラー (`[Experimental]` の付いた API の使用など) も無視する。
    /// 元のコードで確認済みのうえ、エンジンのために書き足した宣言は `#pragma` の範囲の外にある。
    /// </summary>
    private sealed class ShellDiagnosticOptions : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) => GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
            => TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            severity = ReportDiagnostic.Suppress;
            return true;
        }
    }
}
