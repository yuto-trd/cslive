namespace Cslive.Cli;

internal enum CliCommand
{
    Run,
    Watch,
    Check,
    Test,
    Clean,
    Help,
    Version,
}

/// <summary>
/// コマンドラインの解析結果。対象より前のオプションは cslive のもの、対象より後ろはすべてアプリの引数として扱う。
/// ただし check と clean はアプリを起動しないので、対象より後ろも cslive のオプションとして扱う。
/// </summary>
internal sealed class CliOptions
{
    public static LocalizedText HelpText { get; } = new(
        """
        cslive - run C# straight from source, without building

        Usage:
          cslive [options] [target] [app arguments...]
          cslive test [options] [target] [test arguments...]
          cslive watch [test] [options] [target] [arguments...]
          cslive clean [project or folder]

        Target:
          A .csproj, a .cs file, or a folder with a .csproj. Defaults to the current folder.
          To pass arguments to the app without a target, write `cslive -- arguments...`.

        Commands:
          test      Run the tests in a test project. Arguments such as --filter go after the target
          watch     Watch the source and apply every save. `watch test` runs the tests again
          check     Report compile errors without running. Options can also go after the target
          clean     Delete the whole cache, or only that of a project or of the projects in a folder

        Options:
          -c, --configuration <name>      Configuration (default: Debug)
          -f, --framework <TFM>           Target framework
          -p, --property <name=value>     MSBuild property
          -e, --environment <name=value>  Environment variable for the app
              --launch-profile <name>     Profile in launchSettings.json
              --no-launch-profile         Ignore launchSettings.json
              --native                    Compile everything instead of interpreting (for example, to use a debugger)
              --no-jit                    Interpret to the end, without the JIT compiler
              --no-hot-reload             With watch, restart the app on every save instead of changing it while it runs
              --force                     Evaluate the project again instead of using the cache
          -v, --verbose                   Show timings and the methods that are not interpreted
          -h, --help                      Show this help
              --version                   Show the version
        """,
        """
        cslive - C# をビルドせずにソースから直接実行する

        使い方:
          cslive [オプション] [対象] [アプリの引数...]
          cslive test [オプション] [対象] [テストの引数...]
          cslive watch [test] [オプション] [対象] [引数...]
          cslive clean [プロジェクトまたはフォルダー]

        対象:
          .csproj、.cs、または .csproj を含むフォルダー。省略すると現在のフォルダー。
          対象を省略してアプリに引数を渡すときは `cslive -- 引数...` と書く。

        コマンド:
          test      テストのプロジェクトのテストを実行する。--filter などの引数は対象の後ろに書く
          watch     ソースの変更を監視し、保存のたびに反映する。`watch test` ではテストを実行し直す
          check     実行せず、コンパイルエラーだけを確認する。オプションは対象の後ろにも書ける
          clean     キャッシュをすべて削除する。指定すれば、そのプロジェクトか、フォルダーの中のプロジェクトの分だけを削除する

        オプション:
          -c, --configuration <名前>   構成 (既定: Debug)
          -f, --framework <TFM>        対象のフレームワーク
          -p, --property <名前=値>     MSBuild のプロパティ
          -e, --environment <名前=値>  アプリに渡す環境変数
              --launch-profile <名前>  launchSettings.json のプロファイル
              --no-launch-profile      launchSettings.json を使わない
              --native                 解釈実行せず、すべてコンパイルして実行する (デバッガーを使うときなど)
              --no-jit                 JIT を使わず、最後まで解釈実行する
              --no-hot-reload          watch で、実行中のアプリに反映せず、保存のたびに再起動する
              --force                  キャッシュを使わず、プロジェクトを解析し直す
          -v, --verbose                所要時間と、解釈実行の対象にならなかったメソッドを表示する
          -h, --help                   このヘルプを表示する
              --version                バージョンを表示する
        """);

    public CliCommand Command { get; private set; } = CliCommand.Run;

    /// <summary>アプリを起動する代わりに、テストを実行する。</summary>
    public bool IsTest { get; private set; }

    public string? Target { get; private set; }

    public string[] AppArguments { get; private set; } = [];

    public string Configuration { get; private set; } = "Debug";

    public string Framework { get; private set; } = "";

    public List<string> Properties { get; } = [];

    public List<KeyValuePair<string, string>> Environment { get; } = [];

    public string LaunchProfile { get; private set; } = "";

    public bool UseLaunchProfile { get; private set; } = true;

