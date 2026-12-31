using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Cslive.Ir;
using Cslive.Preparation;
using Cslive.Running;

namespace Cslive.Cli;

/// <summary>準備が済んだアプリの起動。</summary>
internal static unsafe partial class AppProcess
{
    /// <summary>
    /// アプリを実行し、終了コードを返す。
    /// Unix では自分自身をアプリに置き換える。余分な親プロセスが残らず、Ctrl+C や端末の扱いもアプリを直接起動したのと同じになる。
    /// </summary>
    public static int Run(PreparedApp app, CliOptions options)
    {
        if (!OperatingSystem.IsWindows())
        {
            ReplaceCurrentProcess(app, options);
            // 成功すれば戻らない。失敗したときだけ、通常の子プロセスとして起動し直す
        }

        // 子プロセスにも Ctrl+C は届くので、こちらは終了を待つだけでよい
        Console.CancelKeyPress += static (_, e) => e.Cancel = true;
        using Process process = Start(app, options);
        using AppJob? job = AppJob.Attach(process);
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <param name="channel">実行中のアプリに編集を反映するための経路。使わなければ null。</param>
    public static Process Start(PreparedApp app, CliOptions options, LiveUpdateChannel? channel = null)
    {
        if (app.IsInterpreted)
        {
            AppStack.RaiseMainThreadLimit();
        }

        var startInfo = new ProcessStartInfo(app.Executable) { UseShellExecute = false };
        foreach (string argument in GetArguments(app, options))
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach ((string name, string value) in GetEnvironment(app, options))
        {
            startInfo.Environment[name] = value;
        }

        if (channel is not null)
        {
            startInfo.Environment[LiveUpdateProtocol.PipeVariable] = channel.Name;
        }

        if (app.WorkingDirectory.Length > 0)
        {
            startInfo.WorkingDirectory = app.WorkingDirectory;
        }

        return Process.Start(startInfo) ?? throw new CsliveException($"Could not start the app: {app.Executable}", $"起動できませんでした: {app.Executable}");
    }

    /// <summary>後始末の機会を与えてから終了させる。</summary>
    public static void Stop(Process process, TimeSpan gracePeriod)
    {
        if (process.HasExited)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            const int SigTerm = 15;
            _ = kill(process.Id, SigTerm);
            if (process.WaitForExit(gracePeriod))
            {
                return;
            }
        }

        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
        catch (InvalidOperationException)
        {
            // 判定と終了処理の間に、自分で終了していた
        }
    }

    private static IEnumerable<string> GetArguments(PreparedApp app, CliOptions options)
        => app.HostArguments.Concat(options.AppArguments.Length > 0 ? options.AppArguments : app.DefaultArguments);

    private static IEnumerable<KeyValuePair<string, string>> GetEnvironment(PreparedApp app, CliOptions options)
        => app.Environment.Concat(options.Environment);

    private static void ReplaceCurrentProcess(PreparedApp app, CliOptions options)
    {
        if (app.IsInterpreted)
        {
            AppStack.RaiseMainThreadLimit();
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = (string?)entry.Value ?? "";
        }

        foreach ((string name, string value) in GetEnvironment(app, options))
        {
            environment[name] = value;
        }

        if (app.WorkingDirectory.Length > 0)
        {
            Directory.SetCurrentDirectory(app.WorkingDirectory);
        }

        Console.Out.Flush();
        Console.Error.Flush();

        // プロセスごと置き換わるか、失敗して直後に終了するかのどちらかなので、確保したメモリは解放しない
        byte** argv = ToNativeArray([app.Executable, .. GetArguments(app, options)]);
        byte** envp = ToNativeArray([.. environment.Select(static x => $"{x.Key}={x.Value}")]);
        WorkspaceUse.PassToApp();
        _ = execve(argv[0], argv, envp);
    }

    private static byte** ToNativeArray(string[] values)
    {
        byte** array = (byte**)NativeMemory.Alloc((nuint)(values.Length + 1), (nuint)sizeof(byte*));
        for (int i = 0; i < values.Length; i++)
        {
            array[i] = (byte*)Marshal.StringToCoTaskMemUTF8(values[i]);
        }

        array[values.Length] = null;
        return array;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int execve(byte* path, byte** argv, byte** envp);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);
}
