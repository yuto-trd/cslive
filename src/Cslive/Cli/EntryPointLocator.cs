namespace Cslive.Cli;

/// <summary>コマンドラインで指定された対象から、実行する .csproj または .cs を決める。</summary>
internal static class EntryPointLocator
{
    public static string Locate(string? target)
    {
        string path = Path.GetFullPath(target ?? ".");

        if (File.Exists(path))
        {
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".cs" or ".csproj" => path,
                ".sln" or ".slnx" => throw new CsliveException("ソリューションは実行できません。起動するプロジェクトを指定してください。"),
                ".fsproj" or ".vbproj" => throw new CsliveException("C# 以外のプロジェクトには対応していません。"),
                _ => throw new CsliveException($"実行できるのは .csproj か .cs です: {target}"),
            };
        }

        if (!Directory.Exists(path))
        {
            throw new CsliveException($"対象が見つかりません: {target}");
        }

        string[] projects = Directory.GetFiles(path, "*.csproj");
        return projects switch
        {
            [var single] => single,
            [] => throw new CsliveException($"{path} に .csproj がありません。対象を指定してください (例: cslive app.cs)。"),
            _ => throw new CsliveException(
                $"{path} に .csproj が複数あります。どれか 1 つを指定してください:\n"
                + string.Join('\n', projects.Select(p => "  " + Path.GetFileName(p)).Order(StringComparer.Ordinal))),
        };
    }
}
