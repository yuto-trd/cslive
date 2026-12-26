namespace Cslive;

internal static class PathUtility
{
    public static bool IsUnder(string path, string directory)
        => path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>途中のフォルダーも含めて、シンボリックリンクを実体のパスに置き換える。</summary>
    public static string ResolveLinks(string path)
    {
        string current = Path.GetPathRoot(path)!;
        foreach (string segment in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            // まだ作られていないフォルダーは、そのままの名前で扱う
            var directory = new DirectoryInfo(Path.Combine(current, segment));
            current = (directory.Exists ? directory.ResolveLinkTarget(returnFinalTarget: true) : null)?.FullName ?? directory.FullName;
        }

        return current;
    }

    public static bool IsUnderAny(string path, IEnumerable<string> directories) => directories.Any(x => IsUnder(path, x));
}
