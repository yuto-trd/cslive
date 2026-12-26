using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Compilation;

/// <summary>
/// .editorconfig と、MSBuild のプロパティを受け渡すための自動生成の設定ファイルをコンパイラに見せる。
/// ソースジェネレーターは build_property.* をここから読む。
/// </summary>
internal sealed class AnalyzerConfig
{
    private readonly AnalyzerConfigSet _set;
    private readonly ConcurrentDictionary<string, AnalyzerConfigOptionsResult> _results = new(StringComparer.Ordinal);

    private AnalyzerConfig(AnalyzerConfigSet set)
    {
        _set = set;
        Options = new OptionsProvider(this);
        TreeOptions = new SeverityProvider(this);
    }

    public static AnalyzerConfig Empty { get; } = Load([]);

    public AnalyzerConfigOptionsProvider Options { get; }

    public SyntaxTreeOptionsProvider TreeOptions { get; }

    public static AnalyzerConfig Load(IEnumerable<string> paths)
        => new(AnalyzerConfigSet.Create(paths
            .Where(File.Exists)
            .Select(x => Microsoft.CodeAnalysis.AnalyzerConfig.Parse(File.ReadAllText(x), x))
            .ToImmutableArray()));

    private AnalyzerConfigOptionsResult GetResult(string path)
        => _results.GetOrAdd(path, static (path, set) => set.GetOptionsForSourcePath(path), _set);

    private sealed class DictionaryOptions(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public static readonly DictionaryOptions Empty = new(ImmutableDictionary<string, string>.Empty);

        public override IEnumerable<string> Keys => values.Keys;

        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }

    private sealed class OptionsProvider : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfig _owner;
        private readonly ConcurrentDictionary<string, AnalyzerConfigOptions> _cache = new(StringComparer.Ordinal);

        public OptionsProvider(AnalyzerConfig owner)
        {
            _owner = owner;
            GlobalOptions = Create(owner._set.GlobalConfigOptions.AnalyzerOptions);
        }

        public override AnalyzerConfigOptions GlobalOptions { get; }

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Get(tree.FilePath);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Get(textFile.Path);

        private AnalyzerConfigOptions Get(string path)
            => path.Length == 0 ? DictionaryOptions.Empty : _cache.GetOrAdd(path, x => Create(_owner.GetResult(x).AnalyzerOptions));

        // 比較関数 (大文字小文字を区別しない) を含めて Roslyn が作った辞書をそのまま使う
        private static DictionaryOptions Create(ImmutableDictionary<string, string> values)
            => values.IsEmpty ? DictionaryOptions.Empty : new DictionaryOptions(values);
    }

    /// <summary>
    /// 開発中の実行を警告で止めないため、重大度の引き上げ (warning を error にする設定) は無視する。
    /// 抑止だけは、[Experimental] のような既定でエラーになる診断を消すために必要なので反映する。
    /// </summary>
    private sealed class SeverityProvider(AnalyzerConfig owner) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) => GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(
            SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            severity = ReportDiagnostic.Default;
            return tree.FilePath.Length > 0
                && owner.GetResult(tree.FilePath).TreeOptions.TryGetValue(diagnosticId, out severity)
                && severity == ReportDiagnostic.Suppress;
        }

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
            => owner._set.GlobalConfigOptions.TreeOptions.TryGetValue(diagnosticId, out severity) && severity == ReportDiagnostic.Suppress;
    }
}

/// <summary>ジェネレーターに渡す、ソースコード以外の入力ファイル (.razor や .axaml など)。</summary>
internal sealed class AdditionalFile(string path) : AdditionalText
{
    private SourceText? _text;

    public override string Path => path;

    public override SourceText? GetText(CancellationToken cancellationToken = default)
    {
        if (_text is null && File.Exists(path))
        {
            using FileStream stream = File.OpenRead(path);
            _text = SourceText.From(stream);
        }

        return _text;
    }
}
