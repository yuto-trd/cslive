using System.Diagnostics;
using System.Reflection;
using Cslive.Preparation;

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
                CliCommand.Clean => Clean(),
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
        Console.WriteLine(UserLanguage.Select(
            $"Deleted the cache: {CslivePaths.WorkspacesDirectory}",
            $"キャッシュを削除しました: {CslivePaths.WorkspacesDirectory}"));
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
