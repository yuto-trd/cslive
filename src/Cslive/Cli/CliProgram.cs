using System.Diagnostics;
using System.Reflection;
using Cslive.Preparation;
using Cslive.Running;

namespace Cslive.Cli;

internal static class CliProgram
{
    public static int Run(string[] args)
    {
        try
        {
            Log.Trace("start");
            CliOptions options = CliOptions.Parse(args);
            Terminal.IsVerbose = options.Verbose;
            return options.Command switch
            {
                CliCommand.Help => Print(CliOptions.HelpText.ToString()),
                CliCommand.Version => Print(GetVersion()),
                CliCommand.Clean => options.Target is { } target ? Clean(target) : Clean(),
                CliCommand.Watch => WatchCommand.Run(options),
                _ => RunOnce(options),
            };
        }
        catch (CsliveException e)
        {
            Terminal.Write(MessageKind.Error, e.Message);
            return 1;
        }
    }

    public static PrepareRequest CreateRequest(CliOptions options, string entryPath) => new()
    {
        EntryPath = entryPath,
        Configuration = options.Configuration,
        Framework = options.Framework,
        Properties = [.. options.Properties],
        WorkingDirectory = Environment.CurrentDirectory,
        ForceEvaluation = options.Force,
        CheckOnly = options.Command == CliCommand.Check,
        IsNative = options.IsNative,
        IsTest = options.IsTest,
        UsesTestFilter = options.IsTest && TestProject.HasFilter(options.AppArguments),
        // `dotnet test` も launchSettings.json は使わない
        UseLaunchProfile = options.UseLaunchProfile && !options.IsTest,
        LaunchProfile = options.LaunchProfile,
    };

    public static LocalizedText DescribeErrors(int count)
        => new(count == 1 ? "1 error" : $"{count} errors", $"エラーが {count} 件あります");

    private static int RunOnce(CliOptions options)
    {
        long started = Stopwatch.GetTimestamp();
        string entryPath = EntryPointLocator.Locate(options.Target);
        SdkLocation sdk = SdkResolver.Resolve(Path.GetDirectoryName(entryPath)!);
        PrepareRequest request = CreateRequest(options, entryPath);
        PreparedApp app = Workspace.Open(request, sdk).Prepare(request);
        Log.Trace("ready");
        if (!app.Success)
        {
            Terminal.Write(MessageKind.Error, DescribeErrors(app.ErrorCount).ToString());
            return 1;
        }

        if (options.Command == CliCommand.Check)
        {
            string elapsed = Terminal.FormatTime(Stopwatch.GetElapsedTime(started));
            Terminal.Write(MessageKind.Success, $"No errors ({elapsed})", $"エラーはありません ({elapsed})");
            return 0;
        }

        return AppProcess.Run(app, options);
    }

    private static int Clean()
    {
        CslivePaths.DeleteWorkspaces();
        CacheMaintenance.EmptyTrash();
        Console.WriteLine(UserLanguage.Select(
            $"Deleted the cache: {CslivePaths.WorkspacesDirectory}",
            $"キャッシュを削除しました: {CslivePaths.WorkspacesDirectory}"));
        return 0;
    }

    /// <summary>1 つのプロジェクトか、1 つの worktree の分だけを消す。worktree を消した後でも指定できる。</summary>
    private static int Clean(string target)
    {
        string path = PathUtility.ResolveLinks(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)));
        (int deleted, int kept) = CacheMaintenance.Delete(path);
        if (deleted + kept == 0)
        {
            throw new CsliveException($"There is no cache for {path}", $"{path} のキャッシュはありません");
        }

        Console.WriteLine(UserLanguage.Select($"Deleted {deleted} cache folder(s) for {path}", $"{path} のキャッシュを {deleted} 個削除しました"));
        if (kept > 0)
        {
            throw new CsliveException(
                $"{kept} cache folder(s) are in use. Stop the app or cslive that uses them, and try again.",
                $"使用中のキャッシュが {kept} 個あります。使っているアプリや cslive を終了してから、もう一度実行してください。");
        }

        return 0;
    }

    private static int Print(string text)
    {
        Console.WriteLine(text);
        return 0;
    }

    private static string GetVersion()
        => typeof(CliProgram).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
}
