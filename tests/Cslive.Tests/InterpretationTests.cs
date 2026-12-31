using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Cslive.Tests;

/// <summary>解釈実行と JIT が、通常どおりコンパイルした場合と同じように動くこと。</summary>
public sealed partial class InterpretationTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    /// <summary>tests/Corpus の出力を比べる。言語機能ごとの確認は、すべてここで行う。</summary>
    [Fact]
    public async Task 検証用プログラムの結果が実行方法によらず同じになる()
    {
        var corpus = new TestDirectory(fixture, CsliveFixture.GetMetadata("CorpusPath"));
        Task<RunResult> native = corpus.RunAsync("--native");
        Dictionary<string, Task<RunResult>> interpreted = new[] { "", "off", "always", "2,3,sync" }
            .ToDictionary(x => x, x => corpus.RunAsync("", [], [("CSLIVE_JIT", x), ("CSLIVE_JIT_LOG", "1")]));

        string[] expected = GetLines(await native);
        Assert.Equal(42, (await native).ExitCode);
        foreach ((string mode, Task<RunResult> task) in interpreted)
        {
            RunResult result = await task;

            // JIT に失敗しても解釈実行のまま続くので、結果だけでは気付けない
            string error = string.Join('\n', result.Error.Split('\n')
                .Where(x => !x.StartsWith("[JIT] ") || (x.Contains("cannot be compiled") && !x.Contains("JitUnsupportedException"))));
            Assert.True(result.ExitCode == 42 && error.Length == 0, $"CSLIVE_JIT={mode}: 終了コード {result.ExitCode}\n{error}");
            string[] actual = GetLines(result);
            string section = "";
            foreach ((string x, string y) in expected.Zip(actual))
            {
                section = x.StartsWith("==") ? x : section;
                Assert.True(x == y, $"CSLIVE_JIT={mode} {section}\n期待: {x}\n実際: {y}");
            }

            Assert.Equal(expected.Length, actual.Length);
        }

        // file 修飾子の付いた型の内部の名前には、ソースのパスのハッシュが含まれる
        static string[] GetLines(RunResult result) => Regex.Replace(result.Output, ">F[0-9A-F]{64}__", ">F__").Split('\n');
    }

    [Fact]
    public async Task 例外が起きた行をネイティブと同じように報告する()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            var service = new Service();
            await service.RunAsync([3, 2, 1, 0]);

            class Service
            {
                public async Task RunAsync(int[] values)
                {
                    await Task.Yield();
                    foreach (int value in values.Select(x =>
                        Divide(12, x)))
                    {
                        Console.WriteLine(value);
                    }
                }

                private static int Divide(int x, int y)
                {
                    int Core()
                    {
                        return x / y;
                    }

                    return Core();
                }
            }
            """);

        RunResult native = await _directory.RunAsync("--native");
        string[] expected = GetLines(native);
        Assert.Equal(["20", "23", "10", "9", "2"], expected);
        foreach (string mode in new[] { "", "off", "always" })
        {
            RunResult result = await _directory.RunAsync("", [], [("CSLIVE_JIT", mode)]);
            Assert.Equal((native.Output, native.ExitCode), (result.Output, result.ExitCode));
            Assert.Equal(expected, GetLines(result));
        }

        static string[] GetLines(RunResult result) => [.. LinePattern().Matches(result.Error).Select(x => x.Groups[1].Value)];
    }

    /// <summary>ASP.NET Core や Task のように、エンジンの外のコードが例外を捕まえて表示する場合。</summary>
    [Fact]
    public async Task フレームワークが捕まえた例外でも利用者の行を報告する()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            foreach (Task task in new[] { Task.Run(() => Service.Run(1)), Task.Run(() => Service.Run(0)), Service.RunAsync(), Service.OuterAsync(), Task.Run(Service.OuterAsync) })
            {
                ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
                Console.WriteLine($"## {task.Exception!.InnerException!.StackTrace}");
            }

            static class Service
            {
                public static int Run(int x)
                {
                    return Check(x) + 1;
                }

                private static int Check(int x)
                {
                    if (x > 0)
                    {
                        throw new InvalidOperationException();
                    }

                    return new Dictionary<string, int>()["なし"];
                }

                public static async Task RunAsync()
                {
                    await Task.Yield();
                    Run(0);
                }

                public static async Task OuterAsync()
                {
                    try
                    {
                        await RunAsync();
                    }
                    finally
                    {
                        await Task.Yield();
                    }
                }
            }
            """);

        string native = string.Join('|', (await _directory.GetOutputAsync("--native")).Split("## ").Select(GetLines));
        Assert.Equal("|18,11,1|21,11,1|21,11,27|21,11,27,34,39|21,11,27,34,39", native);

        // await を含む finally の終わりの行だけは省かれる
        string expected = native.Replace(",39", "");
        foreach (string mode in new[] { "", "off", "always" })
        {
            RunResult result = await _directory.RunAsync("", [], [("CSLIVE_JIT", mode)]);
            Assert.DoesNotContain("Cslive.Runtime", result.Output);
            Assert.Equal(expected, string.Join('|', result.Output.Split("## ").Select(GetLines)));
        }

        static string GetLines(string trace) => string.Join(',', LinePattern().Matches(trace).Select(x => x.Groups[1].Value));
    }

    /// <summary>
    /// 呼び出しを抜けるたびにスタックトレース全体を作り直すと、深さの 2 乗の時間がかかり、この例は 1 分以上かかる。
    /// 途中を後回しにしても、最も外側の呼び出しまで正しい行が残ること。
    /// </summary>
    [Fact]
    public async Task 深い再帰を抜ける例外でも遅くならずにすべての行を報告する()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            using System.Diagnostics;
            using System.Text.RegularExpressions;

            // Windows のメインスレッドのスタックは小さく、この深さには足りない
            var thread = new Thread(Check, 64 * 1024 * 1024);
            thread.Start();
            thread.Join();

            static void Check()
            {
                for (int i = 0; i < 50; i++)
                {
                    try { new Derived().Visit(20); } catch (InvalidOperationException) { }
                }

                var watch = Stopwatch.StartNew();
                try
                {
                    new Derived().Visit(6000);
                }
                catch (InvalidOperationException e)
                {
                    Show(e);
                }

                // フレームワークが捕まえる場合
                Task task = Task.Factory.StartNew(() => Tests.Run(6000), CancellationToken.None, TaskCreationOptions.None, new SameThreadScheduler());
                Show(task.Exception!.InnerException!);
                Console.Error.WriteLine($"{watch.Elapsed.TotalSeconds:F1} s");
            }

            static void Show(Exception e)
            {
                string[] lines = [.. Regex.Matches(e.StackTrace!, @"Program\.cs:line (\d+)").Select(x => x.Groups[1].Value)];
                Console.WriteLine($"{lines.Length}: {string.Join(' ', lines[..6])} ... {string.Join(' ', lines[^6..])}");
            }

            static class Tests
            {
                public static void Run(int depth)
                {
                    Console.Write("");
                    new Derived().Visit(depth);
                }
            }

            class SameThreadScheduler : TaskScheduler
            {
                protected override IEnumerable<Task>? GetScheduledTasks() => null;

                protected override void QueueTask(Task task) => TryExecuteTask(task);

                protected override bool TryExecuteTaskInline(Task task, bool wasQueued) => TryExecuteTask(task);
            }

            class Base
            {
                public virtual int Visit(int depth)
                {
                    if (depth == 0)
                    {
                        throw new InvalidOperationException();
                    }

                    return Next(depth - 1) + 1;
                }

                public virtual int Next(int depth)
                    => Visit(depth);
            }

            class Derived : Base
            {
                public override int Visit(int depth)
                    => base.Visit(depth);
            }
            """);

        string expected = await _directory.GetOutputAsync("--native");
        Assert.StartsWith("18003: ", expected);
        foreach (string mode in new[] { "", "off" })
        {
            RunResult result = await _directory.RunAsync("", [], [("CSLIVE_JIT", mode)]);
            Assert.Equal(expected, result.Output);
            Assert.InRange(double.Parse(result.Error.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture), 0, 30);
        }
    }

    [Fact]
    public async Task 呼び出し元のアセンブリを調べるライブラリを使える()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Resources.cs", """
                using System.Reflection;
                namespace Lib;
                public class Resources
                {
                    private readonly string _owner;
                    public Resources() { _owner = GetName(Assembly.GetCallingAssembly()); }
                    public string Owner => _owner;
                    public string Reader => GetName(Assembly.GetCallingAssembly());
                    public static string GetCaller() => GetName(Assembly.GetCallingAssembly());
                    public static string GetCaller<T>(T value) => GetName(Assembly.GetCallingAssembly()) + value;
                    public static string GetSelf() => GetCaller();
                    private static string GetName(Assembly assembly) => assembly.GetName().Name!;
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", """
                using Lib;
                for (int i = 0; i < 2; i++)
                {
                    Console.WriteLine($"{Resources.GetCaller()} {Resources.GetCaller(1)} {new Resources().Owner} {new Resources().Reader} {Resources.GetSelf()} {new[] { 0 }.Select(x => Resources.GetCaller()).Single()}");
                }
                """);

        Assert.Equal("App App1 App App Lib App\nApp App1 App App Lib App", await _directory.GetOutputAsync("--native", "App"));
        foreach (string mode in new[] { "", "off", "always" })
        {
            Assert.Equal("App App1 App App Lib App\nApp App1 App App Lib App", (await _directory.RunAsync("", ["App"], [("CSLIVE_JIT", mode)])).Output);
        }
    }

    [Fact]
    public async Task メソッド本体の編集ではアセンブリを作り直さない()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            Console.WriteLine($"{Text.Get()} {File.GetLastWriteTimeUtc(typeof(Text).Assembly.Location).Ticks}");
            static class Text { public static string Get() => "a"; }
            """);
        string[] first = (await _directory.GetOutputAsync()).Split(' ');
        Assert.Equal("a", first[0]);

        Assert.Equal(["b", first[1]], (await _directory.Replace("Program.cs", "\"a\"", "\"b\"").GetOutputAsync()).Split(' '));

        string[] declared = (await _directory.Replace("Program.cs", "class Text {", "class Text { public static int Added;").GetOutputAsync()).Split(' ');
        Assert.Equal("b", declared[0]);
        Assert.NotEqual(first[1], declared[1]);
    }

    [Fact]
    public async Task JITや解釈実行を使わないこともできる()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            int sum = 0;
            for (int i = 0; i < 100; i++)
            {
                sum += i;
            }

            Console.WriteLine($"{sum} {AppDomain.CurrentDomain.GetAssemblies().Any(x => x.GetName().Name == "Cslive.Runtime")}");
            """);
        (string, string)[] environment = [("CSLIVE_JIT", "1,1,sync"), ("CSLIVE_JIT_LOG", "1")];

        RunResult result = await _directory.RunAsync("", [], environment);
        Assert.Equal("4950 True", result.Output);
        Assert.Contains("[JIT]", result.Error);

        Assert.Equal(new RunResult(0, "4950 True", ""), await _directory.RunAsync("", ["--no-jit"], environment));
        Assert.Equal(new RunResult(0, "4950 False", ""), await _directory.RunAsync("", ["--native"], environment));
    }

    /// <summary>
    /// `[Obsolete(error: true)]` の型を使う宣言は、エンジンのために書き足すコードからは参照できない。
    /// `[Experimental]` のほうは、利用者が抑止していれば参照できる。
    /// </summary>
    [Fact]
    public async Task 変換できないメソッドだけをネイティブで動かす()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            using System.Diagnostics.CodeAnalysis;
            Console.WriteLine($"{Users.Describe()} {typeof(Legacy).GetMethod("Use")!.Invoke(null, [5, null])} {Legacy.Other(1)}");

            [Experimental("MY001")]
            class Preview { public int Value => 3; }

            static class Users
            {
                public static string Describe()
                {
            #pragma warning disable MY001
                    return Describe(new Preview());
                }

                private static string Describe(Preview preview) => $"試験 {preview.Value}";
            #pragma warning restore MY001
            }

            [Obsolete("使わない", error: true)]
            class Old;

            static class Legacy
            {
                [Obsolete("使わない", error: true)]
                public static int Use(int value, out Old? old)
                {
                    old = null;
                    return value * 2;
                }

                public static int Other(int x) => x + 1;
            }
            """);

        RunResult result = await _directory.RunAsync("-v");

        Assert.True(result is { ExitCode: 0, Output: "試験 3 10 2" }, $"終了コード {result.ExitCode}\n{result.Output}\n{result.Error}");
        Assert.StartsWith("cslive: Methods that run natively (1):\n  Program.cs:26: declaration that the shell cannot contain (CS0619)\ncslive: ", result.Error);
    }

    /// <summary>参照している Roslyn より新しい構文は、変換できないものとしてネイティブで動かす。無視すると、黙って違う結果になる。</summary>
    [Fact]
    public async Task 新しい構文を無視しない()
    {
        _directory
            .Write("App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
                </Project>
                """)
            .Write("Program.cs", """
                Console.WriteLine($"{Demo.Describe(new Cat("a"))} {Demo.Describe(new Dog(5))} {Demo.Describe(default)} {Demo.IsCat(new Dog(1))} {Demo.CreateList().Capacity}");
                public record Cat(string Name);
                public record Dog(int Age);
                public union Pet(Cat, Dog);
                static class Demo
                {
                    public static string Describe(Pet pet) => pet switch { Cat cat => cat.Name, Dog { Age: > 3 } dog => $"{dog.Age}", Dog => "dog", null => "none" };
                    public static bool IsCat(Pet pet) => pet is Cat;
                    public static List<int> CreateList() => [with(17)];
                }
                """);

        Assert.Equal("a 5 none False 17", await _directory.GetOutputAsync());
    }

    /// <summary>Unix では cslive 自身がアプリに置き換わるので、cslive を終了させればアプリも終わる。Windows では親子の別々のプロセスになる。</summary>
    [Fact]
    public async Task csliveを強制終了するとアプリも終わる()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", "Console.WriteLine(Environment.ProcessId); Thread.Sleep(-1);");
        using Process cslive = _directory.Start();
        string? line = await cslive.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2));
        Assert.True(int.TryParse(line, out int id), line);
        using Process app = Process.GetProcessById(id);

        cslive.Kill();

        await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 終了後にプロセスを残さない()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "ほかのプロセスの環境変数を調べる方法がない");
        string marker = $"CSLIVE_TEST_{Guid.NewGuid():N}";
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(Lib.Api.Text); Thread.Sleep(1000);")
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", "namespace Lib; public static class Api { public const string Text = \"ok\"; }");

        // 目印を付けて起動したプロセスが、実行中には見つかり、終了後には見つからないこと
        foreach (string[] arguments in new string[][] { ["App"], ["--force", "App"] })
        {
            Task<RunResult> run = _directory.RunAsync("", arguments, [(marker, "1")]);
            int seen = 0;
            while (!run.IsCompleted)
            {
                seen = Math.Max(seen, await CountProcessesAsync(marker));
            }

            Assert.Equal(new RunResult(0, "ok", ""), await run);
            Assert.NotEqual(0, seen);
            Assert.Equal(0, await CountProcessesAsync(marker));
        }
    }

    private static async Task<int> CountProcessesAsync(string marker)
    {
        using Process process = Process.Start(new ProcessStartInfo("ps", [OperatingSystem.IsMacOS() ? "-axEww" : "axeww"]) { RedirectStandardOutput = true })!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output.Split('\n').Count(x => x.Contains(marker));
    }

    [GeneratedRegex(@"Program\.cs:line (\d+)")]
    private static partial Regex LinePattern();
}
