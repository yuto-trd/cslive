namespace Cslive.Ir;

/// <summary>
/// `cslive watch` と、動いているアプリの中のエンジンとのやり取り。名前付きパイプを通して、1 行の要求に 1 行で答える。
/// </summary>
internal static class LiveUpdateProtocol
{
    /// <summary>パイプの名前をアプリに渡す環境変数。</summary>
    public const string PipeVariable = "CSLIVE_WATCH";

    /// <summary>要求: IR のファイルを読み直して、変わったメソッドを差し替える。</summary>
    public const string Update = "update";

    /// <summary>応答: 差し替えた。</summary>
    public const string Applied = "applied";

    /// <summary>応答: アプリの入口のコードが変わった。もう実行し終えたか、実行している途中なので、差し替えても効果がない。</summary>
    public const string StartupChanged = "startup";

    /// <summary>応答: 使用中のラムダが、作られたときには捕捉していなかった変数を使うようになった。</summary>
    public const string CapturesChanged = "captures";

    /// <summary>応答: 想定外の失敗。後ろに説明が続く。</summary>
    public const string Failed = "failed";
}
