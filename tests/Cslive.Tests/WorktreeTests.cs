using System.Diagnostics;

namespace Cslive.Tests;

/// <summary>同じリポジトリの worktree の間で、変換結果を引き継ぐ。</summary>
public sealed class WorktreeTests(CsliveFixture fixture)
{
    private readonly TestDirectory _main = fixture.CreateDirectory();
    private TestDirectory _other = fixture.CreateDirectory();

    [Fact]
    public async Task 引き継いだ結果は新しいworktreeの場所を指す()
    {
        _main
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", """
                using System.Runtime.CompilerServices;
                namespace Lib;
                public static class Api
                {
                    public static string Interpreted([CallerFilePath] string path = "") => path;

                    public static string Native(ReadOnlySpan<int> values, [CallerFilePath] string path = "") => path + values.Length;

                    public static string CallNative(ref int count) => Native([1, 2]);

                    public static void ThrowNative(ReadOnlySpan<int> values) => throw new InvalidOperationException();
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", """
                using System.Reflection;
                int count = 0;
                Console.WriteLine(Lib.Api.Interpreted());
                Console.WriteLine(Lib.Api.CallNative(ref count));
                try { Lib.Api.ThrowNative([1]); } catch (Exception e) { Console.WriteLine(e.StackTrace); }
                Console.WriteLine(typeof(Lib.Api).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
                """);
        string commit = CreateWorktree();
        Assert.Equal(GetExpected(_main, commit), await _main.GetOutputAsync("App"));

        RunResult inherited = await _other.RunAsync("-v", "App");
        Assert.Equal(GetExpected(_other, commit), inherited.Output);
        Assert.Equal("no changes", inherited.Compiled);

        // コミットの番号だけが変わっても、変換し直さない
        Git(_other, "commit", "--allow-empty", "-m", "next");
        RunResult committed = await _other.RunAsync("-v", "--force", "App");
        Assert.Equal(GetExpected(_other, Git(_other, "rev-parse", "HEAD")), committed.Output);
        Assert.Equal("no changes", committed.Compiled);

        static string GetExpected(TestDirectory directory, string commit)
        {
            string root = PathUtility.ResolveLinks(directory.Path), program = Path.Combine(root, "App", "Program.cs"), api = Path.Combine(root, "Lib", "Api.cs");
            return $"""
                {program}
                {api}2
                   at Lib.Api.ThrowNative(ReadOnlySpan`1 values) in {api}:line 11
                   at Program.<Main>$(string[]) in {program}:line 5
                1.0.0+{commit}
                """.ReplaceLineEndings("\n");
        }
    }

    [Fact]
    public async Task 引き継いだ後は互いに影響しない()
    {
        _main
            .WriteLibrary("Lib/Lib.csproj").Write("Lib/Api.cs", "namespace Lib; public static class Api { public static int Get() => 1; public static int Other() => 10; }")
            .WriteLibrary("Same/Same.csproj").Write("Same/Api.cs", "namespace Same; public static class Api { public static int Get() => 100; }")
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" /><ProjectReference Include="../Same/Same.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(Lib.Api.Get() + Lib.Api.Other() + Same.Api.Get());");
        CreateWorktree();
        Assert.Equal("111", await _main.GetOutputAsync("App"));

        // 引き継ぐ前に違っていたところだけを変換する
        RunResult edited = await _other.Replace("Lib/Api.cs", "=> 1;", "=> 2;").RunAsync("-v", "App");
        Assert.Equal(("112", "1/3"), (edited.Output, edited.Compiled));
        Assert.Contains("2 methods converted", edited.Error);

        RunResult unchanged = await _main.RunAsync("-v", "App");
        Assert.Equal(("111", "no changes"), (unchanged.Output, unchanged.Compiled));
        Assert.Equal("113", await _main.Replace("Lib/Api.cs", "=> 1;", "=> 3;").GetOutputAsync("App"));
        Assert.Equal("112", await _other.GetOutputAsync("App"));
    }

    [Fact]
    public async Task 属性に書かれたパスもworktreeごとの場所を指す()
    {
        _main
            .WriteApp("App.csproj", """<AssemblyMetadata Include="Directory" Value="$(MSBuildProjectDirectory)" />""")
            .Write("Program.cs", """
                using System.Reflection;
                using System.Runtime.CompilerServices;
                Console.WriteLine(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "Directory").Value);
                Console.WriteLine(typeof(Marked).GetCustomAttribute<LocationAttribute>()!.Path);

                [Location]
                class Marked;

                class LocationAttribute([CallerFilePath] string path = "") : Attribute { public string Path => path; }
                """);

        // リポジトリの中に worktree を作ることもある
        _other = new TestDirectory(fixture, Path.Combine(_main.Path, ".worktrees", "other"));
        CreateWorktree();

        foreach (TestDirectory directory in (TestDirectory[])[_main, _other, _main])
        {
            string root = PathUtility.ResolveLinks(directory.Path);
            Assert.Equal($"{root}\n{Path.Combine(root, "Program.cs")}", await directory.GetOutputAsync());
        }
    }

    /// <returns>コミットの番号。</returns>
    private string CreateWorktree()
    {
        Git(_main, "init", "-q");
        Git(_main, "add", "-A");
        Git(_main, "commit", "-m", "first");
        Git(_main, "worktree", "add", _other.Path);
        return Git(_main, "rev-parse", "HEAD");
    }

    private static string Git(TestDirectory directory, params string[] arguments)
    {
        string[] settings = ["-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false"];
        using Process process = Process.Start(new ProcessStartInfo("git", [.. settings, .. arguments])
        {
            WorkingDirectory = directory.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.Trim();
    }
}
