using Cslive.Cli;
using Cslive.Evaluation;
using Cslive.Running;

namespace Cslive.Tests;

public sealed class UnitTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("  a   b ", new[] { "a", "b" })]
    [InlineData("--name \"a b\" c", new[] { "--name", "a b", "c" })]
    [InlineData("a=\"b c\"d \"\"", new[] { "a=b cd", "" })]
    [InlineData("\\\"quoted\\\" C:\\dir\\file", new[] { "\"quoted\"", "C:\\dir\\file" })]
    public void コマンドライン文字列を引数に分割する(string commandLine, string[] expected)
        => Assert.Equal(expected, LaunchProfile.SplitArguments(commandLine));

    [Fact]
    public void 対象より後ろはすべてアプリの引数になる()
    {
        CliOptions options = CliOptions.Parse(["-c", "Release", "-p:A=1;2", "--property", "B=x=y", "app.cs", "-c", "--help"]);

        Assert.Equal((CliCommand.Run, "app.cs", "Release"), (options.Command, options.Target, options.Configuration));
        Assert.Equal(["A=1;2", "B=x=y"], options.Properties);
        Assert.Equal(["-c", "--help"], options.AppArguments);
    }

    [Fact]
    public void 区切り記号の前後で引数を分けられる()
    {
        Assert.Equal((null, "--x"), (CliOptions.Parse(["--", "--x"]).Target, CliOptions.Parse(["--", "--x"]).AppArguments[0]));
        Assert.Equal(["--x"], CliOptions.Parse(["app.cs", "--", "--x"]).AppArguments);
        Assert.Equal(["--x"], CliOptions.Parse(["--project", "App", "--", "--x"]).AppArguments);
        Assert.Throws<CsliveException>(() => CliOptions.Parse(["--unknown"]));
        Assert.Equal((CliCommand.Watch, true, "App"), CliOptions.Parse(["watch", "test", "App"]) is var x ? (x.Command, x.IsTest, x.Target) : default);
        Assert.Equal((CliCommand.Watch, false, "App"), CliOptions.Parse(["watch", "App", "test"]) is var y ? (y.Command, y.IsTest, y.Target) : default);
    }

    [Fact]
    public void 前の配置のリンクが残っていてもソースのフォルダーに書かない()
    {
        string directory = Directory.CreateTempSubdirectory("cslive-mirror-").FullName;
        try
        {
            string project = Path.Combine(directory, "repo", "src", "App");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(directory, "repo", "All.slnx"), "");
            Assert.EndsWith(Path.Combine("repo", "artifacts", "App"), Update(Path.Combine(directory, "repo", "artifacts", "App")));
            Assert.EndsWith(Path.Combine("repo", "src", "App", "bin"), Update(Path.Combine(project, "bin")));
            Assert.Empty(Directory.GetFileSystemEntries(project));

            string Update(string outputDirectory)
            {
                SourceMirror mirror = SourceMirror.Create(Path.Combine(directory, "app"), Path.Combine(project, "App.csproj"), outputDirectory)!;
                mirror.Update();
                Assert.True(Directory.Exists(mirror.AppDirectory));
                return mirror.AppDirectory;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>開発者モードを有効にしていない Windows では、管理者しかシンボリックリンクを作れない。</summary>
    [Fact]
    public void シンボリックリンクを作れなくてもソースのファイルが見える()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows だけの代わりの方法");
        string directory = Directory.CreateTempSubdirectory("cslive-mirror-").FullName;
        try
        {
            string project = Path.Combine(directory, "repo", "App");
            string workspace = Path.Combine(directory, "workspace");
            Directory.CreateDirectory(Path.Combine(project, "Data"));
            File.WriteAllText(Path.Combine(project, "Data", "a.txt"), "a");
            File.WriteAllText(Path.Combine(project, "top.txt"), "v1");
            File.WriteAllText(Path.Combine(project, "removed.txt"), "");
            string above = Update();
            Assert.Equal(("a", "v1", true), (Read("Data/a.txt"), Read("top.txt"), File.Exists(Path.Combine(above, "removed.txt"))));

            File.WriteAllText(Path.Combine(project, "top.txt"), "changed");
            File.Delete(Path.Combine(project, "removed.txt"));
            File.WriteAllText(Path.Combine(above, "own.txt"), "own");
            Update();
            Assert.Equal(("changed", "own", false), (Read("top.txt"), Read("own.txt"), File.Exists(Path.Combine(above, "removed.txt"))));

            Directory.Delete(workspace, recursive: true);
            Assert.True(File.Exists(Path.Combine(project, "Data", "a.txt")));

            string Read(string path) => File.ReadAllText(Path.Combine(above, path));

            string Update()
            {
                SourceMirror mirror = SourceMirror.Create(Path.Combine(workspace, "app"), Path.Combine(project, "App.csproj"), Path.Combine(project, "bin", "Debug"), usesSymbolicLinks: false)!;
                mirror.Update();
                return Path.GetFullPath(Path.Combine(mirror.AppDirectory, "..", ".."));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void checkでは対象より後ろもオプションになる()
    {
        CliOptions options = CliOptions.Parse(["check", "-v", "App", "-f", "net10.0", "-p:A=1"]);

        Assert.Equal((CliCommand.Check, "App", "net10.0", true), (options.Command, options.Target, options.Framework, options.Verbose));
        Assert.Equal(["A=1"], options.Properties);
        Assert.Empty(options.AppArguments);
        Assert.Equal(CliCommand.Help, CliOptions.Parse(["check", "App", "--help"]).Command);
        // 区切り記号の後ろは、起動するときのコマンドから書き換えただけのことがあるので、これまでどおり受け取る
        Assert.Equal(["--x"], CliOptions.Parse(["check", "App", "--", "--x"]).AppArguments);

        Assert.Throws<CsliveException>(() => CliOptions.Parse(["check", "App", "--unknown"]));
        Assert.Throws<CsliveException>(() => CliOptions.Parse(["check", "App", "Other"]));
        Assert.Throws<CsliveException>(() => CliOptions.Parse(["check", "App", "-f"]));
    }

    [Fact]
    public void ファイル一覧の要約は名前の増減にだけ反応する()
    {
        string directory = Directory.CreateTempSubdirectory("cslive-listing-").FullName;
        try
        {
            void Touch(string name)
            {
                string path = Path.Combine(directory, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, Guid.NewGuid().ToString());
            }

            Touch("a/x.cs");
            long before = DirectoryListing.GetHash(directory, recursive: true);

            Touch("a/x.cs");
            Touch("bin/out.cs");
            Touch("obj/out.cs");
            Touch(".git/index");
            Touch("a/x.cs~");
            Assert.Equal(before, DirectoryListing.GetHash(directory, recursive: true));

            // 同じ名前でも、フォルダーが違えば別のファイル
            Touch("b/x.cs");
            long added = DirectoryListing.GetHash(directory, recursive: true);
            Assert.NotEqual(before, added);
            File.Delete(Path.Combine(directory, "b/x.cs"));
            Assert.Equal(before, DirectoryListing.GetHash(directory, recursive: true));

            // プロジェクト直下ではない bin は、普通のソースフォルダーとして扱う
            Touch("a/bin/x.cs");
            Assert.NotEqual(before, DirectoryListing.GetHash(directory, recursive: true));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("/src/App/App.csproj(3,5): error MSB4025: broken [/src/App/App.csproj]", "App/App.csproj(3,5): error MSB4025: broken")]
    [InlineData("/src/App/App.csproj(3,5,3,9): error X1: a: b (c)", "App/App.csproj(3,5): error X1: a: b (c)")]
    [InlineData("/src/a (1)/App.csproj : error NU1102: missing", "a (1)/App.csproj: error NU1102: missing")]
    [InlineData("/other/x.targets(9): error Y2: z [/src/App/App.csproj]", "/other/x.targets(9): error Y2: z [/src/App/App.csproj]")]
    [InlineData("MSBUILD : error MSB1009: no project", "MSBUILD: error MSB1009: no project")]
    [InlineData("Determining projects to restore...", null)]
    public void MSBuildのエラーをコンパイルエラーと同じ書式にする(string line, string? expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix の絶対パスを使っている");
        Assert.Equal(expected, SourceError.Parse(line)?.Format("/src", isStyled: false, showsSource: true));
    }

    [Theory]
    [InlineData(2, 17, 4, "\n    int 値 = \"全角\" + \e[31;4mnone\e[0m; // 注")]
    [InlineData(2, 17, 100, "\n    int 値 = \"全角\" + \e[31;4mnone; // 注\e[0m")]
    [InlineData(2, 27, 0, "\n    int 値 = \"全角\" + none; // 注\e[31;4m \e[0m")]
    [InlineData(2, 0, 0, "\n    int 値 = \"全角\" + none; // 注")]
    [InlineData(1, 1, 1, "")]
    [InlineData(3, 1, 1, "")]
    [InlineData(4, 1, 1, "")]
    [InlineData(9, 1, 1, "")]
    public void 端末ではエラーのある行も見せる(int line, int column, int length, string expected)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"\n\tint 値 = \"全角\" + none; // 注\nvar escape = \"\e[2J\";\n{new string('x', 1000)}\n");
            var error = new SourceError(path, line, column, length, "CS1", "message");

            string text = error.Format(Path.GetDirectoryName(path)!, isStyled: true, showsSource: true);

            Assert.Equal($"\e[1m{Path.GetFileName(path)}({line}{(column > 0 ? $",{column}" : "")}):\e[0m \e[31merror CS1:\e[0m message{expected}", text);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
