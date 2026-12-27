using System.Text.Json.Serialization;
using Cslive.Model;

namespace Cslive.Evaluation;

/// <summary>起動対象と、そこから参照されるすべてのプロジェクトの評価結果。</summary>
internal sealed record SolutionModel
{
    public required AppModel App { get; init; }

    public required ProjectModel[] Projects { get; init; }

    /// <summary>評価中に読み込まれた .csproj / .props / .targets (SDK やパッケージに含まれるものは除く)。</summary>
    public required string[] ProjectFiles { get; init; }

    /// <summary>プロジェクトのフォルダー外にあるソースの置き場所 (リンクされたファイルなど)。</summary>
    public required string[] ExternalSourceDirectories { get; init; }

    /// <summary>SDK やパッケージのように、中身が変わらないとみなせるフォルダー。</summary>
    public required string[] ImmutableRoots { get; init; }

    /// <summary>ビルドの完了後に動くはずだった独自のターゲット。cslive では実行されない。</summary>
    public string[] SkippedTargets { get; init; } = [];

    /// <summary>変わったらパッケージの復元からやり直す必要がある入力のハッシュ。</summary>
    public string ProjectFilesFingerprint { get; set; } = "";

    /// <summary>変わったら再評価が必要な入力のハッシュ。</summary>
    public string InputsFingerprint { get; set; } = "";

    /// <summary><see cref="InputsFingerprint"/> から、`.cs` の増減を除いたもの。</summary>
    public string OtherInputsFingerprint { get; set; } = "";

    /// <summary>`.cs` の増減を、MSBuild を動かさずに反映できるプロジェクトの ID。</summary>
    public string[] DefaultSourceProjects { get; set; } = [];
}

/// <summary>解析の結果をどのように得たか。</summary>
internal enum EvaluationKind
{
    /// <summary>前回から変わっていない。</summary>
    Unchanged,

    /// <summary>増減した `.cs` だけを反映した。</summary>
    SourcesUpdated,

    /// <summary>MSBuild を動かした。</summary>
    Evaluated,
}

[JsonSerializable(typeof(SolutionModel))]
[JsonSerializable(typeof(ProjectModel))]
[JsonSerializable(typeof(AppModel))]
internal sealed partial class ModelJsonContext : JsonSerializerContext;
