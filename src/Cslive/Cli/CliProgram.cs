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
            Terminal.Write(MessageKind.Error, $"cslive: {e.Message}");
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

    private static int RunOnce(CliOptions options)
    {
        string entryPath = EntryPointLocator.Locate(options.Target);
        SdkLocation sdk = SdkResolver.Resolve(Path.GetDirectoryName(entryPath)!);
        PrepareRequest request = CreateRequest(options, entryPath);
        PreparedApp app = Workspace.Open(request, sdk).Prepare(request);
        Terminal.ClearProgress();
        Log.Trace("ready");
        return !app.Success ? 1 : options.Command == CliCommand.Check ? 0 : AppProcess.Run(app, options);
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
