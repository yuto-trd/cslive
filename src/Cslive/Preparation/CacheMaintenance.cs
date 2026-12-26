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
                Log.Write($"Deleted a cache unused for {s_retention.TotalDays} days: {directory}");
            }
            catch (IOException e)
            {
                Log.Write($"Could not delete a cache: {directory}: {e.Message}");
            }
        }
    }
}
