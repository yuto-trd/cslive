namespace Cslive.Preparation;

/// <summary>長く使われていないワークスペースの掃除。</summary>
internal static class CacheMaintenance
{
    private static readonly TimeSpan s_retention = TimeSpan.FromDays(14);

    public static void MarkUsed(string workspaceDirectory) => Directory.SetLastWriteTimeUtc(workspaceDirectory, DateTime.UtcNow);

    public static void RemoveUnusedWorkspaces()
    {
        if (!Directory.Exists(CslivePaths.WorkspacesDirectory))
        {
            return;
        }

        foreach (string directory in Directory.GetDirectories(CslivePaths.WorkspacesDirectory))
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < s_retention)
            {
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                Log.Write($"{s_retention.TotalDays} 日間使われていないキャッシュを削除しました: {directory}");
            }
            catch (IOException e)
            {
                Log.Write($"キャッシュを削除できませんでした: {directory}: {e.Message}");
            }
        }
    }
}
