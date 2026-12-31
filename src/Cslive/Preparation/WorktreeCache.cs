using Cslive.Cli;

namespace Cslive.Preparation;

/// <summary>
/// 同じリポジトリの別の worktree で変換した結果を引き継ぐ。
/// 引き継いだ後は互いに独立しているので、違うブランチを同時に動かしても影響し合わない。
/// </summary>
internal static class WorktreeCache
{
    private const string OutputDirectoryName = "out";

    /// <summary>まだ何も変換していないワークスペースなら、最後に使われた worktree の結果を複製する。</summary>
    public static void Inherit(string directory)
    {
        string output = Path.Combine(directory, OutputDirectoryName);
        if (Directory.Exists(output) || FindSource(directory) is not { } source)
        {
            return;
        }

        // 引き継ぎ元は自分の結果を作り始めているので、互いに待ち合うことはない。変換中なら、終わるのを待って使うほうが速い。
        // 引き継ぐのは変換の結果だけ。MSBuild による解析の結果には絶対パスが多いので、worktree ごとにやり直す
        using FileStream? use = WorkspaceUse.TryHold(source);
        if (use is null)
        {
            return;
        }

        using FileStream _ = WorkspaceLock.Acquire(source);
        string sourceOutput = Path.Combine(source, OutputDirectoryName);
        AtomicDirectory.EnsureCreated(output, temporary =>
            Parallel.ForEach(Directory.EnumerateFiles(sourceOutput, "*", SearchOption.AllDirectories).Where(x => !x.EndsWith(".tmp", StringComparison.Ordinal)), file =>
            {
                // APFS や XFS では実体が共有されるので、内容が変わらない限り容量を使わない
                string target = Path.Combine(temporary, Path.GetRelativePath(sourceOutput, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }));
        Terminal.Write(
            MessageKind.Detail,
            $"Starting from the cache of another worktree: {source}",
            $"別の worktree のキャッシュを引き継ぎました: {source}");
    }

    private static string? FindSource(string directory)
    {
        string name = Path.GetFileName(directory);
        return Directory.GetDirectories(Path.GetDirectoryName(directory)!, name[..name.LastIndexOf('-')] + "-*")
            .Where(x => x != directory && Directory.Exists(Path.Combine(x, OutputDirectoryName)))
            .MaxBy(Directory.GetLastWriteTimeUtc);
    }
}
