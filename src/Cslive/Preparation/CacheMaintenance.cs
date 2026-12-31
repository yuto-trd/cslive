using System.Globalization;

namespace Cslive.Preparation;

/// <summary>もう使われないワークスペースの掃除。</summary>
internal static class CacheMaintenance
{
    private static readonly TimeSpan s_interval = TimeSpan.FromDays(1);

    // 使われていない期間がこれより長いものを消す
    private static readonly TimeSpan s_retention = TimeSpan.FromDays(14);

    // もう一度使われる見込みが低いものと、全体の大きさが上限を超えたときに消してよいもの
    private static readonly TimeSpan s_shortRetention = TimeSpan.FromDays(1);
    private const long MaxTotalSize = 20L * 1024 * 1024 * 1024;

    // 掃除をしている間のロック。更新日時は、最後まで終えた時刻を表す
    private static string LockFile => Path.Combine(CslivePaths.CacheRoot, "maintenance.lock");

    // 調べた大きさの記録。1 行に「名前 最後に使った日時 大きさ」
    private static string SizesFile => Path.Combine(CslivePaths.CacheRoot, "sizes.txt");

    // 消すものは、まずここへ移動する。消している途中で終わっても、壊れたワークスペースが使われることはない
    private static string TrashDirectory => Path.Combine(CslivePaths.CacheRoot, "trash");

    public static void MarkUsed(string workspaceDirectory) => Directory.SetLastWriteTimeUtc(workspaceDirectory, DateTime.UtcNow);

    /// <summary>
    /// 1 日に 1 回、準備と並行して掃除する。アプリの起動を待たせないように、終わっていなくてもそのまま起動する。
    /// 最後まで終えていなければ、次に cslive を使ったときに続きを行う。
    /// </summary>
    public static void Start()
    {
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(LockFile) >= s_interval)
        {
            new Thread(Run) { IsBackground = true, Name = "cache maintenance", Priority = ThreadPriority.BelowNormal }.Start();
        }
    }

    /// <summary>指定したプロジェクトか、指定したフォルダーの中のプロジェクトのワークスペースを消す。</summary>
    /// <returns>消した数と、使われているので残した数。</returns>
    public static (int Deleted, int Kept) Delete(string path)
    {
        string[] workspaces = [.. GetWorkspaces().Where(x => WorkspaceTarget.Load(x)?.IsIn(path) == true)];
        int deleted = workspaces.Count(TryDiscard);
        EmptyTrash();
        return (deleted, workspaces.Length - deleted);
    }

    private static void Run()
    {
        try
        {
            using var file = new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
            File.SetLastWriteTimeUtc(file.SafeFileHandle, DateTime.UnixEpoch);
            DateTime now = DateTime.UtcNow;
            List<(string Directory, DateTime LastUsed)> remaining = [];
            foreach (string workspace in GetWorkspaces())
            {
                DateTime lastUsed = Directory.GetLastWriteTimeUtc(workspace);
                if (now - lastUsed < GetRetention(WorkspaceTarget.Load(workspace)) || !TryDiscard(workspace))
                {
                    remaining.Add((workspace, lastUsed));
                }
            }

            EmptyTrash();
            ReduceSize([.. remaining.OrderByDescending(x => x.LastUsed)], now);
            EmptyTrash();
            File.SetLastWriteTimeUtc(file.SafeFileHandle, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // ほかの cslive が掃除している。または、書き込めない場所にある
            Log.Write($"Could not clean the cache: {e.Message}");
        }
    }

    private static TimeSpan GetRetention(WorkspaceTarget? target)
    {
        if (target is not null && !Directory.Exists(target.Root))
        {
            // 上のフォルダーもなければ、外付けのドライブを外しているだけかもしれない
            return Directory.Exists(Path.GetDirectoryName(target.Root)) ? TimeSpan.Zero : s_retention;
        }

        // cslive を更新すると、前の版で作ったものは使われなくなる。対象のファイルは、別のブランチに切り替えただけでもなくなる
        return target?.ToolStamp == CslivePaths.ToolStamp && File.Exists(target.EntryPath) ? s_retention : s_shortRetention;
    }

    /// <summary>全体の大きさが上限を超えていれば、最後に使ったのが古いものから消す。</summary>
    /// <param name="workspaces">新しいものから順に並べる。</param>
    private static void ReduceSize((string Directory, DateTime LastUsed)[] workspaces, DateTime now)
    {
        // 調べるのに時間がかかるので、前に調べてから使われていないものは、そのときの結果を使う
        HashSet<string> known = File.Exists(SizesFile) ? [.. File.ReadAllLines(SizesFile)] : [];
        ILookup<string, string> sizes = known.Where(x => x.Contains(' ')).ToLookup(x => x[..x.LastIndexOf(' ')], x => x[(x.LastIndexOf(' ') + 1)..]);
        List<string> current = [];
        long total = 0;
        foreach ((string directory, DateTime lastUsed) in workspaces)
        {
            string key = $"{Path.GetFileName(directory)} {lastUsed.Ticks}";
            if (!long.TryParse(sizes[key].FirstOrDefault(), CultureInfo.InvariantCulture, out long size))
            {
                size = GetSize(directory);
                File.AppendAllText(SizesFile, $"{key} {size}\n");
            }

            total += size;
            if (total > MaxTotalSize && now - lastUsed >= s_shortRetention && TryDiscard(directory))
            {
                total -= size;
            }
            else
            {
                current.Add($"{key} {size}");
            }
        }

        File.WriteAllLines(SizesFile, current);
    }

    private static long GetSize(string directory)
    {
        // アプリのフォルダーには、ソースのフォルダーへのリンクがある。リンクの先は数えない
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        return new DirectoryInfo(directory).EnumerateFiles("*", options).Sum(x => x.Length);
    }

    /// <summary>CSLIVE_HOME の指定を誤ったときに、無関係なフォルダーを消さないように、cslive が作ったと分かるものだけを扱う。</summary>
    private static string[] GetWorkspaces()
        => !Directory.Exists(CslivePaths.WorkspacesDirectory) ? []
            : [.. Directory.GetDirectories(CslivePaths.WorkspacesDirectory)
                .Where(static x => File.Exists(Path.Combine(x, WorkspaceUse.FileName)) || File.Exists(Path.Combine(x, WorkspaceLock.FileName)))];

    private static bool TryDiscard(string workspace)
    {
        CslivePaths.CreatePrivateDirectory(TrashDirectory);
        bool isMoved = WorkspaceUse.TryMove(workspace, Path.Combine(TrashDirectory, $"{Path.GetFileName(workspace)}.{Guid.NewGuid():N}"));
        if (isMoved)
        {
            Log.Write($"Deleted a cache: {workspace}");
        }

        return isMoved;
    }

    /// <summary>消すために移動したものを、実際に消す。</summary>
    public static void EmptyTrash()
    {
        foreach (string directory in Directory.Exists(TrashDirectory) ? Directory.GetDirectories(TrashDirectory) : [])
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 次に掃除するときに、もう一度試す
                Log.Write($"Could not delete a cache: {directory}: {e.Message}");
            }
        }
    }
}
