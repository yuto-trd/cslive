using System.Text.RegularExpressions;
using Cslive.Model;

namespace Cslive.Evaluation;

/// <summary>
/// `.cs` の追加や削除を、MSBuild を動かさずに反映する。
/// 「プロジェクトのフォルダーにある `.cs` をすべて取り込む」という SDK の既定の規則に従っていると確かめられるプロジェクトだけを対象にする。
/// </summary>
internal static partial class DefaultSources
{
    /// <summary>既定の規則に従っているプロジェクトの ID。</summary>
    public static string[] FindProjects(SolutionModel model)
    {
        string[] shared = [.. model.ProjectFiles.Where(x => !x.EndsWith("proj", StringComparison.OrdinalIgnoreCase)).Select(ReadText)];
        return [.. model.Projects
            .Where(x => x.ProjectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && !shared.Append(ReadText(x.ProjectPath)).Any(CustomRulePattern().IsMatch))
            .Where(FollowsDefault)
            .Select(x => x.Id)];
    }

    /// <summary>今あるファイルに合わせて、コンパイラの引数を直す。</summary>
    /// <returns>既定の規則に従わないプロジェクトでもファイルが増減していて、MSBuild に任せるしかなければ null。</returns>
    public static ProjectModel[]? Update(SolutionModel model)
    {
        var projects = new ProjectModel[model.Projects.Length];
        for (int i = 0; i < projects.Length; i++)
        {
            ProjectModel project = projects[i] = model.Projects[i];
            string directory = Path.GetDirectoryName(project.ProjectPath)!;
            if (DirectoryListing.GetHash(directory, recursive: true) == project.FilesHash)
            {
                continue;
            }

            if (!model.DefaultSourceProjects.Contains(project.Id))
            {
                return null;
            }

            HashSet<string> files = GetFiles(project);
            HashSet<string> known = [];
            List<string> arguments = [];
            int last = -1;
            foreach (string argument in project.CommandLineArgs)
            {
                if (GetSource(argument, directory) is { } source)
                {
                    if (!files.Contains(source))
                    {
                        continue;
                    }

                    known.Add(source);
                    last = arguments.Count;
                }

                arguments.Add(argument);
            }

            // 既存のファイルの並びは変えない。増えた分は、プロジェクトのソースの最後に加える
            arguments.InsertRange(last < 0 ? arguments.Count : last + 1, files.Except(known).Order(StringComparer.Ordinal));
            projects[i] = project with { CommandLineArgs = [.. arguments], FilesHash = DirectoryListing.GetHash(directory, recursive: true) };
        }

        return projects;
    }

    private static bool FollowsDefault(ProjectModel project)
    {
        string directory = Path.GetDirectoryName(project.ProjectPath)!;
        return project.CommandLineArgs.Select(x => GetSource(x, directory)).OfType<string>().ToHashSet(StringComparer.Ordinal).SetEquals(GetFiles(project));
    }

    /// <summary>既定の規則で取り込まれるはずのファイル。個別に名前を挙げて除かれているものは含まない。</summary>
    private static HashSet<string> GetFiles(ProjectModel project)
    {
        string directory = Path.GetDirectoryName(project.ProjectPath)!;
        IEnumerable<string> removed = RemovePattern().Matches(ReadText(project.ProjectPath))
            .SelectMany(x => x.Groups[1].Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(x => Path.GetFullPath(x.Replace('\\', Path.DirectorySeparatorChar), directory));
        HashSet<string> files = [.. DirectoryListing.GetSources(directory)];
        files.ExceptWith(removed);
        return files;
    }

    /// <returns>プロジェクトのフォルダーの中にあるソースなら、その絶対パス。</returns>
    private static string? GetSource(string argument, string directory)
    {
        if (!argument.Trim('"').EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || argument.Contains(':', StringComparison.Ordinal) && !Path.IsPathRooted(argument.Trim('"')))
        {
            return null;
        }

        string path = Path.GetFullPath(argument.Trim('"'), directory);
        return PathUtility.IsUnder(path, directory) ? path : null;
    }

    private static string ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    // ワイルドカードや条件によっては、ファイル名だけからは取り込まれるかどうかを判断できない
    [GeneratedRegex("""EnableDefault(Compile)?Items|DefaultItemExcludes|DefaultExcludesInProjectFolder|<Compile\b[^>]*\b(Include|Remove|Exclude)\s*=\s*["'][^"']*[*?$@%]""", RegexOptions.IgnoreCase)]
    private static partial Regex CustomRulePattern();

    [GeneratedRegex("""<Compile\b[^>]*\bRemove\s*=\s*["']([^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex RemovePattern();
}
