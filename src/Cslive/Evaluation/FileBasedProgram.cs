using System.Text.Json;
using System.Xml.Linq;
using Cslive.Cli;

namespace Cslive.Evaluation;

/// <summary>
/// .csproj のない単体の .cs を実行するための仮想プロジェクト。
/// `#:package` などのディレクティブの解釈は SDK (`dotnet run-api`) に任せ、`dotnet run app.cs` と同じ結果にする。
/// </summary>
internal sealed class FileBasedProgram(string workspaceDirectory, string entryPath)
{
    private static readonly (string Property, string FileName)[] s_implicitImports =
    [
        ("DirectoryBuildPropsPath", "Directory.Build.props"),
        ("DirectoryBuildTargetsPath", "Directory.Build.targets"),
        ("DirectoryPackagesPropsPath", "Directory.Packages.props"),
    ];

    private static readonly string[] s_pathItems =
        ["ProjectReference", "Compile", "Content", "None", "EmbeddedResource", "AdditionalFiles", "Reference"];

    // 仮想プロジェクトのフォルダーに置くと、ファイルが増えたと判定されて次回の実行で再評価が走ってしまう
    private readonly string _directivesFile = Path.Combine(workspaceDirectory, "directives.txt");
    private string _directives = "";

    public string ProjectPath { get; } = Path.Combine(
        workspaceDirectory, "program", Path.GetFileNameWithoutExtension(entryPath) + ".csproj");

    /// <summary>ディレクティブが変わり、再評価が必要になったか。</summary>
    public bool IsStale { get; private set; }

    public void Update(Evaluator evaluator, SolutionModel? previous)
    {
        _directives = GetDirectives(previous);
        IsStale = !File.Exists(ProjectPath) || !File.Exists(_directivesFile) || File.ReadAllText(_directivesFile) != _directives;
        if (!IsStale)
        {
            return;
        }

        string content = CreateVirtualProject(evaluator);
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectPath)!);
        File.WriteAllText(ProjectPath, Relocate(content));
    }

    /// <summary>評価が成功した後に呼ぶ。`#:include` で増えたファイルのディレクティブも記録する。</summary>
    public void Commit(SolutionModel model) => File.WriteAllText(_directivesFile, GetDirectives(model));

    private string GetDirectives(SolutionModel? model)
    {
        IEnumerable<string> files = model?.Projects.FirstOrDefault(x => x.Id == model.App.ProjectId)?.CommandLineArgs
            .Where(x => x.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(x) && File.Exists(x))
            .Where(x => !x.StartsWith(workspaceDirectory, StringComparison.Ordinal)) ?? [];

        return string.Join('\n', files.Append(entryPath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .SelectMany(file => File.ReadLines(file)
                .Where(line => line.StartsWith("#:", StringComparison.Ordinal))
                .Select(line => $"{file}\t{line.Trim()}")));
    }

    private string CreateVirtualProject(Evaluator evaluator)
    {
        string input = $$"""{"$type":"GetProject","EntryPointFileFullPath":"{{JsonEncodedText.Encode(entryPath)}}"}""";
        (int exitCode, string output) = evaluator.RunDotnet(["run-api"], Path.GetDirectoryName(entryPath)!, input);

        // 通知などが混ざっても読めるように、JSON の行だけを探す
        string? json = output.Split('\n').FirstOrDefault(x => x.StartsWith('{'));
        if (exitCode != 0 || json is null)
        {
            throw new CsliveException("Running a .cs file directly requires .NET SDK 10 or later.", ".cs を直接実行するには .NET SDK 10 以降が必要です。");
        }

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("Message", out JsonElement message))
        {
            throw new CsliveException(message.GetString()!);
        }

        JsonElement[] diagnostics = [.. root.GetProperty("Diagnostics").EnumerateArray()];
        foreach (JsonElement diagnostic in diagnostics)
        {
            JsonElement location = diagnostic.GetProperty("Location");
            int line = location.GetProperty("Span").GetProperty("Start").GetProperty("Line").GetInt32() + 1;
            var error = new SourceError(location.GetProperty("Path").GetString()!, line, 0, 0, "", diagnostic.GetProperty("Message").GetString()!);
            Terminal.WriteLine(error.Format(Environment.CurrentDirectory, Terminal.IsStyled, showsSource: true));
        }

        return diagnostics.Length == 0
            ? root.GetProperty("Content").GetString()!
            : throw new CsliveException("There are errors in the directives.", "ディレクティブに誤りがあります。");
    }

    /// <summary>
    /// 仮想プロジェクトはキャッシュ内に置くので、そのままでは .cs を基準にした相対パスや、隣にある設定ファイルが見つからない。
    /// 本来の場所を明示して、`dotnet run app.cs` と同じものが読まれるようにする。
    /// </summary>
    private string Relocate(string content)
    {
        string directory = Path.GetDirectoryName(entryPath)!;
        XDocument document = XDocument.Parse(content, LoadOptions.PreserveWhitespace);

        var properties = new XElement("PropertyGroup", new XElement("RestoreRootConfigDirectory", directory));
        foreach ((string name, string fileName) in s_implicitImports)
        {
            if (FindAbove(directory, fileName) is { } path)
            {
                properties.Add(new XElement(name, path));
            }
        }

        document.Root!.AddFirst(properties);

        foreach (XElement item in document.Descendants("ItemGroup").Elements())
        {
            if (s_pathItems.Contains(item.Name.LocalName)
                && item.Attribute("Include") is { } include
                && !Path.IsPathRooted(include.Value)
                && !include.Value.StartsWith("$(", StringComparison.Ordinal))
            {
                include.Value = Path.GetFullPath(include.Value, directory);
            }
        }

        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static string? FindAbove(string directory, string fileName)
    {
        for (string? current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            string path = Path.Combine(current, fileName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }
}
