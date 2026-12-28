using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Cslive.Cli;

internal enum MessageKind
{
    Success,
    Warning,
    Error,

    /// <summary>常に表示するが、目立たせない。</summary>
    Notice,

    /// <summary>`--verbose` のときだけ表示する。</summary>
    Detail,
}

/// <summary>
/// 標準エラーへの表示。アプリの標準出力を汚さないよう、cslive 自身の出力はすべて標準エラーに出す。
/// Console の色 API は端末の設定を書き換え、直後の exec に影響しうるので、エスケープシーケンスを直接書く。
/// </summary>
internal static partial class Terminal
{
    // すぐに終わる処理では、途中経過をちらつかせない
    private static readonly TimeSpan s_progressDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan s_progressInterval = TimeSpan.FromSeconds(1);

    private static readonly Lock s_lock = new();

    // 途中経過。null なら、時間のかかる処理をしていない
    private static string? s_progress;
    private static string s_progressNote = "";
    private static long s_progressStarted;
    private static bool s_progressVisible;
    private static Timer? s_timer;

    /// <summary>色や途中経過を表示できる。</summary>
    public static bool IsStyled { get; } =
        !Console.IsErrorRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")) && EnableEscapeSequences();

    public static bool IsVerbose { get; set; }

    /// <summary>メッセージに時刻を付ける。同じ文が続くときに、いつのものかが分かるようにする。</summary>
    public static bool ShowsTime { get; set; }

    /// <summary>アプリも同じ端末に書いている。行を書き換えるとアプリの出力を壊すので、途中経過は 1 度だけ、普通の行として表示する。</summary>
    public static bool IsShared { get; set; }

    public static void Write(MessageKind kind, string english, string japanese)
        => Write(kind, UserLanguage.Select(english, japanese));

    public static void Write(MessageKind kind, string text)
    {
        if (kind == MessageKind.Detail && !IsVerbose)
        {
            return;
        }

        string time = ShowsTime ? DateTime.Now.ToString("'['HH':'mm':'ss'] '", CultureInfo.InvariantCulture) : "";

        // 本文は端末の既定の色のままにする。黄色などは、背景の明るい端末では読みにくい
        WriteLine(kind switch
        {
            _ when !IsStyled => $"{time}cslive: {text}",
            MessageKind.Success => $"\e[2m{time}\e[0;32mcslive:\e[0m {text}",
            MessageKind.Warning => $"\e[2m{time}\e[0;33mcslive:\e[0m {text}",
            MessageKind.Error => $"\e[2m{time}\e[0;31mcslive:\e[0m {text}",
            _ => $"\e[2m{time}cslive: {text}\e[0m",
        });
    }

    /// <summary>コンパイルエラーなど、cslive 自身の言葉ではないものを、そのまま表示する。</summary>
    public static void WriteLine(string text)
    {
        lock (s_lock)
        {
            EraseProgress();
            Console.Error.WriteLine(text);
        }
    }

    /// <summary>時間のかかる処理の途中経過を、端末でだけ表示する。<see cref="ClearProgress"/> を呼ぶまで、経過時間を付けて表示し続ける。</summary>
    /// <param name="note">補足。端末の幅が足りなければ見えなくなってよいもの。</param>
    public static void ShowProgress(string english, string japanese, LocalizedText? note = null)
    {
        if (!IsStyled)
        {
            return;
        }

        lock (s_lock)
        {
            bool isFirst = s_progress is null;
            s_progress = UserLanguage.Select(english, japanese);
            s_progressNote = note is { } text ? $" ({text})" : "";
            if (isFirst)
            {
                s_progressStarted = Stopwatch.GetTimestamp();
                s_timer ??= new Timer(static _ => OnTimer());
                _ = IsShared ? s_timer.Change(s_progressInterval, Timeout.InfiniteTimeSpan) : s_timer.Change(s_progressDelay, s_progressInterval);
            }
            else if (s_progressVisible)
            {
                DrawProgress();
            }
        }
    }

    public static void ClearProgress()
    {
        lock (s_lock)
        {
            EraseProgress();
            s_progress = null;
            s_timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>処理にかかった時間を、読みやすい単位で表す。</summary>
    public static string FormatTime(TimeSpan time)
        => time < TimeSpan.FromSeconds(1)
            ? $"{(int)time.TotalMilliseconds} ms"
            : string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:F1} {UserLanguage.Select("s", "秒")}");

    private static void OnTimer()
    {
        lock (s_lock)
        {
            if (s_progress is null)
            {
                return;
            }

            if (IsShared)
            {
                Write(MessageKind.Notice, s_progress + s_progressNote);
            }
            else
            {
                DrawProgress();
            }
        }
    }

    private static void DrawProgress()
    {
        int seconds = (int)Stopwatch.GetElapsedTime(s_progressStarted).TotalSeconds;
        string elapsed = seconds > 0 ? UserLanguage.Select($" {seconds} s", $" {seconds} 秒") : "";

        // 折り返すと 2 行になり、上の行を消せなくなる。幅を超える分は表示しないように、折り返しを止めておく
        Console.Error.Write($"\r\e[2K\e[?7l\e[2mcslive: {s_progress}{elapsed}{s_progressNote}\e[0m\e[?7h");
        s_progressVisible = true;
    }

    private static void EraseProgress()
    {
        if (s_progressVisible)
        {
            Console.Error.Write("\r\e[2K");
            s_progressVisible = false;
        }
    }

    private static bool EnableEscapeSequences()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Environment.GetEnvironmentVariable("TERM") != "dumb";
        }

        // Windows Terminal 以外のコンソールでは、有効にしないと記号のまま表示される
        const int StandardError = -12;
        const uint VirtualTerminalProcessing = 4;
        nint handle = GetStdHandle(StandardError);
        return GetConsoleMode(handle, out uint mode) && SetConsoleMode(handle, mode | VirtualTerminalProcessing);
    }

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, uint mode);
}