    public bool IsNative { get; private set; }

    /// <summary>監視している間、アプリを再起動せずに編集を反映する。</summary>
    public bool UsesHotReload { get; private set; } = true;

    public bool Force { get; private set; }

    public bool Verbose { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        int index = 0;

        if (args.Length > 0 && TryParseCommand(args[0]) is { } command)
        {
            options.Command = command;
            index++;
            if (command == CliCommand.Watch && args.Length > 1 && args[1] == "test")
            {
                options.IsTest = true;
                index++;
            }

            options.IsTest |= command == CliCommand.Test;
        }

        while (index < args.Length)
        {
            string arg = args[index++];
            if (arg == "--")
            {
                options.AppArguments = args[index..];
                break;
            }

            if (!arg.StartsWith('-'))
            {
                if (options.Command is CliCommand.Check or CliCommand.Clean)
                {
                    // 渡す相手がいないので、残りを引数として読み飛ばすと、書き間違いに気付けない
                    options.Target = options.Target is null ? arg : throw new CsliveException(
                        $"`cslive {args[0]}` takes one target, but got another: {arg}",
                        $"`cslive {args[0]}` の対象は 1 つだけです。余分な指定: {arg}");
                    continue;
                }

                options.Target = arg;
                // `cslive app.cs -- --flag` のように区切りを書いても、書かなくても同じ意味にする
                options.AppArguments = index < args.Length && args[index] == "--" ? args[(index + 1)..] : args[index..];
                break;
            }

            // --name=value 形式を許す。-p:Name=Value は dotnet との互換のため
            string? inlineValue = null;
            int separator = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=')
                : arg.StartsWith("-p:", StringComparison.Ordinal) ? 2
                : -1;
            if (separator > 0)
            {
                inlineValue = arg[(separator + 1)..];
                arg = arg[..separator];
            }

            string Value() => inlineValue
                ?? (index < args.Length ? args[index++] : throw new CsliveException($"{arg} needs a value.", $"{arg} には値が必要です。"));

            switch (arg)
            {
                case "-c" or "--configuration":
                    options.Configuration = Value();
                    break;
                case "-f" or "--framework":
                    options.Framework = Value();
                    break;
                case "-p" or "--property":
                    options.Properties.Add(RequirePair(arg, Value()));
                    break;
                case "-e" or "--environment":
                    string pair = RequirePair(arg, Value());
                    int equals = pair.IndexOf('=');
                    options.Environment.Add(new(pair[..equals], pair[(equals + 1)..]));
                    break;
                case "--project":
                    // `dotnet run --project X -- 引数` からの置き換えを楽にする
                    options.Target = Value();
                    break;
                case "--launch-profile" or "-lp":
                    options.LaunchProfile = Value();
                    break;
                case "--no-launch-profile":
                    options.UseLaunchProfile = false;
                    break;
                case "--native":
                    options.IsNative = true;
                    break;
                case "--no-jit":
                    options.Environment.Add(new("CSLIVE_JIT", "off"));
                    break;
                case "--no-hot-reload":
                    options.UsesHotReload = false;
                    break;
                case "--force":
                    options.Force = true;
                    break;
                case "-v" or "--verbose":
                    options.Verbose = true;
                    break;
                case "-h" or "--help":
                    options.Command = CliCommand.Help;
                    return options;
                case "--version":
                    options.Command = CliCommand.Version;
                    return options;
                case var _ when options.Command is CliCommand.Check or CliCommand.Clean:
                    throw new CsliveException($"Unknown option: {arg}", $"不明なオプションです: {arg}");
                default:
                    throw new CsliveException(
                        $"Unknown option: {arg}\nTo pass it to the app, write it after the target or after `--`.",
                        $"不明なオプションです: {arg}\nアプリに渡す引数なら、対象の後ろか `--` の後ろに書いてください。");
            }
        }

        return options;
    }

    private static CliCommand? TryParseCommand(string arg) => arg switch
    {
        "run" => CliCommand.Run,
        "watch" => CliCommand.Watch,
        "check" => CliCommand.Check,
        "test" => CliCommand.Test,
        "clean" => CliCommand.Clean,
        "help" => CliCommand.Help,
        _ => null,
    };

    private static string RequirePair(string option, string value)
        => value.IndexOf('=') > 0 ? value : throw new CsliveException(
            $"{option} must be in the form name=value: {value}",
            $"{option} は 名前=値 の形で指定してください: {value}");
}
