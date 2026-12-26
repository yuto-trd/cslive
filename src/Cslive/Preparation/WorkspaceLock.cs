using Cslive.Cli;

namespace Cslive.Preparation;

/// <summary>同じ対象を複数の端末から同時に実行したときに、準備を順番に行うためのロック。</summary>
internal static class WorkspaceLock
{
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(20);

    public static FileStream Acquire(string directory)
    {
        string path = Path.Combine(directory, "lock");
        bool isWaiting = false;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
            }
            catch (IOException) when (File.Exists(path))
            {
                if (!isWaiting)
                {
                    Terminal.Write(MessageKind.Progress,
                        "cslive: Waiting for another cslive that is preparing the same project...",
                        "cslive: 別の cslive が同じプロジェクトを準備しているので待っています...");
                    isWaiting = true;
                }

                Thread.Sleep(s_interval);
            }
        }
    }
}
