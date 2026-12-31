using System.Diagnostics;

namespace Cslive.Tests;

/// <summary>コンパイルの前後に独自の処理を挟むフレームワーク。</summary>
public sealed class FrameworkTests(CsliveFixture fixture)
{
    private readonly TestDirectory _directory = fixture.CreateDirectory();

    [Fact]
    public async Task Razorと静的ファイルを配信する()
    {
        _directory
            .Write("Web.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
                </Project>
                """)
            .Write("Program.cs", """
                using Microsoft.AspNetCore.DataProtection;
                var builder = WebApplication.CreateBuilder(args);
                builder.Services.AddRazorPages();
                builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
                var app = builder.Build();
                app.MapStaticAssets();
                app.MapRazorPages().WithStaticAssets();
                app.Run();
                """)
            .Write("Pages/Index.cshtml", "@page\n<h1>@(1 + 2)</h1>")
            .Write("wwwroot/site.css", "body { color: red }");

        using Process process = _directory.Start("-e", "ASPNETCORE_URLS=http://127.0.0.1:0", "-e", "ASPNETCORE_ENVIRONMENT=Development");
        try
        {
            string? url = null;
            while (url is null && await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(2)) is { } line)
            {
                int index = line.IndexOf("http://127.0.0.1:", StringComparison.Ordinal);
                url = index < 0 ? null : line[index..].Trim();
            }

            if (url is null)
            {
                Assert.Fail(await process.StandardError.ReadToEndAsync());
            }

            using var client = new HttpClient { BaseAddress = new Uri(url) };
            Assert.Contains("<h1>3</h1>", await client.GetStringAsync("/"));
            Assert.Equal("body { color: red }", await client.GetStringAsync("/site.css"));
        }
        finally
        {
            process.Kill();
        }
    }

    [Fact]
    public async Task AvaloniaのXAMLを組み込む()
    {
        const string Namespaces = "xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";
        const string Package = """<PackageReference Include="Avalonia" Version="12.2.2" />""";
        _directory
            .WriteLibrary("Lib/Lib.csproj", Package)
            .Write("Lib/Theme.axaml", $"""<Styles {Namespaces}><Style Selector="TextBlock"><Setter Property="FontSize" Value="21" /></Style></Styles>""")
            .WriteApp("App/App.csproj", Package + """
                <PackageReference Include="Avalonia.Headless" Version="12.2.2" />
                <ProjectReference Include="../Lib/Lib.csproj" />
                """)
            .Write("App/App.axaml", $"""
                <Application {Namespaces} x:Class="App.App">
                  <Application.Styles><StyleInclude Source="avares://Lib/Theme.axaml" /></Application.Styles>
                </Application>
                """)
            .Write("App/App.axaml.cs", "namespace App; public partial class App : Avalonia.Application { public override void Initialize() => Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this); }")
            .Write("App/View.axaml", $"""
                <UserControl {Namespaces} xmlns:app="using:App" x:Class="App.View" x:DataType="app:View">
                  <TextBlock x:Name="Block" Text="one" />
                </UserControl>
                """)
            .Write("App/View.axaml.cs", "namespace App; public partial class View : Avalonia.Controls.UserControl { public View() => InitializeComponent(); public string Describe() => $\"{Block.Text} {Block.FontSize}\"; }")
            .Write("App/Program.cs", """
                using Avalonia;
                using Avalonia.Headless;
                AppBuilder.Configure<App.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
                var view = new App.View();
                new Avalonia.Controls.Window { Content = view }.Show();
                Console.WriteLine(view.Describe());
                """);

        Assert.Equal("one 21", await _directory.GetOutputAsync("App"));
        Assert.Equal("two 21", await _directory.Replace("App/View.axaml", "\"one\"", "\"two\"").GetOutputAsync("App"));

        // 参照先の XAML だけが変わったとき、参照元は再コンパイルしない
        RunResult theme = await _directory.Replace("Lib/Theme.axaml", "21", "34").RunAsync("-v", "App");
        Assert.Equal(("two 34", "1/2"), (theme.Output, theme.Compiled));

        RunResult invalid = await _directory.Replace("App/View.axaml", "Text=\"two\"", "Text=\"{CompiledBinding Missing}\"").RunAsync("App");
        Assert.Equal(1, invalid.ExitCode);
        Assert.Matches(@"App/View\.axaml\(2,\d+\): error AVLN2000: ", invalid.Error.Replace('\\', '/'));
    }

    /// <summary>テストを動かすプロセスの中ではできない確認を、同じプロジェクトの Main に書くことがある。</summary>
    [Fact]
    public async Task 自分のMainを持つテストのプロジェクトをアプリとしても起動できる()
    {
        const string Packages = """
            <PackageReference Include="NUnit" Version="4.6.1" />
            <PackageReference Include="NUnit3TestAdapter" Version="6.4.0" />
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
            """;
        _directory
            .WriteApp("Checks/Checks.csproj", Packages, "<StartupObject>Checks.Program</StartupObject>")
            .Write("Checks/Program.cs", """
                namespace Checks;

                internal static class Program
                {
                    private static int Main(string[] args)
                    {
                        Console.WriteLine($"started with {string.Join('|', args)}");
                        return 3;
                    }
                }
                """)
            .Write("Checks/MathTests.cs", """
                using NUnit.Framework;

                public class MathTests
                {
                    [Test]
                    public void Adds() => Assert.That(1 + 1, Is.EqualTo(2));
                }
                """);

        RunResult result = await _directory.RunAsync("Checks", "--flag", "a b");
        Assert.Equal((3, "started with --flag|a b"), (result.ExitCode, result.Output));
        Assert.Contains("Passed:     1", await _directory.GetOutputAsync("test", "Checks"));

        // 指定がなければ、何もしない Main が動くだけになる
        _directory.WriteApp("Checks/Checks.csproj", Packages).Delete("Checks/Program.cs");
        Assert.Contains("Use `cslive test` instead.", (await _directory.RunAsync("Checks")).Error);
    }

    /// <summary>標準のソースジェネレーターが、参照先のプロジェクトの XML ドキュメントを読む。</summary>
    [Fact]
    public async Task OpenAPIに参照先のドキュメントを載せる()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj", properties: "<GenerateDocumentationFile>true</GenerateDocumentationFile>")
            .Write("Lib/Item.cs", """
                namespace Lib;

                /// <summary>First</summary>
                public record Item(string Name);
                """)
            .Write("Web/Web.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.AspNetCore.OpenApi" Version="10.0.0" />
                    <ProjectReference Include="../Lib/Lib.csproj" />
                  </ItemGroup>
                </Project>
                """)
            .Write("Web/Program.cs", """
                using System.Text.Json.Nodes;

                WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddOpenApi();
                await using WebApplication app = builder.Build();
                app.MapOpenApi();
                app.MapPost("/", (Lib.Item item) => item.Name);
                await app.StartAsync();
                string json = await new HttpClient().GetStringAsync(app.Urls.First() + "/openapi/v1.json");
                Console.WriteLine(JsonNode.Parse(json)!["components"]!["schemas"]!["Item"]!["description"]);
                """);

        Assert.Equal("First", await _directory.GetOutputAsync("Web", "--environment", "Development"));
        _directory.Replace("Lib/Item.cs", "First", "Second");
        Assert.Equal("Second", await _directory.GetOutputAsync("Web", "--environment", "Development"));
    }

