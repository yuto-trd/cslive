using System.Diagnostics;

namespace Cslive.Tests;

/// <summary>使われなくなったキャッシュの掃除。ほかのテストのキャッシュを消さないように、テストごとに別の場所を使う。</summary>
public sealed class CacheTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    private string Home => Path.Combine(_directory.Path, "home");

    private string Workspaces => Path.Combine(Home, "workspaces");

    [Fact]
    public async Task 使われなくなったキャッシュを自動で消す()
    {
        _directory.WriteApp("App/App.csproj").Write("App/Program.cs", "Console.WriteLine(1);").Write("kept/App.csproj", "");
        Assert.Equal("1", (await RunAsync("App")).Output);
        string own = Assert.Single(Directory.GetDirectories(Workspaces));
        string stamp = File.ReadAllLines(Path.Combine(own, "target.txt"))[0];

        string kept = Path.Combine(_directory.Path, "kept"), entry = Path.Combine(kept, "App.csproj");
        string missing = Path.Combine(_directory.Path, "removed"), unmounted = Path.Combine(_directory.Path, "drive", "repository");
        AddWorkspace("recent", 2, stamp, kept, entry);
        AddWorkspace("old", 15, stamp, kept, entry);
        AddWorkspace("removed-worktree", 0, stamp, missing, Path.Combine(missing, "App.csproj"));
        AddWorkspace("unmounted-drive", 2, stamp, unmounted, Path.Combine(unmounted, "App.csproj"));
        AddWorkspace("other-branch-recent", 0, stamp, kept, Path.Combine(kept, "Other.csproj"));
        AddWorkspace("other-branch-old", 2, stamp, kept, Path.Combine(kept, "Other.csproj"));
        AddWorkspace("other-version-recent", 0, "0", kept, entry);
        AddWorkspace("other-version-old", 2, "0", kept, entry);
        AddWorkspace("unknown-recent", 0);
        AddWorkspace("unknown-old", 2);

        // cslive が作ったものではないフォルダー
        string unrelated = Directory.CreateDirectory(Path.Combine(Workspaces, "unrelated")).FullName;
        Directory.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-30));

        // 最後に掃除してから 1 日経つまでは、何もしない
        Assert.Equal("1", (await RunAsync("App")).Output);
        Assert.Equal(12, Directory.GetDirectories(Workspaces).Length);

        await CleanAsync();
        string[] remaining = [.. Directory.GetDirectories(Workspaces).Select(x => Path.GetFileName(x)).Where(x => x != Path.GetFileName(own)).Order(StringComparer.Ordinal)];
        Assert.Equal(["other-branch-recent", "other-version-recent", "recent", "unknown-recent", "unmounted-drive", "unrelated"], remaining);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Home, "trash")));
        Assert.True(Directory.Exists(own));
    }

    [Fact]
    public async Task 大きくなりすぎたら古いものから消す()
    {
        const long Gigabyte = 1024 * 1024 * 1024;
        _directory.WriteApp("App/App.csproj").Write("App/Program.cs", "Console.WriteLine(1);");
        Assert.Equal("1", (await RunAsync("App")).Output);
        string stamp = File.ReadAllLines(Path.Combine(Assert.Single(Directory.GetDirectories(Workspaces)), "target.txt"))[0];

        // 大きさは調べた結果を覚えているので、実際に大きなファイルを作らなくても確かめられる
        string root = Path.Combine(_directory.Path, "App"), entry = Path.Combine(root, "App.csproj");
        string sizes = Path.Combine(Home, "sizes.txt");
        foreach ((string name, int days, long size) in new[] { ("today", 0, 15), ("two-days", 2, 4), ("three-days", 3, 4), ("four-days", 4, 0) })
        {
            DateTime lastUsed = AddWorkspace(name, days, stamp, root, entry);
            File.AppendAllText(sizes, $"{name} {lastUsed.Ticks} {size * Gigabyte}\n");
        }

        await CleanAsync();
        Assert.Equal(["four-days", "today", "two-days"], Directory.GetDirectories(Workspaces).Select(x => Path.GetFileName(x)).Where(x => !x.StartsWith("App-")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 指定したプロジェクトのキャッシュだけを消す()
    {
        foreach (string name in (string[])["one/App", "one/Other", "two/App"])
        {
            _directory.WriteApp($"{name}/{Path.GetFileName(name)}.csproj").Write($"{name}/Program.cs", $"Console.WriteLine(\"{name}\"); Console.In.ReadLine();");
        }

        // 最初の 1 つは、消そうとしたときにも動いている
        using Process running = Start("one/App");
        Assert.Equal("one/App", await running.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)));
        Assert.Equal("one/Other", (await RunAsync("one/Other")).Output);
        Assert.Equal("two/App", (await RunAsync("two/App")).Output);
        Assert.Equal(3, Directory.GetDirectories(Workspaces).Length);

        RunResult partial = await RunAsync("clean", "one");
        Assert.Equal(1, partial.ExitCode);
        Assert.StartsWith("Deleted 1 cache folder(s) for ", partial.Output);
        Assert.Contains("1 cache folder(s) are in use.", partial.Error);
        Assert.Equal(["App", "App"], GetNames());

        await running.StandardInput.WriteLineAsync();
        await running.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(0, running.ExitCode);

        // worktree を消した後でも、その場所を指定できる
        Directory.Delete(Path.Combine(_directory.Path, "one"), recursive: true);
        Assert.Equal(0, (await RunAsync("clean", "one/App/App.csproj")).ExitCode);
        Assert.Equal(["App"], GetNames());
        Assert.Contains("There is no cache for ", (await RunAsync("clean", "one")).Error);
        Assert.Equal("two/App", (await RunAsync("two/App")).Output);

        Assert.StartsWith("Deleted the cache: ", (await RunAsync("clean")).Output);
        Assert.False(Directory.Exists(Workspaces));

        string[] GetNames() => [.. Directory.GetDirectories(Workspaces).Select(x => Path.GetFileName(x).Split('-')[0]).Order(StringComparer.Ordinal)];
    }

    private Task<RunResult> RunAsync(params string[] arguments) => _directory.RunAsync("", arguments, [("CSLIVE_HOME", Home)]);

    private Process Start(params string[] arguments)
    {
        ProcessStartInfo startInfo = fixture.CreateStartInfo(_directory.Path, arguments);
        startInfo.Environment["CSLIVE_HOME"] = Home;
        return Process.Start(startInfo)!;
    }

    /// <returns>最後に使った日時。</returns>
    private DateTime AddWorkspace(string name, int days, params string[] target)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Workspaces, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "lock"), "");
        if (target.Length > 0)
        {
            File.WriteAllLines(Path.Combine(directory, "target.txt"), [target[0], .. target[1..].Select(PathUtility.ResolveLinks)]);
        }

        Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddDays(-days));
        return Directory.GetLastWriteTimeUtc(directory);
    }

    /// <summary>掃除する時期が来たことにして、終わるまで cslive を繰り返し使う。掃除は準備と並行して進むので、1 回で終わるとは限らない。</summary>
    private async Task CleanAsync()
    {
        string file = Path.Combine(Home, "maintenance.lock");
        DateTime started = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(file, started.AddDays(-2));
        for (int i = 0; i < 20 && File.GetLastWriteTimeUtc(file) < started.AddMinutes(-1); i++)
        {
            Assert.Equal("1", (await RunAsync("--force", "App")).Output);
        }

        Assert.True(File.GetLastWriteTimeUtc(file) >= started.AddMinutes(-1));
    }
}
