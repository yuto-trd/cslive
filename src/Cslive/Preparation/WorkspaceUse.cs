using System.Runtime.InteropServices;

namespace Cslive.Preparation;

/// <summary>
/// ワークスペースを使っている間の目印。cslive と、そこから起動したアプリが動いている間は、ほかの cslive に片付けられないようにする。
/// 準備を順番に行うための <see cref="WorkspaceLock"/> とは違い、同時にいくつでも持てる。
/// </summary>
internal static partial class WorkspaceUse
{
    public const string FileName = "use";
    private const int MaxAttempts = 100;

    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(20);

    // プロセスが終わるまで持ち続ける
    private static FileStream? s_current;

    /// <summary>ワークスペースを使い始める。なければ作る。</summary>
    public static void Begin(string directory)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                CslivePaths.CreatePrivateDirectory(directory);
                if (TryHold(directory) is { } use)
                {
                    s_current = use;
                    return;
                }
            }
            catch (IOException) when (attempt < MaxAttempts)
            {
                // ちょうど片付けられている
            }

            Thread.Sleep(s_interval);
        }
    }

    /// <returns>すでに片付けられていれば null。</returns>
    public static FileStream? TryHold(string directory)
    {
        string path = Path.Combine(directory, FileName);
        var use = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
        if (File.Exists(path))
        {
            return use;
        }

        // 開いてからロックを取るまでの間に、フォルダーごと移動された
        use.Dispose();
        return null;
    }

    /// <summary>このプロセスがアプリに置き換わった後も、目印を残す。</summary>
    public static void PassToApp()
    {
        // .NET が開いたファイルは、置き換わるときに閉じられる。複製したものは閉じられず、同じロックを指し続ける
        if (s_current is { } use)
        {
            _ = dup(use.SafeFileHandle.DangerousGetHandle().ToInt32());
        }
    }

    /// <summary>誰も使っていなければ、フォルダーを移動する。</summary>
    /// <returns>使っているものがあれば false。</returns>
    public static bool TryMove(string directory, string destination)
    {
        List<FileStream> locks = [];
        try
        {
            foreach (string path in (string[])[Path.Combine(directory, FileName), Path.Combine(directory, WorkspaceLock.FileName)])
            {
                if (File.Exists(path))
                {
                    locks.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 0));
                }
            }

            if (OperatingSystem.IsWindows())
            {
                // 中のファイルが開かれていると、フォルダーを移動できない。ほかで使い始めていれば、同じ理由で失敗する
                locks.ForEach(static x => x.Dispose());
            }

            Directory.Move(directory, destination);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            locks.ForEach(static x => x.Dispose());
        }
    }

    [LibraryImport("libc")]
    private static partial int dup(int descriptor);
}
