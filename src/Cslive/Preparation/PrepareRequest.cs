namespace Cslive.Preparation;

/// <summary>何を、どの構成で実行するか。</summary>
internal sealed class PrepareRequest
{
    /// <summary>.csproj または .cs の絶対パス。</summary>
    public required string EntryPath { get; init; }

    public required string Configuration { get; init; }

    public required string Framework { get; init; }

    /// <summary>MSBuild に渡す "名前=値"。</summary>
    public required string[] Properties { get; init; }

    public required string WorkingDirectory { get; init; }

    public required bool ForceEvaluation { get; init; }

    /// <summary>コンパイルエラーの確認だけを行い、実行の準備はしない。</summary>
    public required bool CheckOnly { get; init; }

    /// <summary>アプリを起動する代わりに、テストを実行する。</summary>
    public required bool IsTest { get; init; }

    /// <summary>`dotnet test` の書き方で、実行するテストを絞り込んでいる。</summary>
    public required bool UsesTestFilter { get; init; }

    /// <summary>解釈実行せず、すべてコンパイルする。</summary>
    public required bool IsNative { get; init; }

    public required bool UseLaunchProfile { get; init; }

    public required string LaunchProfile { get; init; }
}

/// <summary>起動の準備ができたアプリ。</summary>
internal sealed class PreparedApp
{
    public required int ErrorCount { get; init; }

    public bool Success => ErrorCount == 0;

    public string Executable { get; init; } = "";

    /// <summary>アプリの引数より前に置く引数 (`dotnet exec app.dll` の `exec app.dll` など)。</summary>
    public string[] HostArguments { get; init; } = [];

    /// <summary>コマンドラインで引数が指定されなかったときに使う引数。</summary>
    public string[] DefaultArguments { get; init; } = [];

    /// <summary>空なら現在のフォルダーを引き継ぐ。</summary>
    public string WorkingDirectory { get; init; } = "";

    public KeyValuePair<string, string>[] Environment { get; init; } = [];

    public bool IsInterpreted { get; init; }

    /// <summary>成果物の内容を表す値。同じなら再起動は不要。</summary>
    public string BuildId { get; init; } = "";

    /// <summary>成果物のうち、アプリの実行中には差し替えられないものを表す値。これが同じなら、再起動せずに反映できる。</summary>
    public string FixedId { get; init; } = "";

    /// <summary>配下すべてを監視するフォルダー。</summary>
    public string[] WatchDirectories { get; init; } = [];

    /// <summary>直下のファイルだけを監視するフォルダー (親フォルダーの Directory.Build.props など)。</summary>
    public string[] ShallowWatchDirectories { get; init; } = [];
}
