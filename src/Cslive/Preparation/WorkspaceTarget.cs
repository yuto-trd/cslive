namespace Cslive.Preparation;

/// <summary>ワークスペースが何のためのものか。フォルダーの名前からは分からないので、片付けるときのために中に書いておく。</summary>
/// <param name="ToolStamp">作った cslive の版。違う版の cslive からは使われない。</param>
/// <param name="Root">worktree の一番上のフォルダー。リポジトリの外では、対象のあるフォルダー。</param>
/// <param name="EntryPath">対象の .csproj または .cs。</param>
internal sealed record WorkspaceTarget(string ToolStamp, string Root, string EntryPath)
{
    private const string FileName = "target.txt";

    /// <returns>書かれていなければ null。0.2.6 までの cslive は書かない。</returns>
    public static WorkspaceTarget? Load(string directory)
    {
        try
        {
            return File.ReadAllLines(Path.Combine(directory, FileName)) is [var stamp, var root, var entry] ? new WorkspaceTarget(stamp, root, entry) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(string directory, string root, string entryPath)
    {
        // 名前が同じワークスペースでは、内容も同じになる
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            File.WriteAllLines(path, [CslivePaths.ToolStamp, PathUtility.ResolveLinks(root), PathUtility.ResolveLinks(entryPath)]);
        }
    }

    /// <summary>指定したファイルか、指定したフォルダーの中にあるものが対象か。</summary>
    public bool IsIn(string path) => EntryPath == path || PathUtility.IsUnder(EntryPath, path);
}
