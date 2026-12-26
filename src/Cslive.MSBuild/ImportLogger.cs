using Microsoft.Build.Framework;

namespace Cslive.MSBuild;

/// <summary>
/// 評価中に読み込まれた .props / .targets を記録するロガー。
/// どのファイルが変わったら再評価が必要かを、推測ではなく実際の読み込み履歴から決めるために使う。
/// 環境変数 MSBUILDLOGIMPORTS=1 が必要。
/// </summary>
public sealed class ImportLogger : ILogger
{
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);

    public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Diagnostic;

    /// <summary>出力先のファイルパス。</summary>
    public string? Parameters { get; set; }

    public void Initialize(IEventSource eventSource) => eventSource.AnyEventRaised += (_, e) =>
    {
        switch (e)
        {
            case ProjectImportedEventArgs { ImportedProjectFile: { Length: > 0 } imported }:
                Add(imported);
                break;
            case ProjectEvaluationStartedEventArgs { ProjectFile: { Length: > 0 } project }:
                Add(project);
                break;
        }
    };

    public void Shutdown()
    {
        if (Parameters is { Length: > 0 } path)
        {
            lock (_files)
            {
                File.WriteAllLines(path, _files.Order(StringComparer.Ordinal));
            }
        }
    }

    private void Add(string file)
    {
        lock (_files)
        {
            _files.Add(file);
        }
    }
}
