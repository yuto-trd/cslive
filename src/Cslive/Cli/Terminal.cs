namespace Cslive.Cli;

internal enum MessageKind
{
    Progress,
    Error,
    Warning,

    /// <summary>`--verbose` のときだけ表示する。</summary>
    Detail,

    /// <summary>常に表示するが、目立たせない。</summary>
    Notice,
}

/// <summary>
/// 標準エラーへの表示。アプリの標準出力を汚さないよう、cslive 自身の出力はすべて標準エラーに出す。
/// Console の色 API は端末の設定を書き換え、直後の exec に影響しうるので、エスケープシーケンスを直接書く。
/// </summary>
internal static class Terminal
{
    private static readonly Lock s_lock = new();
    private static readonly bool s_useColor =
        !Console.IsErrorRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    private static bool s_progressVisible;

    public static bool IsVerbose { get; set; }

    public static void Write(MessageKind kind, string english, string japanese)
        => Write(kind, UserLanguage.Select(english, japanese));

    public static void Write(MessageKind kind, string text)
    {
        lock (s_lock)
        {
            if (kind == MessageKind.Progress)
            {
                // 途中経過は端末でだけ表示し、次の出力で上書きする
                if (s_useColor)
                {
                    Console.Error.Write($"\r\e[2K\e[2m{text}\e[0m");
                    s_progressVisible = true;
                }

                return;
            }

            if (kind == MessageKind.Detail && !IsVerbose)
            {
                return;
            }

            ClearProgress();
            Console.Error.WriteLine(kind switch
            {
                _ when !s_useColor => text,
                MessageKind.Error => $"\e[31m{text}\e[0m",
                MessageKind.Warning => $"\e[33m{text}\e[0m",
                _ => $"\e[2m{text}\e[0m",
            });
        }
    }

    public static void ClearProgress()
    {
        lock (s_lock)
        {
            if (s_progressVisible)
            {
                Console.Error.Write("\r\e[2K");
                s_progressVisible = false;
            }
        }
    }
}
