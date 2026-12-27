using Cslive.Model;
using Cslive.Preparation;

namespace Cslive.Running;

/// <summary>
/// テストのプロジェクトの実行方法。
/// 自分で実行できる形式 (xUnit v3、MSTest や NUnit のランナーなど) はアプリと同じように起動し、
/// Microsoft.NET.Test.Sdk だけを使う従来の形式は、変換した結果を `dotnet test` に渡す。
/// </summary>
internal static class TestProject
{
    // 従来の形式では、何もしない Main を持つこのファイルが SDK によって加えられる
    private const string EmptyProgram = "Microsoft.NET.Test.Sdk.Program.cs";

    // Microsoft.NET.Test.Sdk が、テストを読み込んで実行するために出力フォルダーに置くもの
    private const string TestHostLibrary = "Microsoft.TestPlatform.CrossPlatEngine.dll";

    /// <summary>`dotnet test` に渡して実行する形式かどうか。別の用途のために、自分の Main を持つものもある。</summary>
    public static bool UsesTestHost(AppModel app, ProjectModel project)
        => HasEmptyProgram(project)
            || (app is { IsTestProject: true, RunsOwnTests: false } && project.CopyLocal.Any(x => Path.GetFileName(x.Target) == TestHostLibrary));

    private static bool HasEmptyProgram(ProjectModel project)
        => project.CommandLineArgs.Any(x => Path.GetFileName(x.Trim('"')) == EmptyProgram);

    public static string[] GetArguments(AppModel app, string assembly)
        => ["test", assembly, .. app.RunSettingsFile.Length > 0 ? ["--settings", app.RunSettingsFile] : (string[])[]];

    /// <summary>コマンドの選び間違いを知らせる。</summary>
    public static void Validate(AppModel app, ProjectModel project, PrepareRequest request)
    {
        string name = Path.GetFileName(project.ProjectPath);
        if (request.IsTest && app is { IsTestProject: false, RunsOwnTests: false } && !HasEmptyProgram(project))
        {
            throw new CsliveException($"{name} is not a test project.", $"{name} はテストのプロジェクトではありません。");
        }

        // そのまま起動しても、テストを 1 件も実行せずに正常終了してしまう
        if (!request.IsTest && !request.CheckOnly && HasEmptyProgram(project))
        {
            throw new CsliveException(
                $"{name} is a test project and has nothing to run by itself. Use `cslive test` instead.",
                $"{name} はテストのプロジェクトなので、起動しても何も実行されません。`cslive test` を使ってください。");
        }
    }
}
