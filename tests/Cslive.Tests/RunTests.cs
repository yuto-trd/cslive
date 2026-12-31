using System.IO.Compression;

namespace Cslive.Tests;

/// <summary>アプリの起動そのものと、`dotnet run` との互換性。</summary>
public sealed class RunTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task 引数と標準入力と終了コードがそのまま伝わる()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            Console.WriteLine($"[{string.Join("|", args)}] {Console.In.ReadToEnd()}");
            return 7;
            """);

        RunResult result = await _directory.RunAsync("piped", [".", "a b", "--flag", "-c"]);

        Assert.Equal("[a b|--flag|-c] piped", result.Output);
        Assert.Equal(7, result.ExitCode);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task ソースツリーには何も作らない()
    {
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(Lib.Api.Text);")
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", "namespace Lib; public static class Api { public const string Text = \"ok\"; }");

        Assert.Equal("ok", await _directory.GetOutputAsync("App"));

        string[] files = [.. Directory.EnumerateFiles(_directory.Path, "*", SearchOption.AllDirectories)
            .Select(x => Path.GetRelativePath(_directory.Path, x).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.Equal(["App/App.csproj", "App/Program.cs", "Lib/Api.cs", "Lib/Lib.csproj"], files);
    }

    /// <summary>参照先の実行ファイルや、テスト用の設定のように、SDK が出力フォルダーに直接書き込むものがある。</summary>
    [Fact]
    public async Task 出力先を指定したプロジェクトでも本物の出力フォルダーには書き込まない()
    {
        const string Properties = "<OutputPath>../out/</OutputPath><AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>";
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Tool/Tool.csproj" />""", Properties)
            .Write("App/Program.cs", """
                Console.WriteLine(string.Join(' ', Directory.GetFiles(AppContext.BaseDirectory, "*.json").Select(x => Path.GetFileName(x)).Where(x => !x.EndsWith(".dev.json")).Order(StringComparer.Ordinal)));
                """)
            .WriteApp("Tool/Tool.csproj", properties: Properties)
            .Write("Tool/Program.cs", "return 0;")
            .WriteApp("ConfiguredTests/ConfiguredTests.csproj", """<PackageReference Include="xunit.v3" Version="4.0.4" />""", Properties)
            .Write("ConfiguredTests/SampleTests.cs", "public class SampleTests { [Xunit.Fact] public void Works() { } }")
            .Write("ConfiguredTests/testconfig.json", "{ }");

        Assert.Equal(0, (await _directory.RunAsync("check", "App")).ExitCode);
        Assert.Equal("App.deps.json App.runtimeconfig.json Tool.deps.json Tool.runtimeconfig.json", await _directory.GetOutputAsync("App"));
        Assert.Contains("Total: 1, Errors: 0, Failed: 0", await _directory.GetOutputAsync("test", "ConfiguredTests"));
        string workspace = Assert.Single(Directory.GetDirectories(fixture.Workspaces, "ConfiguredTests-*"));
        Assert.Single(Directory.GetFiles(Path.Combine(workspace, "app"), "ConfiguredTests.testconfig.json", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(_directory.Path, "out")));
    }

    [Fact]
    public async Task スタックトレースに元のソースの行番号が出る()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", "\n\nthrow new InvalidOperationException(\"boom\");");

        RunResult result = await _directory.RunAsync();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Program.cs:line 3", result.Error);
    }

    [Fact]
    public async Task エントリーアセンブリと配置場所がビルドした場合と同じになる()
    {
        _directory
            .WriteApp("App.csproj", """
                <None Include="data/**" CopyToOutputDirectory="PreserveNewest" />
                <None Include="linked.txt" Link="Fixtures\sub\renamed.txt" CopyToOutputDirectory="PreserveNewest" />
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                """)
            .Write("data/config.json", """{"value":"content"}""")
            .Write("linked.txt", "linked")
            .Write("Program.cs", """
                string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "config.json"));
                Console.WriteLine(Newtonsoft.Json.Linq.JObject.Parse(json)["value"]);
                Console.WriteLine(System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name);
                Console.WriteLine(File.Exists(Path.Combine(AppContext.BaseDirectory, "Newtonsoft.Json.dll")));
                Console.WriteLine(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sub", "renamed.txt")));
                """);

        Assert.Equal(["content", "App", "True", "linked"], (await _directory.GetOutputAsync()).ReplaceLineEndings("\n").Split('\n'));
    }

    /// <summary>テストデータなどを、出力フォルダーからの相対パスで探すコードが多い。</summary>
    [Fact]
    public async Task アプリのフォルダーから上にたどってソースのファイルを使える()
    {
        // キャッシュがソースの中にあっても、再帰的に調べるアプリが終わらなくなることはない
        (string, string)[] environment = [("CSLIVE_HOME", Path.Combine(_directory.Path, "cache", "cslive"))];
        _directory
            .Write("All.slnx", "<Solution />")
            .Write("shared/common.txt", "common")
            .WriteApp("src/App/App.csproj")
            .Write("src/App/top.txt", "top")
            .Write("src/App/Data/a.txt", "a")
            .Write("src/App/Program.cs", """
                string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
                string root = AppContext.BaseDirectory;
                while (!File.Exists(Path.Combine(root, "All.slnx")))
                {
                    root = Path.GetDirectoryName(root)!;
                }

                Console.WriteLine(File.ReadAllText(Path.Combine(root, "shared", "common.txt")));
                Console.WriteLine(string.Join(' ', Directory.GetFiles(root, "*.txt", SearchOption.AllDirectories).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)));
                File.WriteAllText(Path.Combine(project, "Data", "written.log"), "written");
                File.WriteAllText(Path.Combine(project, "own.log"), "own");
                """);
        Assert.Equal("common\na.txt common.txt top.txt", await RunAsync("src/App"));
        Assert.True(File.Exists(Path.Combine(_directory.Path, "src/App/Data/written.log")));

        // コンパイルに関係しないファイルの増減も反映する
        _directory.Write("src/App/added.txt", "").Write("src/Lib/lib.txt", "").Delete("src/App/top.txt");
        Assert.Equal("common\na.txt added.txt common.txt lib.txt", await RunAsync("src/App"));

        // 出力先の設定が変わったら、アプリの場所も変わる
        _directory.Write("Directory.Build.props", "<Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput></PropertyGroup></Project>")
            .Replace("src/App/Program.cs", "\"../../..\"", "\"../../../../src/App\"");
        Assert.Equal("common\na.txt added.txt common.txt lib.txt", await RunAsync("src/App"));

        // キャッシュを消しても、リンクの先にあるソースは消えない
        await RunAsync("clean");
        Assert.False(Directory.Exists(Path.Combine(_directory.Path, "cache", "cslive", "workspaces")));
        Assert.Equal(["a.txt", "written.log"], Directory.GetFiles(Path.Combine(_directory.Path, "src/App/Data")).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(_directory.Path, "shared/common.txt")));

        async Task<string> RunAsync(string argument)
        {
            RunResult result = await _directory.RunAsync("", [argument], environment);
            Assert.True(result.ExitCode == 0, result.Error);
            return result.Output;
        }
    }

    [Fact]
    public async Task XMLドキュメントを出力する()
    {
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", """
                Console.WriteLine(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Lib.xml")));
                Console.WriteLine(Lib.Api.Get(1));
                """)
            .WriteLibrary("Lib/Lib.csproj", properties: "<GenerateDocumentationFile>true</GenerateDocumentationFile>")
            .Write("Lib/Api.cs", """
                namespace Lib;

                /// <summary>
                /// See <see cref="Get{T}(T)"/>.
                /// </summary>
                public static class Api
                {
                    /// <summary>First</summary>
                    /// <param name="value">a &lt; b</param>
                    public static string Get<T>(T value) => $"v1 {value}";

                    public static int Undocumented;
                }
                """);
        const string Expected = """
            <?xml version="1.0"?>
            <doc>
                <assembly>
                    <name>Lib</name>
                </assembly>
                <members>
                    <member name="T:Lib.Api">
                        <summary>
                        See <see cref="M:Lib.Api.Get``1(``0)"/>.
                        </summary>
                    </member>
                    <member name="M:Lib.Api.Get``1(``0)">
                        <summary>First</summary>
                        <param name="value">a &lt; b</param>
                    </member>
                </members>
            </doc>

            v1 1
            """;
        Assert.Equal(Expected.ReplaceLineEndings("\n"), await _directory.GetOutputAsync("App"));
        Assert.Equal(Expected.ReplaceLineEndings("\n"), await _directory.GetOutputAsync("--native", "App"));

        _directory.Replace("Lib/Api.cs", "First", "Second").Replace("Lib/Api.cs", "v1", "v2");
        Assert.Equal(Expected.ReplaceLineEndings("\n").Replace("First", "Second").Replace("v1", "v2"), await _directory.GetOutputAsync("App"));
    }

    [Fact]
    public async Task 起動プロファイルの環境変数と引数を使う()
    {
        _directory
            .WriteApp("App.csproj")
            .Write("Program.cs", """Console.WriteLine($"{Environment.GetEnvironmentVariable("VALUE")} [{string.Join("|", args)}]");""")
            .Write("Properties/launchSettings.json", """
                {
                  // コメントと末尾のカンマを許す
                  "profiles": {
                    "IIS": { "commandName": "IISExpress" },
                    "First": { "commandName": "Project", "commandLineArgs": "--name \"a b\"", "environmentVariables": { "VALUE": "first" } },
                    "Second": { "commandName": "Project", "environmentVariables": { "VALUE": "second" } },
                  }
                }
                """);

        Assert.Equal("first [--name|a b]", await _directory.GetOutputAsync());
        Assert.Equal("first [cli]", await _directory.GetOutputAsync(".", "cli"));
        Assert.Equal("second []", await _directory.GetOutputAsync("--launch-profile", "second"));
        Assert.Equal("env []", await _directory.GetOutputAsync("--no-launch-profile", "-e", "VALUE=env"));
    }

    [Fact]
    public async Task 実行できるフレームワークが一つなら自動で選ぶ()
    {
        // 並べておいても選ばれない、この OS では実行できないもの
        string other = OperatingSystem.IsWindows() ? "net48" : "net10.0-windows";
        _directory
            .Write("App.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFrameworks>net10.0;{other}</TargetFrameworks><EnableWindowsTargeting>true</EnableWindowsTargeting></PropertyGroup>
                </Project>
                """)
            .Write("Program.cs", "System.Console.WriteLine(System.Environment.Version.Major);");

        Assert.Equal("10", await _directory.GetOutputAsync());

        RunResult ambiguous = await _directory.Replace("App.csproj", other, "net9.0").RunAsync();
        Assert.Equal(1, ambiguous.ExitCode);
        Assert.StartsWith("cslive: This project targets more than one framework (net10.0;net9.0).", ambiguous.Error);
    }

    [Fact]
    public async Task 実行できないものは理由を示して断る()
    {
        _directory.WriteLibrary("Lib/Lib.csproj").Write("Lib/A.cs", "class A;").Write("wasm/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Microsoft.AspNetCore.Components.WebAssembly" Version="10.0.0" /><PackageReference Include="Microsoft.AspNetCore.Components.WebAssembly.DevServer" Version="10.0.0" PrivateAssets="all" /></ItemGroup>
            </Project>
            """).Write("wasm/Program.cs", "System.Console.WriteLine();");

        Assert.Contains("is not an executable project", (await _directory.RunAsync("Lib")).Error);
        Assert.Contains("Target not found", (await _directory.RunAsync("missing")).Error);
        Assert.Contains("There is no .csproj in", (await _directory.RunAsync()).Error);
        Assert.StartsWith("cslive: Projects for WebAssembly are not supported.", (await _directory.RunAsync("wasm")).Error);

        _directory.WriteLibrary("Fs/Fs.fsproj", """<Compile Include="L.fs" />""").Write("Fs/L.fs", "module L\nlet x = 1\n")
            .WriteApp("UsesFs/App.csproj", """<ProjectReference Include="../Fs/Fs.fsproj" />""").Write("UsesFs/Program.cs", "Console.WriteLine(L.x);");
        Assert.StartsWith("cslive: Cannot run because a project that is not C# is referenced: Fs.fsproj", (await _directory.RunAsync("UsesFs")).Error);
    }

    [Fact]
    public async Task 署名したアセンブリと言語別リソースを組み合わせて使える()
    {
        using var rsa = new System.Security.Cryptography.RSACryptoServiceProvider(2048);
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(_directory.Path).FullName, "key.snk"), rsa.ExportCspBlob(includePrivateParameters: true));

        const string Signed = "<SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../key.snk</AssemblyOriginatorKeyFile>";
        _directory
            .WriteLibrary("Lib/Lib.csproj", properties: Signed + "<Version>2.3.4</Version>")
            .Write("Lib/Text.resx", Resx("Hello")).Write("Lib/Text.ja.resx", Resx("こんにちは"))
            .Write("Lib/Api.cs", """
                namespace Lib;
                public static class Api
                {
                    public static string Get(string culture) => new System.Resources.ResourceManager("Lib.Text", typeof(Api).Assembly)
                        .GetString("Greeting", new System.Globalization.CultureInfo(culture))!;
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""", Signed)
            .Write("App/Text.resx", Resx("App")).Write("App/Text.ja.resx", Resx("アプリ"))
            .Write("App/Program.cs", """
                var app = new System.Resources.ResourceManager("App.Text", System.Reflection.Assembly.GetExecutingAssembly());
                Console.WriteLine($"{Lib.Api.Get("en")} {Lib.Api.Get("ja")} {app.GetString("Greeting", new System.Globalization.CultureInfo("ja"))}");
                Console.WriteLine(typeof(Lib.Api).Assembly.GetName().GetPublicKeyToken()!.Length);
                """);

        Assert.Equal(["Hello こんにちは アプリ", "8"], (await _directory.GetOutputAsync("App")).ReplaceLineEndings("\n").Split('\n'));

        _directory.Write("Lib/Text.ja.resx", Resx("やあ"));
        Assert.StartsWith("Hello やあ アプリ", await _directory.GetOutputAsync("App"));
    }

    [Fact]
    public async Task プロジェクトファイルと違う名前のプロジェクトを参照できる()
    {
        const string GetName = "public static string Name => typeof(Api).Assembly.GetName().Name!;";
        _directory
            .WriteLibrary("Inner/Inner.csproj", properties: "<AssemblyName>Inner.Renamed</AssemblyName>")
            .Write("Inner/Api.cs", $$"""namespace Inner; public static class Api { {{GetName}} }""")
            .WriteLibrary("Packed/Packed.csproj", """<ProjectReference Include="../Inner/Inner.csproj" />""", "<PackageId>Contoso.Packed</PackageId>")
            .Write("Packed/Api.cs", $$"""namespace Packed; public static class Api { {{GetName}} public static string InnerName => Inner.Api.Name; }""")
            .WriteLibrary("Both/Both.csproj", properties: "<AssemblyName>Both.Renamed</AssemblyName><PackageId>Contoso.Both</PackageId>")
            .Write("Both/Api.cs", $$"""namespace Both; public static class Api { {{GetName}} }""")
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Packed/Packed.csproj" /><ProjectReference Include="../Both/Both.csproj" />""")
            .Write("App/Program.cs", """Console.WriteLine($"{Packed.Api.Name} {Packed.Api.InnerName} {Both.Api.Name}");""");

        Assert.Equal("Packed Inner.Renamed Both.Renamed", await _directory.GetOutputAsync("App"));
    }

    [Fact]
    public async Task ほかのOSやCPU向けのファイルは配置しない()
    {
        string[] runtimes = ["linux-arm64", "linux-musl-arm64", "linux-musl-x64", "linux-x64", "osx", "osx-arm64", "osx-x64", "unix", "win-arm64", "win-x64", "win-x86"];
        string packages = Directory.CreateDirectory(Path.Combine(_directory.Path, "packages")).FullName;
        using (ZipArchive package = ZipFile.Open(Path.Combine(packages, "NativeFiles.1.0.0.nupkg"), ZipArchiveMode.Create))
        {
            Add("NativeFiles.nuspec", "<package><metadata><id>NativeFiles</id><version>1.0.0</version><authors>a</authors><description>d</description></metadata></package>");
            foreach (string runtime in runtimes)
            {
                Add($"runtimes/{runtime}/native/native.dat", runtime);
            }

            void Add(string name, string content)
            {
                using var writer = new StreamWriter(package.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        // 利用者の NuGet のキャッシュには何も加えない
        string global = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        _directory
            .WriteApp("App.csproj", """<PackageReference Include="NativeFiles" Version="1.0.0" />""", $"""
                <RestoreAdditionalProjectSources>{packages}</RestoreAdditionalProjectSources>
                <RestorePackagesPath>{packages}</RestorePackagesPath>
                <RestoreFallbackFolders>{global}</RestoreFallbackFolders>
                """)
            .Write("Program.cs", """
                string root = Path.Combine(AppContext.BaseDirectory, "runtimes");
                Console.WriteLine(string.Join(' ', Directory.GetDirectories(root).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
                Console.WriteLine(string.Join(' ', ((string)AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES")!).Split(Path.PathSeparator)
                    .Where(x => x.StartsWith(root)).Select(x => Path.GetRelativePath(root, x).Split(Path.DirectorySeparatorChar)[0])));
                """);

        string current = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        string[] expected = [.. runtimes.Where(x => x == "unix" || x == current || x == current.Split('-')[0])];
        Assert.Equal([string.Join(' ', expected), current], (await _directory.GetOutputAsync()).Split('\n'));
    }

    [Fact]
    public async Task ランタイムを同梱する設定でも起動できる()
    {
        _directory
            .WriteApp("App.csproj", properties: "<RuntimeIdentifier>$(NETCoreSdkRuntimeIdentifier)</RuntimeIdentifier><SelfContained>true</SelfContained>")
            .Write("Program.cs", """Console.WriteLine(typeof(object).Assembly.Location.StartsWith(AppContext.BaseDirectory));""");

        Assert.Equal("True", await _directory.GetOutputAsync());
    }

    private static string Resx(string value) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <root>
          <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
          <resheader name="version"><value>2.0</value></resheader>
          <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>
          <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>
          <data name="Greeting" xml:space="preserve"><value>{value}</value></data>
        </root>
        """;

    /// <summary>`dotnet build` では、参照先が実行ファイルのプロジェクトなら、それを起動するためのファイルも同じフォルダーに置かれる。</summary>
    [Fact]
    public async Task 参照先の実行ファイルを別のプロセスとして起動できる()
    {
        _directory
            .WriteApp("Worker/Worker.csproj", """<PackageReference Include="System.IO.Hashing" Version="10.0.0" />""", "<Version>3.1.0</Version>")
            .Write("Worker/Program.cs", """
                Console.WriteLine($"{Worker.Version} {System.IO.Hashing.Crc32.HashToUInt32("a"u8)} {string.Join(',', args)}");
                public static class Worker { public static string Version => "v1"; }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Worker/Worker.csproj" />""")
            .Write("App/Program.cs", """
                using System.Diagnostics;
                static class Program
                {
                    static int Main()
                    {
                        string worker = Path.Combine(AppContext.BaseDirectory, "Worker");
                        using Process process = OperatingSystem.IsWindows() ? Process.Start("dotnet", [worker + ".dll", "a", "b"]) : Process.Start(worker, ["a", "b"]);
                        process.WaitForExit();
                        bool hasVersion = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "App.deps.json")).Contains("\"assemblyVersion\": \"3.1.0.0\"");
                        Console.WriteLine($"{Worker.Version} {process.ExitCode} {File.Exists(worker + ".deps.json")} {hasVersion}");
                        return 0;
                    }
                }
                """);

        Assert.Equal("v1 3904355907 a,b\nv1 0 True True", await _directory.GetOutputAsync("App"));
        _directory.Replace("Worker/Program.cs", "v1", "v2");
        Assert.Equal("v2 3904355907 a,b\nv2 0 True True", await _directory.GetOutputAsync("App"));
    }

    /// <summary>エンジンが型を覚えたままだと、AssemblyLoadContext に読み込んだプラグインなどを解放できなくなる。</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("always")]
    public async Task 使い終わった動的な型を解放できる(string jit)
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", """
            using System.Reflection;
            using System.Reflection.Emit;
            using System.Runtime.CompilerServices;

            WeakReference assembly = Host.Run();
            for (int i = 0; assembly.IsAlive && i < 50; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(10);
            }

            Console.WriteLine(assembly.IsAlive);

            static class Host
            {
                [MethodImpl(MethodImplOptions.NoInlining)]
                public static WeakReference Run()
                {
                    var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Plugin"), AssemblyBuilderAccess.RunAndCollect);
                    ModuleBuilder module = assembly.DefineDynamicModule("Plugin");
                    Type type = module.DefineType("Plugin", TypeAttributes.Public).CreateType();
                    Type value = module.DefineType("Value", TypeAttributes.Public | TypeAttributes.Sealed, typeof(ValueType)).CreateType();
                    Console.WriteLine(typeof(Host).GetMethod("Use")!.MakeGenericMethod(type, value).Invoke(null, [Activator.CreateInstance(type), Activator.CreateInstance(value)]));
                    return new WeakReference(type.Assembly);
                }

                public static string Use<T, TValue>(T plugin, TValue value) where TValue : struct
                {
                    int count = 0;
                    List<T> list = [plugin];
                    for (int i = 0; i < 100; i++) list.ForEach(x => count++);
                    Func<TValue> get = () => value;
                    Action<T> add = Add;
                    add(plugin);
                    return $"{count} {get()} {Get<TValue>()} {list.Select(x => x!.GetType().Name).Single()}";
                    void Add(T x) => count++;
                }

                private static T Get<T>() where T : struct => new();
            }
            """);

        Assert.Equal("101 Value Value Plugin\nFalse", await _directory.GetOutputAsync("-e", $"CSLIVE_JIT={jit}"));
    }

    /// <summary>プラグインは、本体と同じ名前のアセンブリを自分用に読み込むことがある。</summary>
    [Fact]
    public async Task 同じ名前のアセンブリを別々に読み込める()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", """
                namespace Lib;
                public record struct Point(int X);
                public static class Api
                {
                    private static readonly List<Point> s_points = [];
                    public static string Add(int x)
                    {
                        object point = new Point(x);
                        s_points.Add((Point)point);
                        return string.Join(",", s_points.Select(p => p.X));
                    }
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", """
                using System.Runtime.Loader;
                string first = Lib.Api.Add(1);
                Type plugin = new AssemblyLoadContext("Plugin").LoadFromAssemblyPath(typeof(Lib.Api).Assembly.Location).GetType("Lib.Api")!;
                Console.WriteLine($"{first} {plugin.GetMethod("Add")!.Invoke(null, [2])} {Lib.Api.Add(3)}");
                """);

        Assert.Equal("1 2 1,3", await _directory.GetOutputAsync("App"));
    }

    /// <summary>`dotnet build -f` と同じく、参照先のプロジェクトは自分のフレームワークのまま使う。</summary>
    [Fact]
    public async Task フレームワークを指定しても参照先には影響しない()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj", properties: "<TargetFramework /><TargetFrameworks>netstandard2.0;netstandard2.1</TargetFrameworks><LangVersion>latest</LangVersion>")
            .Write("Lib/Api.cs", """
                namespace Lib;
                public static class Api
                {
                #if NETSTANDARD2_1
                    public static string Name => "2.1";
                #else
                    public static string Name => "2.0";
                #endif
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(Lib.Api.Name);");

        Assert.Equal("2.1", await _directory.GetOutputAsync("-f", "net10.0", "App"));
        Assert.Equal("2.1", await _directory.GetOutputAsync("-p", "TargetFramework=net10.0", "App"));
    }

    /// <summary>参照アセンブリには、固定サイズバッファーの中身も必要になる。</summary>
    [Fact]
    public async Task 参照先の固定サイズバッファーを使える()
    {
        const string Unsafe = "<AllowUnsafeBlocks>true</AllowUnsafeBlocks>";
        _directory
            .WriteLibrary("Lib/Lib.csproj", properties: Unsafe)
            .Write("Lib/Data.cs", """
                namespace Lib;
                public unsafe struct Data(int first)
                {
                    public int First = first;
                    public fixed int Values[4];
                    private int _last;
                    public int Last { get => _last + first; set => _last = value; }
                }
                public static class Source
                {
                    public static async IAsyncEnumerable<int> GetAsync() { await Task.Yield(); yield return 6; }
                    public static IEnumerable<int> Get() { yield return 7; }
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""", Unsafe)
            .Write("App/Program.cs", """
                unsafe
                {
                    var data = new Lib.Data(3) { Last = 4 };
                    data.Values[1] = 5;
                    Console.WriteLine($"{(byte*)data.Values - (byte*)&data} {data.Values[1]} {data.Last} {sizeof(Lib.Data)} {Lib.Source.Get().Single()}");
                }
                """);

        string expected = await _directory.GetOutputAsync("--native", "App");
        Assert.Equal(expected, await _directory.GetOutputAsync("App"));
    }
}
