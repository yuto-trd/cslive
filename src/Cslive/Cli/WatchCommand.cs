using System.Diagnostics;
using System.Runtime.InteropServices;
using Cslive.Preparation;

namespace Cslive.Cli;

/// <summary>ソースの変更を監視し、コンパイルが通ったらアプリを再起動する。</summary>
internal sealed class WatchCommand : IDisposable
{
    // エディターの保存は複数のイベントに分かれるので、落ち着くまで少し待つ
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan s_gracePeriod = TimeSpan.FromSeconds(3);

    private static readonly string[] s_ignoredDirectories = ["bin", "obj", "node_modules"];

    private readonly CliOptions _options;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly AutoResetEvent _changed = new(false);
    private readonly ManualResetEvent _interrupted = new(false);
    private Process? _process;
    private AppJob? _job;
    private string _runningBuildId = "";

    private WatchCommand(CliOptions options) => _options = options;

    public static int Run(CliOptions options)
    {
        using var command = new WatchCommand(options);

        // 端末を閉じたときや kill されたときにも、起動したアプリを道連れにする。
        // .NET 10 以降のランタイムは終了シグナルを既定では処理しないので、自分で登録する必要がある
        void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            command._interrupted.Set();
        }

        using PosixSignalRegistration interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using PosixSignalRegistration terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using PosixSignalRegistration hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

        command.Loop();
        return 0;
    }

    public void Dispose()
    {
        foreach (FileSystemWatcher watcher in _watchers.Values)
        {
            watcher.Dispose();
        }

        StopApp();
    }

    private void Loop()
    {
        string entryPath = EntryPointLocator.Locate(_options.Target);
        SdkLocation sdk = SdkResolver.Resolve(Path.GetDirectoryName(entryPath)!);
        PrepareRequest request = CliProgram.CreateRequest(_options, entryPath);

        // 監視している間は構文木などをメモリに残しておき、変更された部分だけを処理する
        Workspace workspace = Workspace.Open(request, sdk);
        do
        {
            long started = Stopwatch.GetTimestamp();
            PreparedApp app = workspace.Prepare(request);
            Terminal.ClearProgress();

            // 解析に失敗すると監視対象が分からないので、少なくとも対象のフォルダーは見ておく
            AddWatchers([.. app.WatchDirectories, Path.GetDirectoryName(entryPath)!], recursive: true);
            AddWatchers(app.ShallowWatchDirectories, recursive: false);

            if (!app.Success)
            {
                (string english, string japanese) = _process is { HasExited: false }
                    ? ("cslive: Fix the errors and save to restart (the running app keeps running)",
                        "cslive: エラーを直して保存すると再起動します (実行中のアプリはそのまま動いています)")
                    : ("cslive: Fix the errors and save to start the app", "cslive: エラーを直して保存すると起動します");
                Terminal.Write(MessageKind.Warning, english, japanese);
            }
            else if (app.BuildId != _runningBuildId)
            {
                bool restarting = _process is not null;
                StopApp();
                StartApp(app);
                if (restarting)
                {
                    Terminal.Write(MessageKind.Notice,
                        $"cslive: Restarted ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)",
                        $"cslive: 再起動しました ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)");
                }
            }
        }
        while (WaitForChange());
    }

    private void StartApp(PreparedApp app)
    {
        Process process = AppProcess.Start(app, _options);
        _job = AppJob.Attach(process);
        process.EnableRaisingEvents = true;
        process.Exited += OnExited;
        _process = process;
        _runningBuildId = app.BuildId;
    }

    private void StopApp()
    {
        if (_process is { } process)
        {
            _process = null;
            process.Exited -= OnExited;
            AppProcess.Stop(process, s_gracePeriod);
            process.Dispose();
            _job?.Dispose();
        }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        if (!_interrupted.WaitOne(0))
        {
            Terminal.Write(MessageKind.Notice,
                $"cslive: The app exited with code {((Process)sender!).ExitCode}. Waiting for changes",
                $"cslive: アプリが終了しました (終了コード {((Process)sender!).ExitCode})。変更を待っています");
        }
    }

    /// <returns>変更があれば true、中断されたら false。</returns>
    private bool WaitForChange()
    {
        if (WaitHandle.WaitAny([_interrupted, _changed]) == 0)
        {
            return false;
        }

        while (_changed.WaitOne(s_debounce))
        {
        }

        return !_interrupted.WaitOne(0);
    }

    private void AddWatchers(string[] directories, bool recursive)
    {
        foreach (string directory in directories)
        {
            if (_watchers.ContainsKey(directory) || !Directory.Exists(directory) || _watchers.Values.Any(x => Covers(x, directory)))
            {
                continue;
            }

            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            };
            void OnEvent(object sender, FileSystemEventArgs e)
            {
                if (!IsIgnored(e.Name))
                {
                    _changed.Set();
                }
            }

            watcher.Changed += OnEvent;
            watcher.Created += OnEvent;
            watcher.Deleted += OnEvent;
            watcher.Renamed += (sender, e) => OnEvent(sender, e);
            watcher.EnableRaisingEvents = true;
            _watchers.Add(directory, watcher);
        }
    }

    private static bool Covers(FileSystemWatcher watcher, string directory)
        => watcher.IncludeSubdirectories && directory.StartsWith(watcher.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static bool IsIgnored(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return true;
        }

        foreach (Range range in relativePath.AsSpan().SplitAny('/', '\\'))
        {
            ReadOnlySpan<char> segment = relativePath.AsSpan()[range];
            if (segment.StartsWith('.') && segment is not ".editorconfig"
                || segment.EndsWith('~')
                || s_ignoredDirectories.AsSpan().Contains(segment.ToString()))
            {
                return true;
            }
        }

        return false;
    }
}