    /// <summary>WebApplicationFactory は、参照先のプロジェクトの場所を、解析中に作られる一覧から探す。</summary>
    [Fact]
    public async Task ASPNETCoreのアプリを組み込んでテストする()
    {
        _directory
            .Write("Web/Web.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Version>1.2.3</Version></PropertyGroup>
                </Project>
                """)
            .Write("Web/Program.cs", """
                var app = WebApplication.CreateBuilder(args).Build();
                app.MapGet("/", (IWebHostEnvironment environment) => Path.GetFileName(environment.ContentRootPath));
                app.Run();
                public partial class Program;
                """)
            .WriteLibrary("WebTests/WebTests.csproj", """
                <PackageReference Include="NUnit" Version="4.6.1" />
                <PackageReference Include="NUnit3TestAdapter" Version="6.4.0" />
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" />
                <ProjectReference Include="../Web/Web.csproj" />
                """)
            .Write("WebTests/RootTests.cs", """
                using Microsoft.AspNetCore.Mvc.Testing;
                using NUnit.Framework;
                public class RootTests
                {
                    [Test]
                    public async Task FindsContentRoot()
                    {
                        using var factory = new WebApplicationFactory<Program>();
                        Assert.That(await factory.CreateClient().GetStringAsync("/"), Is.EqualTo("Web"));
                    }
                }
                """);

        Assert.Contains("Passed:     1", await _directory.GetOutputAsync("test", "WebTests"));
    }

    [Fact]
    public async Task DotnetTest形式のテストを実行する()
    {
        _directory
            .WriteLibrary("Lib/Lib.csproj").Write("Lib/Api.cs", "namespace Lib; public static class Api { public static int Add(int a, int b) => a + b; }")
            .WriteLibrary("Tests/Tests.csproj", """
                <PackageReference Include="NUnit" Version="4.6.1" />
                <PackageReference Include="NUnit3TestAdapter" Version="6.4.0" />
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                <ProjectReference Include="../Lib/Lib.csproj" />
                """)
            .Write("Tests/ApiTests.cs", """
                using NUnit.Framework;
                public class ApiTests
                {
                    [TestCase(1, 2, 3)]
                    [TestCase(2, 2, 4)]
                    public async Task Adds(int a, int b, int expected)
                    {
                        await Task.Yield();
                        Assert.That(Lib.Api.Add(a, b), Is.EqualTo(expected));
                    }

                    [Test]
                    public void Fails()
                        => Assert.That(Lib.Api.Add(1, 1), Is.EqualTo(3));
                }
                """);

        RunResult failed = await _directory.RunAsync("test", "Tests");
        Assert.Equal(1, failed.ExitCode);
        Assert.Contains("Failed:     1, Passed:     2", failed.Output);
        Assert.Contains("ApiTests.cs:line 14", failed.Output);

        // エスケープされた + を読めない、古い xUnit のアダプターがある
        string workspace = Assert.Single(Directory.GetDirectories(fixture.Workspaces, "Tests-*"));
        Assert.DoesNotContain("\\u002B", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(workspace, "app"), "Tests.deps.json", SearchOption.AllDirectories))));
        Assert.Contains("Passed:     2, Skipped:     0, Total:     2", await _directory.GetOutputAsync("test", "Tests", "--filter", "Adds"));

        // 監視している間は、保存のたびにすべてのテストを実行し直す
        using (Process watch = _directory.Start("watch", "test", "Tests"))
        {
            var output = new OutputWaiter(watch);
            await output.WaitForAsync("Failed:     1, Passed:     2");
            await output.WaitForAsync("The tests failed with exit code 1");
            _directory.Replace("Tests/ApiTests.cs", "EqualTo(3)", "EqualTo(2)");
            await output.WaitForAsync("Failed:     0, Passed:     3");
            await output.WaitForAsync("The tests passed");
            watch.Kill(entireProcessTree: true);
        }

        Assert.Contains("Use `cslive test` instead.", (await _directory.RunAsync("Tests")).Error);
        Assert.Contains("Lib.csproj is not a test project.", (await _directory.RunAsync("test", "Lib")).Error);
    }

    /// <summary>xUnit v3 のランナーは `--filter` を受け付けないので、`dotnet test` のアダプターがあれば、そちらで実行する。</summary>
    [Fact]
    public async Task xUnitV3のテストもfilterで絞り込める()
    {
        const string Runner = """<PackageReference Include="xunit.v3" Version="3.2.2" />""";
        _directory
            .WriteApp("FilteredTests/FilteredTests.csproj", Runner + """
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                """)
            .WriteApp("PlainTests/PlainTests.csproj", Runner)
            .Write("FilteredTests/SampleTests.cs", """
                using Xunit;
                public class ParserTests { [Fact] public void Parses() { } }
                public class OtherTests { [Fact] public void Works() { } }
                """)
            .Write("PlainTests/SampleTests.cs", "public class ParserTests { [Xunit.Fact] public void Parses() { } }");

        Assert.Contains("Passed:     1, Skipped:     0, Total:     1", await _directory.GetOutputAsync("test", "FilteredTests", "--filter", "FullyQualifiedName~Parses"));
        Assert.Contains("Total: 1, Errors: 0, Failed: 0", await _directory.GetOutputAsync("test", "FilteredTests", "-method", "*Parses"));
        Assert.Contains("Total: 2, Errors: 0, Failed: 0", await _directory.GetOutputAsync("test", "FilteredTests"));

        RunResult result = await _directory.RunAsync("test", "PlainTests", "--filter", "FullyQualifiedName~Parses");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Use its own options, such as -method", result.Error);
    }

    [Fact]
    public async Task WPFのXAMLとリソースの編集を反映する()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WPF は Windows でしか動かない");
        _directory
            .Write("App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF>
                    <EnableDefaultItems>false</EnableDefaultItems>
                  </PropertyGroup>
                  <ItemGroup>
                    <Resource Include="note.txt" /><Page Include="View.xaml" /><Compile Include="View.xaml.cs;Program.cs" />
                    <ProjectReference Include="Lib/Lib.csproj" />
                  </ItemGroup>
                </Project>
                """)
            .Write("Lib/Lib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup>
                </Project>
                """)
            .Write("Lib/Shared.cs", """
                namespace Lib;
                public class Shared : System.Windows.Controls.StackPanel { public int Size { get; set; } public static string Text() => "l1"; }
                """)
            .Write("note.txt", "n1")
            .Write("View.xaml", """
                <UserControl x:Class="Demo.View" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" xmlns:local="clr-namespace:Demo"
                             xmlns:lib="clr-namespace:Lib;assembly=Lib">
                  <lib:Shared Size="3"><local:Badge x:Name="Badge" Label="x1" /></lib:Shared>
                </UserControl>
                """)
            .Write("View.xaml.cs", """
                namespace Demo;
                public class Badge : System.Windows.Controls.TextBlock { public string Label { get; set; } }
                public partial class View : System.Windows.Controls.UserControl
                {
                    public View() => InitializeComponent();
                    public string Describe() => "c1 " + Badge.Label + ((Lib.Shared)Content).Size + Lib.Shared.Text();
                }
                """)
            .Write("Program.cs", """
                using System;
                using System.IO;
                static class Program
                {
                    [STAThread]
                    static void Main()
                    {
                        using var note = new StreamReader(System.Windows.Application.GetResourceStream(new Uri("/App;component/note.txt", UriKind.Relative)).Stream);
                        Console.WriteLine(new Demo.View().Describe() + " " + note.ReadToEnd());
                    }
                }
                """);

        Assert.Equal("c1 x13l1 n1", await _directory.GetOutputAsync());
        Assert.Equal("c1 x23l1 n1", await _directory.Replace("View.xaml", "x1", "x2").GetOutputAsync());
        Assert.Equal("c2 x23l1 n1", await _directory.Replace("View.xaml.cs", "c1", "c2").GetOutputAsync());
        Assert.Equal("c2 x23l2 n1", await _directory.Replace("Lib/Shared.cs", "l1", "l2").GetOutputAsync());
        Assert.Equal("c2 x23l2 n2", await _directory.Replace("note.txt", "n1", "n2").GetOutputAsync());
        Assert.Empty(Directory.GetFiles(_directory.Path, "*wpftmp*"));
    }
}
