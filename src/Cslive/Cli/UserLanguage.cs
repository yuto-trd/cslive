using System.Globalization;

namespace Cslive.Cli;

/// <summary>
/// メッセージを表示する言語。`dotnet` と同じものにする。
/// 利用者に見せる文は英語と日本語を並べて書く。ログやエンジンの例外など、開発者に向けた文は英語だけにする。
/// </summary>
internal static class UserLanguage
{
    public static CultureInfo Culture { get; } = Detect();

    public static string Select(string english, string japanese)
        => Culture.TwoLetterISOLanguageName == "ja" ? japanese : english;

    private static CultureInfo Detect()
    {
        try
        {
            return Environment.GetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE") is { Length: > 0 } name
                ? CultureInfo.GetCultureInfo(name)
                : CultureInfo.CurrentUICulture;
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.CurrentUICulture;
        }
    }
}
