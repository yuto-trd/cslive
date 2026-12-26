using System.Text;
using System.Text.Json;

namespace Cslive.Running;

/// <summary>launchSettings.json の内容。選択や適用の規則は `dotnet run` に合わせている。</summary>
internal sealed class LaunchProfile
{
    public static readonly LaunchProfile Empty = new();

    public KeyValuePair<string, string>[] Environment { get; private init; } = [];

    public string[] Arguments { get; private init; } = [];

    /// <param name="entryPath">.csproj または .cs のパス。</param>
    /// <param name="profileName">空なら、最初に見つかった "commandName": "Project" のプロファイルを使う。</param>
    public static LaunchProfile Load(string entryPath, string profileName)
    {
        string directory = Path.GetDirectoryName(entryPath)!;
        string[] candidates =
        [
            Path.Combine(directory, "Properties", "launchSettings.json"),
            Path.Combine(directory, Path.GetFileNameWithoutExtension(entryPath) + ".run.json"),
        ];

        if (candidates.FirstOrDefault(File.Exists) is not { } path)
        {
            return profileName.Length == 0
                ? Empty
                : throw new CsliveException(
                    $"There is no launchSettings.json to read the launch profile '{profileName}' from: {candidates[0]}",
                    $"起動プロファイル '{profileName}' を読む launchSettings.json がありません: {candidates[0]}");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllBytes(path).AsMemory(HasByteOrderMark(path) ? 3 : 0),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return Select(document.RootElement, profileName, path) is { } profile
                ? Create(profile)
                : Empty;
        }
        catch (JsonException e)
        {
            throw new CsliveException($"Could not read {path}: {e.Message}", $"{path} を読めませんでした: {e.Message}");
        }
    }

    private static JsonProperty? Select(JsonElement root, string profileName, string path)
    {
        if (!root.TryGetProperty("profiles", out JsonElement profiles) || profiles.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty profile in profiles.EnumerateObject())
        {
            bool matches = profileName.Length > 0
                ? string.Equals(profile.Name, profileName, StringComparison.OrdinalIgnoreCase)
                : GetString(profile.Value, "commandName") == "Project";
            if (matches)
            {
                return GetString(profile.Value, "commandName") == "Project"
                    ? profile
                    : throw new CsliveException(
                        $"The launch profile '{profile.Name}' cannot be used because its commandName is not Project.",
                        $"起動プロファイル '{profile.Name}' は commandName が Project ではないため使えません。");
            }
        }

        return profileName.Length == 0
            ? null
            : throw new CsliveException($"There is no launch profile '{profileName}' in {path}.", $"起動プロファイル '{profileName}' が {path} にありません。");
    }

    private static LaunchProfile Create(JsonProperty profile)
    {
        List<KeyValuePair<string, string>> environment = [];
        if (GetString(profile.Value, "applicationUrl") is { Length: > 0 } url)
        {
            environment.Add(new("ASPNETCORE_URLS", url));
        }

        environment.Add(new("DOTNET_LAUNCH_PROFILE", profile.Name));
        if (profile.Value.TryGetProperty("environmentVariables", out JsonElement variables) && variables.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty variable in variables.EnumerateObject())
            {
                environment.Add(new(variable.Name, System.Environment.ExpandEnvironmentVariables(variable.Value.ToString())));
            }
        }

        return new LaunchProfile
        {
            Environment = [.. environment],
            Arguments = SplitArguments(GetString(profile.Value, "commandLineArgs") ?? ""),
        };
    }

    /// <summary>空白で区切る。二重引用符で囲んだ部分は 1 つの引数として扱う。</summary>
    internal static string[] SplitArguments(string commandLine)
    {
        List<string> arguments = [];
        var current = new StringBuilder();
        bool quoted = false;
        bool started = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                current.Append('"');
                started = true;
                i++;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    started = false;
                }
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }

        if (started)
        {
            arguments.Add(current.ToString());
        }

        return [.. arguments];
    }

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasByteOrderMark(string path)
    {
        using FileStream stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[3];
        return stream.ReadAtLeast(head, 3, throwOnEndOfStream: false) == 3 && head.SequenceEqual(Encoding.UTF8.Preamble);
    }
}
