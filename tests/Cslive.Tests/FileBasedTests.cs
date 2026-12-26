namespace Cslive.Tests;

/// <summary>.csproj のない単体の .cs。</summary>
public sealed class FileBasedTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task ディレクティブを解釈して実行する()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj").Write("Lib/Api.cs", "namespace Lib; public static class Api { public static string Text => \"lib-1\"; }")
            .Write("Directory.Build.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);FROM_PROPS</DefineConstants></PropertyGroup></Project>")
            .Write("tools/tool.cs", """
                #!/usr/bin/env cslive
                #:package Newtonsoft.Json@13.0.3
                #:project ../Lib/Lib.csproj
                #:property DefineConstants=$(DefineConstants);FROM_DIRECTIVE
                Console.WriteLine($"{Newtonsoft.Json.JsonConvert.SerializeObject(args)} {Lib.Api.Text}");
                #if FROM_DIRECTIVE && FROM_PROPS
                Console.WriteLine("defined");
                #endif
                """);

        Assert.Equal("[\"a\"] lib-1\ndefined", (await _directory.GetOutputAsync("tools/tool.cs", "a")).ReplaceLineEndings("\n"));

        Assert.DoesNotContain("(MSBuild)", (await _directory.RunAsync("-v", "tools/tool.cs")).Error);

        // ディレクティブだけを変えた場合も、再評価して反映する
        _directory.Replace("Lib/Api.cs", "lib-1", "lib-2").Replace("tools/tool.cs", ";FROM_DIRECTIVE", ";OTHER");
        Assert.Equal("[] lib-2", await _directory.GetOutputAsync("tools/tool.cs"));

        _directory.Replace("tools/tool.cs", "#if FROM_DIRECTIVE", "#if OTHER");
        Assert.EndsWith("defined", await _directory.GetOutputAsync("tools/tool.cs"));
    }

    [Fact]
    public async Task 誤ったディレクティブを報告する()
    {
        RunResult result = await _directory.Write("bad.cs", "#:unknown x\nConsole.WriteLine();").RunAsync("bad.cs");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("bad.cs(1)", result.Error);
    }
}
