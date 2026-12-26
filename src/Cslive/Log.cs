namespace Cslive;

/// <summary>利用者に見せるほどではないが、不具合を調べるときに役立つ記録。</summary>
internal static class Log
{
    private const long MaxLength = 1024 * 1024;

    private static readonly Lock s_lock = new();

    // cslive 自体の開発用。Main の開始からの時間を工程ごとに表示する
    private static readonly long s_started = System.Diagnostics.Stopwatch.GetTimestamp();
    private static readonly bool s_traces = Environment.GetEnvironmentVariable("CSLIVE_TRACE") == "1";

    public static void Trace(string phase)
    {
        if (s_traces)
        {
            Console.Error.WriteLine($"[{System.Diagnostics.Stopwatch.GetElapsedTime(s_started).TotalMilliseconds,6:F0} ms] {phase} (JIT {System.Runtime.JitInfo.GetCompiledMethodCount()} methods, {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms)");
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (s_lock)
            {
                var file = new FileInfo(CslivePaths.LogFile);
                if (file.Exists && file.Length > MaxLength)
                {
                    file.Delete();
                }

                // 現地時刻への変換は初回に 100 ms 以上かかることがあるので、協定世界時で記録する
                File.AppendAllText(file.FullName, $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z [{Environment.ProcessId}] {message}\n");
            }
        }
        catch (IOException)
        {
            // ログが書けないことを理由に処理を止めない
        }
    }
}
