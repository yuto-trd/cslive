namespace Cslive.Evaluation;

/// <summary>ファイルがどのリポジトリの、どの worktree にあるか。</summary>
/// <param name="Root">worktree の一番上のフォルダー。</param>
/// <param name="Repository">すべての worktree に共通する .git フォルダー。</param>
internal sealed record GitWorktree(string Root, string Repository)
{
    /// <returns>リポジトリの中になければ null。</returns>
    public static GitWorktree? Find(string path)
    {
        for (string? directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            string git = Path.Combine(directory, ".git");
            if (Directory.Exists(git))
            {
                return new GitWorktree(directory, PathUtility.ResolveLinks(git));
            }

            if (File.Exists(git))
            {
                return new GitWorktree(directory, PathUtility.ResolveLinks(ReadRepository(git)));
            }
        }

        return null;
    }

    // `git worktree add` で作ったフォルダーでは、.git は「gitdir: <場所>」と書かれたファイルになる
    private static string ReadRepository(string gitFile)
    {
        const string Prefix = "gitdir:";
        string content = File.ReadAllText(gitFile).Trim();
        if (!content.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return gitFile;
        }

        string directory = Path.GetFullPath(content[Prefix.Length..].Trim(), Path.GetDirectoryName(gitFile)!);
        string common = Path.Combine(directory, "commondir");
        return File.Exists(common) ? Path.GetFullPath(File.ReadAllText(common).Trim(), directory) : directory;
    }
}
