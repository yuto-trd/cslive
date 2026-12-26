using System.Diagnostics;
using System.Text;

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
        await output.WaitForAsync("the running app keeps running");
        _directory.Replace("Program.cs", "Tread", "Thread").Replace("Program.cs", "v2", "v3");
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

    private sealed class OutputWaiter
    {
        private readonly StringBuilder _output = new();

        public OutputWaiter(Process process)
        {
            process.OutputDataReceived += (_, e) => Append(e.Data);
            process.ErrorDataReceived += (_, e) => Append(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        /// <summary>指定した文字列を含む行が出るまで待ち、その行を返す。</summary>
        public async Task<string> WaitForAsync(string text)
        {
            long started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(60))
            {
                string output;
                lock (_output)
                {
                    output = _output.ToString();
                }

                if (output.Split('\n').FirstOrDefault(x => x.Contains(text)) is { } line)
                {
                    return line;
                }

                await Task.Delay(20);
            }

            Assert.Fail($"'{text}' が出力されませんでした:\n{_output}");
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
}
