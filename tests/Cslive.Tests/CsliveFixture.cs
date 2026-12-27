using System.Diagnostics;
using System.Text;
using System.Reflection;
using Xunit.Sdk;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(Cslive.Tests.CsliveFixture))]
[assembly: Parallelization(Mode = ParallelMode.All)]

namespace Cslive.Tests;

public sealed record RunResult(int ExitCode, string Output, string Error)
{
    /// <summary>`--verbose` の出力から、再コンパイルされたプロジェクト数を取り出す。</summary>
    public string Compiled => Error.Contains("(no changes)") ? "no changes" : System.Text.RegularExpressions.Regex.Match(Error, @"(\d+/\d+) projects").Groups[1].Value;
}

/// <summary>利用者のキャッシュに触らないよう、専用の場所で cslive を動かす。</summary>
public sealed class CsliveFixture : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cslive-tests-").FullName;
    private int _projectCount;

    /// <summary>.csproj に書いた、テストに必要なファイルの場所。</summary>
    public static string GetMetadata(string key)
        => typeof(CsliveFixture).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == key).Value!;

    public string Workspaces => Path.Combine(_root, "home", "workspaces");

    public TestDirectory CreateDirectory()
        => new(this, Path.Combine(_root, "src", $"p{Interlocked.Increment(ref _projectCount)}"));

    public ProcessStartInfo CreateStartInfo(string workingDirectory, params IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet", ["exec", GetMetadata("CslivePath"), .. arguments])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment["CSLIVE_HOME"] = Path.Combine(_root, "home");
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        return startInfo;
    }

    public void Dispose()
    {
        // Git が保存したファイルは読み取り専用で、Windows ではそのままだと消せない
        foreach (FileInfo file in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories).Where(x => x.IsReadOnly))
        {
            file.IsReadOnly = false;
        }

        Directory.Delete(_root, recursive: true);
    }
}

/// <summary>1 つのテストで使うソースツリー。</summary>
public sealed class TestDirectory(CsliveFixture fixture, string path)
{
    public string Path => path;

    public TestDirectory Write(string relativePath, string content)
    {
        string file = System.IO.Path.Combine(path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return this;
    }

    public TestDirectory Replace(string relativePath, string oldText, string newText)
    {
        string file = System.IO.Path.Combine(path, relativePath);
        string content = File.ReadAllText(file);
        Assert.Contains(oldText, content);
        File.WriteAllText(file, content.Replace(oldText, newText));
        return this;
    }

    public TestDirectory Delete(string relativePath)
    {
        File.Delete(System.IO.Path.Combine(path, relativePath));
        return this;
    }

    /// <summary>コンソールアプリの .csproj を書く。</summary>
    public TestDirectory WriteApp(string relativePath, string items = "", string properties = "")
        => Write(relativePath, Project($"<OutputType>Exe</OutputType>{properties}", items));

    public TestDirectory WriteLibrary(string relativePath, string items = "", string properties = "")
        => Write(relativePath, Project(properties, items));

    public async Task<RunResult> RunAsync(params string[] arguments) => await RunAsync("", arguments);

    public Task<RunResult> RunAsync(string input, string[] arguments) => RunAsync(input, arguments, []);

    public async Task<RunResult> RunAsync(string input, string[] arguments, (string Name, string Value)[] environment)
    {
        ProcessStartInfo startInfo = fixture.CreateStartInfo(path, arguments);
        foreach ((string name, string value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        using Process process = Process.Start(startInfo)!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return new RunResult(process.ExitCode, Normalize(await output), Normalize(await error));

        static string Normalize(string text) => text.ReplaceLineEndings("\n").Trim();
    }

    /// <summary>正常終了することを確かめて、標準出力を返す。</summary>
    public async Task<string> GetOutputAsync(params string[] arguments)
    {
        RunResult result = await RunAsync(arguments);
        Assert.True(result.ExitCode == 0, $"終了コード {result.ExitCode}\n{result.Error}\n{result.Output}");
        return result.Output;
    }

    public Process Start(params string[] arguments) => Process.Start(fixture.CreateStartInfo(path, arguments))!;

    private static string Project(string properties, string items) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
            {properties}
          </PropertyGroup>
          <ItemGroup>{items}</ItemGroup>
        </Project>
        """;
}

/// <summary>動き続けているプロセスの出力を待つ。</summary>
internal sealed class OutputWaiter
{
    private readonly StringBuilder _output = new();

    public OutputWaiter(Process process)
    {
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public string Text
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    /// <summary>指定した文字列を含む行が出るまで待ち、その行を返す。</summary>
    public async Task<string> WaitForAsync(string text, string? exclude = null)
    {
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(60))
        {
            if (Text.Split('\n').FirstOrDefault(x => x.Contains(text) && (exclude is null || !x.Contains(exclude))) is { } line)
            {
                return line;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"'{text}' が出力されませんでした:\n{string.Join('\n', Text.Split('\n').TakeLast(100))}");
        return "";
    }

    private void Append(string? line)
    {
        lock (_output)
        {
            _output.Append(line).Append('\n');
        }
    }
}
