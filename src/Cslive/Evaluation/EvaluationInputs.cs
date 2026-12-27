using Cslive.Model;

namespace Cslive.Evaluation;

/// <summary>評価結果がまだ有効かどうかを判定するための、入力の要約。</summary>
internal static class EvaluationInputs
{
    // 置くだけで評価結果が変わるファイル。今は存在しなくても、作られたら気付けるように監視する
    private static readonly string[] s_implicitFiles =
    [
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
        "Directory.Build.rsp",
        "global.json",
        "nuget.config",
        "NuGet.config",
        "NuGet.Config",
        "packages.lock.json",
    ];

    /// <summary>パッケージの復元に影響する入力。</summary>
    public static string GetProjectFilesFingerprint(SolutionModel model)
    {
        using var fingerprint = new Fingerprint();
        foreach (string file in model.ProjectFiles)
        {
            fingerprint.AddFile(file);
        }

        foreach (string directory in GetSelfAndAncestors(model.Projects.Select(x => GetDirectory(x))))
        {
            foreach (string name in s_implicitFiles)
            {
                fingerprint.AddFile(Path.Combine(directory, name));
            }
        }

        return fingerprint.ToHexString();
    }

    /// <summary>復元には影響しないが、評価結果には影響する入力。</summary>
    /// <param name="includeSources">プロジェクトのフォルダーにある `.cs` の増減も含めるか。</param>
    public static string GetInputsFingerprint(SolutionModel model, bool includeSources = true)
    {
        using var fingerprint = new Fingerprint();
        foreach (ProjectModel project in model.Projects)
        {
            string directory = GetDirectory(project);
            fingerprint.Add(directory).Add(DirectoryListing.GetHash(directory, recursive: true, includeSources));
            foreach (string file in project.EvaluationInputs)
            {
                fingerprint.AddFile(file);
            }
        }

        foreach (string directory in model.ExternalSourceDirectories)
        {
            fingerprint.Add(directory).Add(DirectoryListing.GetHash(directory, recursive: false));
        }

        // .editorconfig の中身はコンパイル時に見るが、増減は csc の引数に影響する
        foreach (string directory in GetSelfAndAncestors(model.Projects.Select(GetDirectory)))
        {
            fingerprint.Add(File.Exists(Path.Combine(directory, ".editorconfig")) ? 1 : 0);
            fingerprint.Add(File.Exists(Path.Combine(directory, ".globalconfig")) ? 1 : 0);
        }

        // 評価の成果物が消されていたら作り直す
        foreach (HostModel host in model.Projects.Select(x => x.Host).OfType<HostModel>())
        {
            fingerprint.Add(File.Exists(host.DepsFile) && File.Exists(host.RuntimeConfigFile) ? 1 : 0);
        }

        return fingerprint.ToHexString();
    }

    private static string GetDirectory(ProjectModel project) => Path.GetDirectoryName(project.ProjectPath)!;

    private static SortedSet<string> GetSelfAndAncestors(IEnumerable<string> directories)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string directory in directories)
        {
            for (string? current = directory; current is not null && result.Add(current); current = Path.GetDirectoryName(current))
            {
            }
        }

        return result;
    }
}
