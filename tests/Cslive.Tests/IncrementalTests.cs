namespace Cslive.Tests;

/// <summary>編集した内容が漏れなく反映され、かつ余計な再コンパイルが起きないこと。</summary>
public sealed class IncrementalTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task 変更したプロジェクトだけを再コンパイルする()
    {
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", """Console.WriteLine($"{Lib.Api.Version} {Lib.Api.Body()}");""")
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", "namespace Lib; public static class Api { public const int Version = 1; public static string Body() => \"a\"; }");

        RunResult first = await _directory.RunAsync("-v", "App");
        Assert.Equal(("1 a", "2/2"), (first.Output, first.Compiled));

        RunResult unchanged = await _directory.RunAsync("-v", "App");
        Assert.Equal(("1 a", "no changes"), (unchanged.Output, unchanged.Compiled));

        // メソッド本体だけの変更は、参照元に影響しない
        RunResult body = await _directory.Replace("Lib/Api.cs", "\"a\"", "\"b\"").RunAsync("-v", "App");
        Assert.Equal(("1 b", "1/2"), (body.Output, body.Compiled));

        // const は参照元に埋め込まれるので、参照元も作り直す必要がある
        RunResult constant = await _directory.Replace("Lib/Api.cs", "Version = 1", "Version = 2").RunAsync("-v", "App");
        Assert.Equal(("2 b", "2/2"), (constant.Output, constant.Compiled));

        // 公開 API が変わっても、使っていないものなら参照元に影響しない
        RunResult unused = await _directory.Replace("Lib/Api.cs", "class Api {", "class Api { public static void Unused() { }").RunAsync("-v", "App");
        Assert.Equal(("2 b", "1/2"), (unused.Output, unused.Compiled));

        // 引数の型がより近いものが増えると、参照元を書き換えなくても呼び出し先が変わる
        _directory.Replace("App/Program.cs", "Lib.Api.Body()", "Lib.Api.Pick(1)").Replace("Lib/Api.cs", "class Api {", "class Api { public static string Pick(object x) => \"object\";");
        Assert.Equal("2 object", await _directory.GetOutputAsync("App"));
        Assert.Equal("2 int", await _directory.Replace("Lib/Api.cs", "class Api {", "class Api { public static string Pick(int x) => \"int\";").GetOutputAsync("App"));
    }

    [Fact]
    public async Task 参照先のインターフェイスに実装の必要なメンバーが増えたことに気付く()
    {
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(new Square().Name); class Square : Lib.IPolygon { public string Name => \"square\"; }")
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", "namespace Lib; public interface IShape { } public interface IPolygon : IShape { }");
        Assert.Equal("square", await _directory.GetOutputAsync("App"));

        // 増えたメンバーの名前も、それを宣言したインターフェイスの名前も、参照元には書かれていない
        RunResult failed = await _directory.Replace("Lib/Api.cs", "IShape { }", "IShape { int Sides { get; } }").RunAsync("App");
        Assert.Equal((1, ""), (failed.ExitCode, failed.Output));
        Assert.Contains("error CS0535:", failed.Error);

        Assert.Equal("square", await _directory.Replace("Lib/Api.cs", "int Sides { get; }", "int Sides => 4;").GetOutputAsync("App"));
    }

    [Fact]
    public async Task ファイルの追加と削除に気付く()
    {
        _directory
            .WriteApp("App.csproj")
            .Write("Program.cs", """Console.WriteLine(string.Join(",", typeof(Program).Assembly.GetTypes().Where(x => x.Name.StartsWith("T")).Select(x => x.Name).Order()));""")
            .Write("T1.cs", "class T1;");
        Assert.Equal("T1", await _directory.GetOutputAsync());

        Assert.Equal("T1,T2", await _directory.Write("Sub/T2.cs", "class T2;").GetOutputAsync());
        Assert.Equal("T2", await _directory.Delete("T1.cs").GetOutputAsync());
    }

    [Fact]
    public async Task ソースの増減はMSBuildを動かさずに反映する()
    {
        _directory
            .WriteApp("App.csproj", properties: "<RootNamespace>App</RootNamespace>", items: """<Compile Remove="Old/Unused.cs" />""")
            .Write("Old/Unused.cs", "this is not C#")
            .Write("Program.cs", "Console.WriteLine(new Counter().Next());")
            .Write("Counter.cs", "class Counter { int _count; public int Next() => ++_count; }")
            .Write("Other.cs", "static class Other { public static int A() => 1; public static int B() => 2; }");
        Assert.Equal("1", await _directory.GetOutputAsync());

        // 使う側のメソッドと、追加したファイルだけを変換する。Other.cs には触らない
        RunResult added = await _directory
            .Write("Sub/Extensions.cs", "static class Extensions { public static int Twice(this int x) => x * 2; }")
            .Replace("Program.cs", "Next()", "Next().Twice()").RunAsync("-v");
        Assert.Equal(("2", true), (added.Output, added.Error.Contains("2 methods converted")));
        Assert.DoesNotContain("(MSBuild)", added.Error);

        // 追加しただけでも、ほかのファイルの意味が変わることがある
        RunResult shadowed = await _directory.Write("Shadow.cs", "namespace App; static class Shadow { extension(Counter x) { } }").Write("Usings.cs", "global using System.Text;").RunAsync("-v");
        Assert.Equal("2", shadowed.Output);
        Assert.DoesNotContain("(MSBuild)", shadowed.Error);

        RunResult removed = await _directory.Delete("Sub/Extensions.cs").RunAsync("-v");
        Assert.Equal(1, removed.ExitCode);
        Assert.Contains("Program.cs(1,40): error CS1061", removed.Error);
        RunResult restored = await _directory.Replace("Program.cs", ".Twice()", "").Delete("Other.cs").RunAsync("-v");
        Assert.Equal("1", restored.Output);
        Assert.DoesNotContain("(MSBuild)", restored.Error);
    }

    [Fact]
    public async Task 独自の規則で取り込むソースの増減はMSBuildに任せる()
    {
        _directory
            .WriteApp("App.csproj", items: """<Compile Remove="**/*.Skip.cs" />""")
            .Write("Program.cs", "Console.WriteLine(1);");
        Assert.Equal("1", await _directory.GetOutputAsync());

        RunResult added = await _directory.Write("Broken.Skip.cs", "this is not C#").RunAsync("-v");
        Assert.Equal("1", added.Output);
        Assert.Contains("(MSBuild)", added.Error);
    }

    [Fact]
    public async Task プロジェクト設定の変更に気付く()
    {
        _directory
            .WriteApp("App/App.csproj")
            .Write("App/Program.cs", """
                #if FROM_PROPS
                Console.Write("props ");
                #endif
                #if FROM_IMPORT
                Console.Write("import ");
                #endif
                Console.WriteLine("end");
                """);
        Assert.Equal("end", await _directory.GetOutputAsync("App"));

        // それまで存在しなかったファイルが置かれた場合
        _directory.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup><DefineConstants>$(DefineConstants);FROM_PROPS</DefineConstants></PropertyGroup>
              <Import Project="custom.props" Condition="Exists('$(MSBuildThisFileDirectory)custom.props')" />
            </Project>
            """).Write("custom.props", "<Project />");
        Assert.Equal("props end", await _directory.GetOutputAsync("App"));

        // 間接的に読み込まれたファイルが変わった場合
        _directory.Write("custom.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);FROM_IMPORT</DefineConstants></PropertyGroup></Project>");
        Assert.Equal("props import end", await _directory.GetOutputAsync("App"));
    }

    [Fact]
    public async Task コード以外のファイルの変更に気付く()
    {
        _directory
            .WriteApp("App.csproj", """<EmbeddedResource Include="embedded.txt" /><None Include="content.txt" CopyToOutputDirectory="Always" />""")
            .Write("embedded.txt", "e1").Write("content.txt", "c1")
            .Write("Program.cs", """
                using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("App.embedded.txt")!);
                Console.WriteLine($"{reader.ReadToEnd()} {File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "content.txt"))}");
                """);

        Assert.Equal("e1 c1", await _directory.GetOutputAsync());
        Assert.Equal("e2 c1", await _directory.Write("embedded.txt", "e2").GetOutputAsync());
        Assert.Equal("e2 c2", await _directory.Write("content.txt", "c2").GetOutputAsync());
    }

    [Fact]
    public async Task コンパイルエラーでは起動せず直せば動く()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", "Console.WriteLine(\"started\");\nint x = \"text\";");

        RunResult failed = await _directory.RunAsync();
        Assert.Equal((1, ""), (failed.ExitCode, failed.Output));
        Assert.StartsWith("Program.cs(2,9): error CS0029:", failed.Error);

        Assert.Equal("started", await _directory.Replace("Program.cs", "\"text\"", "1").GetOutputAsync());
    }

    [Fact]
    public async Task 参照先のエラーを直せば参照元も含めて動く()
    {
        _directory
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Lib/Lib.csproj" />""")
            .Write("App/Program.cs", "Console.WriteLine(Lib.Api.Get());")
            .WriteLibrary("Lib/Lib.csproj")
            .Write("Lib/Api.cs", "namespace Lib; public static class Api { public static int Get() => 1; }");
        Assert.Equal("1", await _directory.GetOutputAsync("App"));

        // 公開 API を変えたうえでメソッド本体にエラーがある状態。参照元のエラーは表示しない
        RunResult failed = await _directory.Replace("Lib/Api.cs", "int Get() => 1", "string Get() => 2").RunAsync("App");
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("Lib/Api.cs(1,72): error CS0029:", string.Join(' ', failed.Error.Replace('\\', '/').Split(' ').Take(3)));

        Assert.Equal("two", await _directory.Replace("Lib/Api.cs", "=> 2", "=> \"two\"").GetOutputAsync("App"));
    }

    [Fact]
    public async Task 確認だけならライブラリにも使える()
    {
        _directory.WriteLibrary("Lib.csproj").Write("A.cs", "class A { int x = 1; }");
        RunResult succeeded = await _directory.RunAsync("check");
        Assert.Equal((0, ""), (succeeded.ExitCode, succeeded.Output));
        Assert.StartsWith("cslive: No errors (", succeeded.Error);

        RunResult failed = await _directory.Replace("A.cs", "= 1", "= \"\"").RunAsync("check");
        Assert.Equal(1, failed.ExitCode);
        Assert.StartsWith("A.cs(1,19): error CS0029:", failed.Error);
        Assert.EndsWith("\ncslive: 1 error", failed.Error);
    }

    [Fact]
    public async Task 警告では止まらない()
    {
        _directory
            .WriteApp("App.csproj", properties: "<TreatWarningsAsErrors>true</TreatWarningsAsErrors><WarningsAsErrors>nullable</WarningsAsErrors>")
            .Write(".editorconfig", "[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n")
            .Write("Program.cs", "string s = null; int unused; Console.WriteLine(s ?? \"ok\");");

        Assert.Equal("ok", await _directory.GetOutputAsync());
    }

    [Fact]
    public async Task 複数のプロジェクトで共有するジェネレーターの変更を反映する()
    {
        const string Generator = """<ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />""";
        _directory
            .Write("Gen/Gen.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup>
                  <ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.11.0" PrivateAssets="all" /></ItemGroup>
                </Project>
                """)
            .Write("Gen/Generator.cs", """
                using Microsoft.CodeAnalysis;
                [Generator]
                public class Generator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                        => context.RegisterSourceOutput(context.CompilationProvider.Select((x, _) => x.AssemblyName), (x, name)
                            => x.AddSource("G.g.cs", $"namespace {name}; public static class G {{ public static string V => \"{name}-1\"; public static string Culture => \"{new System.Globalization.CultureInfo("de-DE").Parent.Name}\"; }}"));
                }
                """)
            .WriteApp(
                "App/SharedGenerator.csproj",
                Generator + string.Concat(Enumerable.Range(1, 6).Select(i => $"""<ProjectReference Include="../Lib{i}/Lib{i}.csproj" />""")),
                "<AssemblyName>App</AssemblyName>")
            .Write("App/Program.cs", $"""Console.WriteLine(string.Join(",", [App.G.V, {string.Join(", ", Enumerable.Range(1, 6).Select(i => $"Lib{i}.G.V"))}]) + App.G.Culture);""");
        for (int i = 1; i <= 6; i++)
        {
            _directory.WriteLibrary($"Lib{i}/Lib{i}.csproj", Generator);
        }

        Assert.Equal("App-1,Lib1-1,Lib2-1,Lib3-1,Lib4-1,Lib5-1,Lib6-1de", await _directory.GetOutputAsync("App"));
        Assert.Equal("App-2,Lib1-2,Lib2-2,Lib3-2,Lib4-2,Lib5-2,Lib6-2de",
            await _directory.Replace("Gen/Generator.cs", "{name}-1", "{name}-2").GetOutputAsync("App"));

        // 古い版は残さない
        Assert.Single(Directory.GetDirectories(Path.Combine(Directory.GetDirectories(fixture.Workspaces, "SharedGenerator-*").Single(), "generators")));
    }

    /// <summary>partial クラスの静的フィールドは、利用者のファイル、生成されたファイルの順に初期化される。</summary>
    [Fact]
    public async Task 生成されたコードの静的フィールドを後から初期化する()
    {
        _directory
            .Write("Gen/Gen.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup>
                  <ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.11.0" PrivateAssets="all" /></ItemGroup>
                </Project>
                """)
            .Write("Gen/Generator.cs", """
                using Microsoft.CodeAnalysis;
                [Generator]
                public class Generator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                        => context.RegisterSourceOutput(context.CompilationProvider, (x, _)
                            => x.AddSource("G.g.cs", "static partial class Names { private static readonly string s_generated = \"<\" + s_second + \">\"; public static string Get() => s_generated; }"));
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />""")
            .Write("App/A.cs", "static partial class Names { private static readonly string s_first = string.Concat(\"a\", \"b\"); }")
            .Write("App/B.cs", "static partial class Names { private static readonly string s_second = s_first + \"c\"; }")
            .Write("App/Program.cs", "Console.WriteLine(Names.Get());");

        Assert.Equal("<abc>", await _directory.GetOutputAsync("App"));
    }

    /// <summary>ジェネレーターのテストでは、ジェネレーターとして動かしながら、その中のクラスを直接呼び出すことがある。</summary>
    [Fact]
    public async Task ジェネレーターを普通の参照としても使える()
    {
        _directory
            .Write("Gen/Gen.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup>
                  <ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.11.0" PrivateAssets="all" /></ItemGroup>
                </Project>
                """)
            .Write("Gen/Generator.cs", """
                using Microsoft.CodeAnalysis;
                public static class Template { public static string Create(string name) => $"static class {name} {{ public const int Value = 1; }}"; }
                [Generator]
                public class Generator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                        => context.RegisterSourceOutput(context.CompilationProvider, (x, _) => x.AddSource("G.g.cs", Template.Create("Generated")));
                }
                """)
            .WriteApp("App/App.csproj", """<ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="true" />""")
            .Write("App/Program.cs", """Console.WriteLine($"{Generated.Value} {Template.Create("X").Length}");""");
        Assert.Equal("1 46", await _directory.GetOutputAsync("App"));

        // 異常終了したときは、続くエラーの原因として知らせる
        RunResult crashed = await _directory.Replace("Gen/Generator.cs", "Template.Create(\"Generated\")", "new System.Func<string>(() => throw new System.Exception(\"boom\"))()").RunAsync("App");
        Assert.Equal(1, crashed.ExitCode);
        Assert.Matches("^App: error CS8785: .*boom.*\nApp/Program.cs.* error CS0103: .*\ncslive: 2 errors$", crashed.Error.Replace('\\', '/'));
    }

    /// <param name="output">生成するコードに含める値。</param>
    /// <param name="skips">2 回目以降の本体の編集では、ジェネレーターを動かさずに済むか。</param>
    [Theory]
    [InlineData("""x.SyntaxTrees.Sum(y => y.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Count())""", "2 2 2 3", true)]
    [InlineData("""x.SyntaxTrees.Sum(y => y.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Count(z => z.Expression.ToString() == "Mark"))""", "1 2 3 3", false)]
    [InlineData("""x.SyntaxTrees.Where(y => y.FilePath.EndsWith("Body.cs")).Sum(y => y.GetText().ToString().Split(new[] { "Mark(" }, System.StringSplitOptions.None).Length - 2)""", "1 2 3 3", false)]
    public async Task ジェネレーターは本体を調べないものだけを省く(string output, string expected, bool skips)
    {
        string log = Path.Combine(_directory.Path, "log.txt");
        _directory
            .Write("Gen/Gen.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup>
                  <ItemGroup><PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.11.0" PrivateAssets="all" /></ItemGroup>
                </Project>
                """)
            .Write("Gen/Generator.cs", $$$""""
                using System.Linq;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.CSharp.Syntax;
                [Generator]
                public class Generator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                        => context.RegisterSourceOutput(context.CompilationProvider, (context, x) =>
                        {
                            System.IO.File.AppendAllText(@"{{{log}}}", "x");
                            context.AddSource("G.g.cs", $"static class G {{ public static int Value => {{{{output}}}}; }}");
                        });
                }
                """")
            .Write("App/note.txt", "")
            .WriteApp("App/App.csproj", """
                <ProjectReference Include="../Gen/Gen.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
                <AdditionalFiles Include="note.txt" /><AdditionalFiles Include="note.txt" />
                """)
            .Write("App/Program.cs", "System.Console.Write(G.Value); Body.Run();")
            .Write("App/Body.cs", "static class Body { static void Mark(int x) { } public static void Run() { Mark(1); } }");

        // 本体の編集を 2 回、宣言の追加を 1 回行う
        List<string> outputs = [await _directory.GetOutputAsync("App")];
        outputs.Add(await _directory.Replace("App/Body.cs", "Mark(1);", "Mark(1); Mark(2);").GetOutputAsync("App"));
        int before = File.ReadAllText(log).Length;
        outputs.Add(await _directory.Replace("App/Body.cs", "Mark(2);", "\nMark(2); Mark(3);").GetOutputAsync("App"));
        Assert.Equal(skips, File.ReadAllText(log).Length == before);
        outputs.Add(await _directory.Replace("App/Body.cs", "static void Mark", "static void Added() { } static void Mark").GetOutputAsync("App"));

        Assert.Equal(expected, string.Join(' ', outputs));
    }

    [Fact]
    public async Task パスで参照しているDLLの差し替えに気付く()
    {
        _directory
            .WriteApp("Producer/Producer.csproj", properties: "<AssemblyName>External</AssemblyName>")
            .Write("Producer/Api.cs", "public static class External { public const string Value = \"v1\"; } class P { static void Main() => System.Console.WriteLine(typeof(P).Assembly.Location); }")
            .WriteApp("App/App.csproj", """<Reference Include="External"><HintPath>../lib/External.dll</HintPath></Reference>""")
            .Write("App/Program.cs", "Console.WriteLine(External.Value);");

        async Task PublishAsync()
        {
            string built = await _directory.GetOutputAsync("Producer");
            Directory.CreateDirectory(Path.Combine(_directory.Path, "lib"));
            File.Copy(built, Path.Combine(_directory.Path, "lib", "External.dll"), overwrite: true);
        }

        await PublishAsync();
        Assert.Equal("v1", await _directory.GetOutputAsync("App"));

        _directory.Replace("Producer/Api.cs", "v1", "v2");
        await PublishAsync();
        Assert.Equal("v2", await _directory.GetOutputAsync("App"));
    }

    [Fact]
    public async Task 同時に実行しても壊れない()
    {
        _directory.WriteApp("App.csproj").Write("Program.cs", "Console.WriteLine(args[0]);");

        string[] outputs = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => _directory.GetOutputAsync(".", i.ToString())));

        Assert.Equal(["0", "1", "2", "3", "4", "5"], outputs);
    }
}
