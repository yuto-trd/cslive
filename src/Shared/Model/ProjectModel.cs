namespace Cslive.Model;

/// <summary>
/// MSBuild の評価結果のうち、コンパイルに必要な部分だけを抜き出したもの。
/// MSBuild 側のタスクが JSON として書き出し、CLI が読み込む。
/// </summary>
public sealed record ProjectModel
{
    /// <summary>プロジェクトのパスとターゲットフレームワークの組。グラフ内で一意。</summary>
    public required string Id { get; init; }

    public required string ProjectPath { get; init; }

    public string TargetFramework { get; init; } = "";

    public string AssemblyName { get; init; } = "";

    public string OutputType { get; init; } = "";

    public string AssemblyVersion { get; init; } = "";

    public string FileVersion { get; init; } = "";

    /// <summary>アセンブリの情報に書かれるコミットの番号。Git を使っていなければ空。</summary>
    public string SourceRevision { get; init; } = "";

    /// <summary>本来なら csc に渡されるはずだった引数。</summary>
    public string[] CommandLineArgs { get; init; } = [];

    /// <summary>参照元の /reference: や /analyzer: に現れうる、このプロジェクトの出力パス。</summary>
    public string[] OutputPaths { get; init; } = [];

    public ProjectReferenceModel[] References { get; init; } = [];

    /// <summary>出力フォルダーにコピーされるはずだった依存ファイル (NuGet パッケージや DLL 参照)。ほかの OS や CPU 向けのものは除く。</summary>
    public FileCopy[] CopyLocal { get; init; } = [];

    /// <summary>
    /// 言語別のリソース。SDK のターゲットはコンパイル済みの DLL を要求するため、
    /// サテライトアセンブリへの変換は CLI 側で行う。
    /// </summary>
    public SatelliteResource[] SatelliteResources { get; init; } = [];

    /// <summary>評価時に中身まで読まれたファイル (.resx など)。変更されたら再評価が必要。</summary>
    public string[] EvaluationInputs { get; init; } = [];

    /// <summary>プロジェクトのフォルダーにあるファイルの一覧を表す値。CLI が書き込む。</summary>
    public long FilesHash { get; set; }

    /// <summary>実行ファイルのプロジェクトを起動するためのファイル。ライブラリでは null。</summary>
    public HostModel? Host { get; init; }

    /// <summary>コンパイル後にアセンブリを書き換えるツールのうち、cslive が対応していないもの (Fody など)。</summary>
    public string[] Weavers { get; init; } = [];

    /// <summary>C# のコンパイル後に IL を書き換える Avalonia XAML の設定。使わないプロジェクトでは null。</summary>
    public AvaloniaModel? Avalonia { get; init; }
}

/// <summary>.NET のランタイムがアプリを起動するときに読むファイル。</summary>
/// <param name="AppHostFile">ネイティブの実行ファイル (apphost)。生成されない構成では空。</param>
public sealed record HostModel(string DepsFile, string RuntimeConfigFile, string AppHostFile);

public sealed class ProjectReferenceModel
{
    public required string Id { get; init; }

    /// <summary>通常の参照なら空。ソースジェネレーターなどの場合は "Analyzer"。</summary>
    public string OutputItemType { get; init; } = "";

    public bool ReferenceOutputAssembly { get; init; } = true;
}

/// <summary>コピー元の絶対パスと、アプリのフォルダーから見たコピー先の相対パス。</summary>
public sealed record FileCopy(string Source, string Target);

public sealed record SatelliteResource(string Culture, string Path, string Name);

public sealed class AvaloniaModel
{
    public required string TasksAssembly { get; init; }

    /// <summary>タスクのプロパティ名と値。Avalonia のバージョン差を吸収するため名前で引き渡す。</summary>
    public Dictionary<string, string> TaskProperties { get; init; } = [];

    public string[] AnalyzerConfigFiles { get; init; } = [];

    /// <summary>リソースバンドル (!AvaloniaResources) の出力先と、その材料になるファイル。</summary>
    public string ResourcesOutput { get; init; } = "";

    public AvaloniaResourceModel[] Resources { get; init; } = [];
}

public sealed record AvaloniaResourceModel(string Path, string Link);

/// <summary>エントリーポイントとなるプロジェクトを起動するための情報。</summary>
public sealed class AppModel
{
    public required string ProjectId { get; init; }

    /// <summary>`dotnet build` での出力フォルダー。cslive はここに何も書かない。</summary>
    public string OutputDirectory { get; init; } = "";

    public string RunWorkingDirectory { get; init; } = "";

    public string RunArguments { get; init; } = "";

    /// <summary>テストのプロジェクトかどうか。</summary>
    public bool IsTestProject { get; init; }

    /// <summary>テストを自分で実行できるアプリ (Microsoft.Testing.Platform を使うもの) かどうか。</summary>
    public bool RunsOwnTests { get; init; }

    /// <summary>テストの設定 (.runsettings)。指定がなければ空。</summary>
    public string RunSettingsFile { get; init; } = "";

    /// <summary>アプリ自身ではなく別のプログラムを起動する SDK (Blazor WebAssembly など) のコマンド。通常は空。</summary>
    public string CustomRunCommand { get; init; } = "";

    /// <summary>CopyToOutputDirectory が指定されたファイル。</summary>
    public FileCopy[] Content { get; init; } = [];

    public string NuGetPackageRoot { get; init; } = "";
}
