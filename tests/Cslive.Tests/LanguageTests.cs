using System.Text.RegularExpressions;
using Cslive.Cli;

namespace Cslive.Tests;

public sealed class LanguageTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task Dotnetの表示言語に合わせる()
    {
        _directory.WriteApp("App.csproj", properties: "<TargetFramework /><TargetFrameworks>net10.0;net9.0</TargetFrameworks>");
        Assert.Equal("cslive: Target not found: missing", await GetErrorAsync("en", "missing"));
        Assert.Equal("cslive: Target not found: missing", await GetErrorAsync("de", "missing"));
        Assert.Equal("cslive: 対象が見つかりません: missing", await GetErrorAsync("ja", "missing"));
        Assert.Equal("cslive: 対象が見つかりません: missing", await GetErrorAsync("ja-JP", "missing"));

        // MSBuild のターゲットの中で見つけたエラー
        Assert.Contains("--framework で 1 つ指定してください。", await GetErrorAsync("ja"));
    }

    [Fact]
    public async Task 言語を切り替えると保存済みの理由も切り替わる()
    {
        _directory.WriteApp("App.csproj")
            .Write("Program.cs", "Console.WriteLine(Text.Count([1, 2]) + 1);")
            .Write("Text.cs", "static class Text { public static int Count(ReadOnlySpan<int> values) => values.Length; }");
        Assert.Contains("Text.cs:1: declaration with ref, Span or similar", await GetErrorAsync("en", "-v"));

        // Text.cs は変換し直さないので、理由は前回保存したものになる
        _directory.Replace("Program.cs", "+ 1", "+ 2");
        string error = await GetErrorAsync("ja", "-v");
        Assert.Contains("Text.cs:1: 宣言に ref や Span などを含む", error);
        Assert.Contains("1/1 プロジェクト, 1 メソッドを変換", error);
    }

    [Fact]
    public void ヘルプのオプションはどの言語でも同じ()
    {
        (string english, string japanese) = CliOptions.HelpText;
        Assert.Equal(17, GetNames(english).Length);
        Assert.Equal(GetNames(english), GetNames(japanese));
        Assert.DoesNotMatch(@"[^\x00-\x7F]", english);

        static string[] GetNames(string help)
            => [.. Regex.Matches(help, @"^ +((-\w, )?--[\w-]+|(test|watch|check|clean) )", RegexOptions.Multiline).Select(x => x.Value.Trim())];
    }

    private async Task<string> GetErrorAsync(string language, params string[] arguments)
        => (await _directory.RunAsync("", arguments, [("DOTNET_CLI_UI_LANGUAGE", language)])).Error;
}
