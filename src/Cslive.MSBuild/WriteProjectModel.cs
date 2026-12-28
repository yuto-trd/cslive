using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cslive.Model;
using Microsoft.Build.Framework;

namespace Cslive.MSBuild;

/// <summary>評価中のプロジェクトの情報を JSON に書き出し、参照元へ自分の ID を返す。</summary>
public sealed class WriteProjectModel : Microsoft.Build.Utilities.Task
{
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public string ProjectPath { get; set; } = "";
    public string TargetFramework { get; set; } = "";
    public string AssemblyName { get; set; } = "";
    public string OutputType { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string AssemblyVersion { get; set; } = "";
    public string FileVersion { get; set; } = "";
    public string SourceRevision { get; set; } = "";
    public ITaskItem[] CommandLineArgs { get; set; } = [];
    public ITaskItem[] OutputPaths { get; set; } = [];
    public ITaskItem[] ProjectReferences { get; set; } = [];
    public ITaskItem[] CopyLocal { get; set; } = [];
    public ITaskItem[] SatelliteResources { get; set; } = [];
    public ITaskItem[] EvaluationInputs { get; set; } = [];
    public ITaskItem[] Weavers { get; set; } = [];
    public string DepsFile { get; set; } = "";
    public string RuntimeConfigFile { get; set; } = "";
    public string AppHostFile { get; set; } = "";

    public string AvaloniaTasksAssembly { get; set; } = "";
    public ITaskItem[] AvaloniaTaskProperties { get; set; } = [];
    public ITaskItem[] AvaloniaAnalyzerConfigFiles { get; set; } = [];
    public string AvaloniaResourcesOutput { get; set; } = "";
    public ITaskItem[] AvaloniaResources { get; set; } = [];

    [Output] public string ProjectId { get; set; } = "";

    public override bool Execute()
    {
        ProjectId = $"{ProjectPath}|{TargetFramework}";
        string projectDirectory = Path.GetDirectoryName(ProjectPath)!;

        var model = new ProjectModel
        {
            Id = ProjectId,
            ProjectPath = ProjectPath,
            TargetFramework = TargetFramework,
            AssemblyName = AssemblyName,
            OutputType = OutputType,
            AssemblyVersion = AssemblyVersion,
            FileVersion = FileVersion,
            SourceRevision = SourceRevision,
            CommandLineArgs = [.. CommandLineArgs.Select(x => x.ItemSpec)],
            OutputPaths = [.. FullPaths(OutputPaths, projectDirectory)],
            References =
            [
                .. ProjectReferences.Select(x => new ProjectReferenceModel
                {
                    Id = x.ItemSpec,
                    OutputItemType = x.GetMetadata("OutputItemType"),
                    ReferenceOutputAssembly = !IsFalse(x.GetMetadata("ReferenceOutputAssembly")),
                })
            ],
            CopyLocal =
            [
                .. CopyLocal
                    // プロジェクト参照の出力は cslive が直接配置するので、ここでは実在するファイルだけを対象にする
                    .Where(x => !string.Equals(x.GetMetadata("ReferenceSourceTarget"), "ProjectReference", StringComparison.OrdinalIgnoreCase))
                    // RuntimeIdentifier を指定したプロジェクトでは、NuGet がすでに 1 つに絞っている
                    .Where(x => RuntimeIdentifier.Length > 0 || !ForeignRuntime.IsForeign(x.GetMetadata("RuntimeIdentifier")))
                    .Select(x => new FileCopy(
                        x.GetMetadata("FullPath"),
                        x.GetMetadata("DestinationSubDirectory") + x.GetMetadata("Filename") + x.GetMetadata("Extension")))
                    .Where(x => File.Exists(x.Source))
            ],
            SatelliteResources =
            [
                // 名前の決め方は csc の /resource と同じ (LogicalName がなければファイル名)
                .. SatelliteResources.Select(x => new SatelliteResource(
                    x.GetMetadata("Culture"),
                    x.GetMetadata("FullPath"),
                    x.GetMetadata("LogicalName") is { Length: > 0 } name ? name : Path.GetFileName(x.ItemSpec)))
            ],
            EvaluationInputs = [.. FullPaths(EvaluationInputs, projectDirectory)],
            Weavers = [.. Weavers.Select(x => x.ItemSpec).Distinct(StringComparer.OrdinalIgnoreCase)],
            Host = File.Exists(RuntimeConfigFile) ? new HostModel(DepsFile, RuntimeConfigFile, File.Exists(AppHostFile) ? AppHostFile : "") : null,
            Avalonia = CreateAvaloniaModel(projectDirectory),
        };

        ModelWriter.Write(Path.Combine(OutputDirectory, ModelWriter.FileNameFor(ProjectId)), model);
        return true;
    }

    private AvaloniaModel? CreateAvaloniaModel(string projectDirectory)
    {
        string tasksAssembly = AvaloniaTasksAssembly.Replace('\\', Path.DirectorySeparatorChar);
        if (AvaloniaResources.Length == 0 || !File.Exists(tasksAssembly))
        {
            return null;
        }

        return new AvaloniaModel
        {
            TasksAssembly = Path.GetFullPath(tasksAssembly),
            TaskProperties = AvaloniaTaskProperties.ToDictionary(x => x.ItemSpec, x => x.GetMetadata("Value")),
            AnalyzerConfigFiles = [.. FullPaths(AvaloniaAnalyzerConfigFiles, projectDirectory)],
            ResourcesOutput = Path.GetFullPath(AvaloniaResourcesOutput.Replace('\\', Path.DirectorySeparatorChar), projectDirectory),
            Resources =
            [
                .. AvaloniaResources
                    .Select(x => new AvaloniaResourceModel(x.GetMetadata("FullPath"), x.GetMetadata("Link")))
                    .DistinctBy(x => (x.Path, x.Link))
            ],
        };
    }

    internal static IEnumerable<FileCopy> Copies(IEnumerable<ITaskItem> items)
        // MSBuild の Copy と同じように、\ で書かれた置き場所 (Link など) も区切りとして扱う
        => items.Select(x => new FileCopy(x.GetMetadata("FullPath"), x.GetMetadata("TargetPath").Replace('\\', Path.DirectorySeparatorChar)))
            .Where(x => x.Target.Length > 0);

    private static IEnumerable<string> FullPaths(IEnumerable<ITaskItem> items, string baseDirectory)
        => items.Select(x => Path.GetFullPath(x.ItemSpec, baseDirectory)).Distinct(StringComparer.Ordinal);

    private static bool IsFalse(string value) => string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
}

/// <summary>起動対象のプロジェクトだけで呼ばれ、実行に必要な情報を書き出す。</summary>
public sealed class WriteAppModel : Microsoft.Build.Utilities.Task
{
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public string ProjectId { get; set; } = "";
    public string BuildOutputDirectory { get; set; } = "";
    public string RunWorkingDirectory { get; set; } = "";
    public string RunCommand { get; set; } = "";
    public string RunArguments { get; set; } = "";
    public string StartArguments { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string IsTestProject { get; set; } = "";
    public string IsTestingPlatformApplication { get; set; } = "";
    public string RunSettingsFile { get; set; } = "";
    public string NuGetPackageRoot { get; set; } = "";
    public ITaskItem[] Content { get; set; } = [];

    public override bool Execute()
    {
        ModelWriter.Write(Path.Combine(OutputDirectory, ModelWriter.AppFileName), new AppModel
        {
            ProjectId = ProjectId,
            OutputDirectory = BuildOutputDirectory,
            RunWorkingDirectory = RunWorkingDirectory,
            RunArguments = StartArguments,
            IsTestProject = IsTrue(IsTestProject),
            RunsOwnTests = IsTrue(IsTestingPlatformApplication),
            RunSettingsFile = RunSettingsFile,
            CustomRunCommand = IsStandardRunCommand() ? "" : $"{RunCommand} {RunArguments}".Trim(),
            NuGetPackageRoot = NuGetPackageRoot,
            Content = [.. WriteProjectModel.Copies(Content)],
        });
        return true;
    }

    private static bool IsTrue(string value) => value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    // 標準の SDK では apphost か `dotnet exec App.dll` のどちらかになる
    private bool IsStandardRunCommand()
        => RunCommand.Length == 0
            || Path.GetFileNameWithoutExtension(RunCommand) == Path.GetFileNameWithoutExtension(TargetPath)
            || Path.GetFileName(RunCommand) == Path.GetFileNameWithoutExtension(TargetPath)
            || RunArguments.Contains(TargetPath, StringComparison.Ordinal);
}

internal static class ModelWriter
{
    public const string AppFileName = "app.json";

    public static string FileNameFor(string projectId)
        => $"project-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId)), 0, 8)}.json";

    public static void Write<T>(string path, T model)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(model));
    }
}
