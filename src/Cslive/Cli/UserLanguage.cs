using System.Globalization;

namespace Cslive.Cli;

/// <summary>コンパイルエラーを表示する言語。`dotnet build` と同じものにする。</summary>
internal static class UserLanguage
{
    public static CultureInfo Get()
        => Environment.GetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE") is { Length: > 0 } name
            ? CultureInfo.GetCultureInfo(name)
            : CultureInfo.CurrentUICulture;
}
