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
}
