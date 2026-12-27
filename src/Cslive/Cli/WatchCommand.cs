using System.Diagnostics;
using System.Runtime.InteropServices;
using Cslive.Preparation;

namespace Cslive.Cli;

/// <summary>ソースの変更を監視し、コンパイルが通ったらアプリに反映する。実行中に反映できない変更なら再起動する。</summary>
internal sealed class WatchCommand : IDisposable
{
    // エディターの保存は複数のイベントに分かれるので、落ち着くまで少し待つ
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(60);

    // アプリがプロジェクトのフォルダーにログなどを書き続けていると、いつまでも落ち着かない
    private static readonly TimeSpan s_maxDebounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan s_gracePeriod = TimeSpan.FromSeconds(3);

    // 端末のキー操作は、cslive とアプリの両方に届く。アプリが先に終了したときに、こちらの処理を待つ時間
    private static readonly TimeSpan s_signalDelay = TimeSpan.FromMilliseconds(100);

    private static readonly string[] s_ignoredDirectories = ["bin", "obj", "node_modules"];

    private readonly CliOptions _options;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly AutoResetEvent _changed = new(false);
    private readonly ManualResetEvent _interrupted = new(false);
    private Process? _process;
    private AppJob? _job;
    private LiveUpdateChannel? _channel;
    private PreparedApp? _running;
    private volatile bool _restartRequested;
    private bool _hintShown;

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

        // 編集していなくても、キー操作 (Ctrl+\、Windows では Ctrl+Break) で最初からやり直せるようにする
        using PosixSignalRegistration quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, context =>
        {
            context.Cancel = true;
            command._restartRequested = true;
            command._changed.Set();
        });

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
            else if (app.BuildId != _running?.BuildId || _restartRequested)
            {
                Apply(app, started);
            }
        }
        while (WaitForChange());
    }

    /// <summary>できるだけアプリを動かしたまま、変更を反映する。</summary>
    private void Apply(PreparedApp app, long started)
    {
        LocalizedText? reason = null;
        if (_channel is not null && !_restartRequested && _process is { HasExited: false })
        {
            reason = app.FixedId != _running!.FixedId ? new LocalizedText("declarations or other files changed", "宣言やほかのファイルが変わった") : _channel.TryUpdate();
            if (reason is null)
            {
                _running = app;
                string key = OperatingSystem.IsWindows() ? "Ctrl+Break" : "Ctrl+\\";
                Terminal.Write(MessageKind.Notice,
                    $"cslive: Applied to the running app ({GetElapsed()}){(_hintShown ? "" : $". Press {key} to restart it")}",
                    $"cslive: 実行中のアプリに反映しました ({GetElapsed()}){(_hintShown ? "" : $"。{key} を押すと再起動します")}");
                _hintShown = true;
                return;
            }
        }

        bool restarting = _process is not null;
        StopApp();
        StartApp(app);
        if (restarting)
        {
            Terminal.Write(MessageKind.Notice,
                $"cslive: Restarted ({GetElapsed()}){(reason is { } x ? $" because {x.English}" : "")}",
                $"cslive: {(reason is { } y ? $"{y.Japanese}ため、" : "")}再起動しました ({GetElapsed()})");
        }

        string GetElapsed() => $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms";
    }

    private void StartApp(PreparedApp app)
    {
        // テストは実行し終えると終了するので、毎回最初から実行する
        _channel = _options.UsesHotReload && app.IsInterpreted && !_options.IsTest ? new LiveUpdateChannel() : null;
        Process process = AppProcess.Start(app, _options, _channel);
        _job = AppJob.Attach(process);
        _process = process;
        _running = app;
        _restartRequested = false;
        process.EnableRaisingEvents = true;
        process.Exited += OnExited;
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
            _channel?.Dispose();
        }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        int exitCode = ((Process)sender!).ExitCode;
        if (!_interrupted.WaitOne(s_signalDelay) && !_restartRequested && sender == _process)
        {
            Terminal.Write(MessageKind.Notice,
                $"cslive: The app exited with code {exitCode}. Waiting for changes",
                $"cslive: アプリが終了しました (終了コード {exitCode})。変更を待っています");
        }
    }

    /// <returns>変更があれば true、中断されたら false。</returns>
    private bool WaitForChange()
    {
        if (WaitHandle.WaitAny([_interrupted, _changed]) == 0)
        {
            return false;
        }

        long started = Stopwatch.GetTimestamp();
        while (_changed.WaitOne(s_debounce) && Stopwatch.GetElapsedTime(started) < s_maxDebounce)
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
