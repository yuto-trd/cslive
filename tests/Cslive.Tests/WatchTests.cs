using System.Diagnostics;

namespace Cslive.Tests;

public sealed class WatchTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task 変更のたびに再起動し終了時にアプリを残さない()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", "Console.WriteLine($\"v1 pid={Environment.ProcessId}\"); Thread.Sleep(-1);");
        using Process watch = _directory.Start("watch");
        var output = new OutputWaiter(watch);
        await output.WaitForAsync("v1 pid=");

        _directory.Replace("Program.cs", "v1", "v2");
        await output.WaitForAsync("v2 pid=");

        // エラーの間は、動いているアプリを止めない
        _directory.Replace("Program.cs", "Thread", "Tread");
        await output.WaitForAsync("1 error. Fix and save to apply the changes (the running app keeps running)");
        _directory.Replace("Program.cs", "Tread", "Thread");
        await output.WaitForAsync("The errors are gone.");

        // プロジェクトファイルのエラーでも同じ
        _directory.Replace("App.csproj", "</Project>", "</Projec>");
        await output.WaitForAsync("Could not evaluate the project.");
        await output.WaitForAsync("cslive: Fix and save to apply the changes");
        _directory.Replace("App.csproj", "</Projec>", "</Project>").Replace("Program.cs", "v2", "v3");
        string line = await output.WaitForAsync("v3 pid=");

        using Process app = Process.GetProcessById(int.Parse(line[(line.IndexOf('=') + 1)..]));
        if (OperatingSystem.IsWindows())
        {
            // 後始末の機会がない、cslive だけの強制終了
            watch.Kill();
        }
        else
        {
            using Process kill = Process.Start("kill", ["-TERM", watch.Id.ToString()]);
            await kill.WaitForExitAsync();
        }

        await watch.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private const string LiveProgram = """
        var app = new App();
        app.Register();
        Console.WriteLine($"variable={Environment.GetEnvironmentVariable("CSLIVE_WATCH") ?? "none"}");
        while (true)
        {
            app.Tick();
            Console.WriteLine($"{Local()} pid={Environment.ProcessId} ");

            // プロジェクトのフォルダーに書き続けるアプリでも、編集に気付けることを確かめる
            File.WriteAllText("app.log", "");
            Thread.Sleep(10);
        }

        string Local() => "local-1";
        """;

    private const string LiveApp = """
        using System.Reflection.Metadata;

        [assembly: MetadataUpdateHandler(typeof(Handler))]

        static class Handler
        {
            static void UpdateApplication(Type[]? types) => Console.WriteLine($"notified {types is null}");
        }

        struct Counter
        {
            public int Value;

            public void Add() => Value += 1;
        }

        class App
        {
            private readonly string[] _names = ["a", "bb", "ccc"];
            private Counter _counter;
            private int _ticks;
            private Func<string>? _method;

            private event Action? Changed;

            public void Register()
            {
                int handled = 0;
                string first = "x", second = "y";
                _method = Text;
                Changed += () =>
                {
                    handled++;
                    Func<string> inner = () => $"handler-1 {first} {second}";
                    Console.WriteLine($"{inner()} handled={handled}");
                };
            }

            public void Tick()
            {
                _ticks++;
                _counter = default;
                _counter.Add();
                Changed?.Invoke();
                TryGet(out string text);
                Console.WriteLine($"{_method!()} {text} {Generic(1)} {Generic("")} {string.Join(' ', Items())} {GetAsync().Result} add-{_counter.Value} {Filter()} ticks={_ticks} ");
            }

            private string Text() => "text-1";

            private bool TryGet(out string text)
            {
                text = "out-1";
                return true;
            }

            private string Generic<T>(T value) => $"{typeof(T).Name}-1";

            private IEnumerable<string> Items()
            {
                yield return "item-1";
            }

            private async Task<string> GetAsync()
            {
                await Task.Yield();
                return "async-1";
            }

            // 参照渡しの引数を持つメソッドはネイティブのまま残り、行番号も殻に書かれる
            private static void Swap(ref int left, ref int right) => (left, right) = (right, left);

            private string Filter()
            {
                int minimum = 1;
                return "filter-" + string.Concat(_names.Where(x => x.Length > 0 || minimum > 0));
            }
        }
        """;

    [Theory]
    [InlineData("30,1000")]
    [InlineData("off")]
    [InlineData("always")]
    public async Task 編集したメソッドを再起動せずに反映する(string jit)
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", LiveProgram).Write("App.cs", LiveApp);
        using Process watch = _directory.Start("watch", "-e", $"CSLIVE_JIT={jit}");
        try
        {
            var output = new OutputWaiter(watch);
            await output.WaitForAsync("ticks=40 ");
            string process = GetValue(await output.WaitForAsync("local-1 pid="), "pid");
            Assert.Contains("variable=none", output.Text);

            // 2 回続けて編集し、登録済みのハンドラーが何世代でも追いつくことを確かめる
            foreach ((string before, string after) in ((string, string)[])[("-1", "-2"), ("-2", "-3")])
            {
                _directory.Replace("App.cs", before, after).Replace("App.cs", $"Value += {before[1]};", $"Value += {after[1]};").Replace("App.cs", "struct Counter", "\nstruct Counter");
                string line = await output.WaitForAsync($"text{after} out{after} Int32{after} String{after} item{after} async{after} add{after} filter-abbccc ");
                Assert.True(int.Parse(GetValue(line, "ticks")) > 40);
                line = await output.WaitForAsync($"handler{after} x y ");
                Assert.True(int.Parse(GetValue(line, "handled")) > 40);

                _directory.Replace("Program.cs", before, after);
                Assert.Equal(process, GetValue(await output.WaitForAsync($"local{after} pid="), "pid"));
            }

            // 捕捉する変数の順序が変わっても、同じ変数を使い続ける
            _directory.Replace("App.cs", "handler-3 {first} {second}", "handler-4 {second} {first}");
            await output.WaitForAsync("handler-4 y x ");

            // 今は使われていないラムダなら、別の変数を捕捉するようになってもよい
            _directory.Replace("App.cs", "x => x.Length > 0 || minimum > 0", "x => x.Length > _ticks * 0 + minimum");
            await output.WaitForAsync("filter-bbccc ");

            Assert.Contains("notified True", output.Text);
            Assert.DoesNotContain("Restarted", output.Text);
        }
        finally
        {
            watch.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task 実行中に反映できない編集では再起動する()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", LiveProgram).Write("App.cs", LiveApp);
        using Process watch = _directory.Start("watch");
        try
        {
            var output = new OutputWaiter(watch);
            await output.WaitForAsync("ticks=5 ");

            // 登録済みのハンドラーが、登録したときには捕捉していなかった変数を使う
            _directory.Replace("App.cs", "handler-1 {first}", "handler-2 {_ticks}{first}");
            await output.WaitForAsync("because a lambda that is in use needs other variables");
            await output.WaitForAsync("handler-2 1x y handled=1");

            _directory.Replace("Program.cs", "{Local()}", "{Local()} main-2");
            await output.WaitForAsync("because code that runs only once at startup changed");
            await output.WaitForAsync("local-1 main-2 ");

            _directory.Replace("App.cs", "private int _ticks;", "private int _ticks = 1000;");
            await output.WaitForAsync("because declarations or other files changed");
            await output.WaitForAsync("ticks=1001 ");
            Assert.DoesNotContain("Applied", output.Text);
        }
        finally
        {
            watch.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task 指定すれば必ず再起動する()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", LiveProgram).Write("App.cs", LiveApp);
        using Process watch = _directory.Start("watch", "--no-hot-reload");
        try
        {
            var output = new OutputWaiter(watch);
            await output.WaitForAsync("ticks=5 ");
            _directory.Replace("App.cs", "text-1", "text-2");
            Assert.Contains(" ticks=1 ", await output.WaitForAsync("text-2 "));
            await output.WaitForAsync("Restarted");
            Assert.DoesNotContain("Applied", output.Text);
        }
        finally
        {
            watch.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task キー操作で再起動する()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows では、特定のプロセスにだけ Ctrl+Break を送れない");
        _directory.WriteApp("App.csproj").Write("Program.cs", LiveProgram).Write("App.cs", LiveApp);
        using Process watch = _directory.Start("watch");
        try
        {
            var output = new OutputWaiter(watch);
            string first = GetValue(await output.WaitForAsync("local-1 pid="), "pid");

            // 端末からは、cslive とアプリの両方に届く
            using Process kill = Process.Start("kill", ["-QUIT", watch.Id.ToString(), first]);
            await output.WaitForAsync("Restarted");
            await output.WaitForAsync("pid=", exclude: $"pid={first} ");
            Assert.DoesNotContain("The app exited", output.Text);
        }
        finally
        {
            watch.Kill(entireProcessTree: true);
        }
    }

    private static string GetValue(string line, string name) => line.Split(' ').First(x => x.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..].TrimEnd();
}
