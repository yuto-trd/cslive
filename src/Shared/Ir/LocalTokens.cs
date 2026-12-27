namespace Cslive.Ir;

/// <summary>
/// worktree ごとに違う値の代わりに、変換結果に書いておく目印。アプリに渡すときに実際の値へ戻す。
/// これによって、変換結果は worktree が違っても同じになる。
/// </summary>
internal static class LocalTokens
{
    /// <summary>
    /// アセンブリや PDB に書く場合の長さ。書き込んだ後で、より短い実際のパスに置き換えられるように長くしてある。
    /// </summary>
    public const int PaddedLength = 260;

    /// <summary>コミットの番号の長さ。同じ長さなので、どこに書かれていてもそのまま置き換えられる。</summary>
    public const int RevisionLength = 40;

    public const string SourceRoot = "<cslive:source-root>";
    public const string Workspace = "<cslive:workspace>";

    // アプリの .runtimeconfig.json で、エンジンに実際の値を伝えるときの名前
    public const string SourceRootProperty = "Cslive.SourceRoot";
    public const string WorkspaceProperty = "Cslive.Workspace";
    public const string RevisionProperty = "Cslive.SourceRevision";

    public static readonly string PaddedSourceRoot = SourceRoot.PadRight(PaddedLength, '_');
    public static readonly string PaddedWorkspace = Workspace.PadRight(PaddedLength, '_');
    public static readonly string Revision = "<cslive:source-revision>".PadRight(RevisionLength, '_');

    /// <summary>IR は後から書き換えないので、余白を除いて短くする。</summary>
    public static string TrimPadding(string text) => text.Length < PaddedLength
        ? text
        : text.Replace(PaddedSourceRoot, SourceRoot, StringComparison.Ordinal).Replace(PaddedWorkspace, Workspace, StringComparison.Ordinal);
}
