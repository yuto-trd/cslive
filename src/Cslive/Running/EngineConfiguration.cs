using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cslive.Compilation;
using Cslive.Evaluation;
using Cslive.Ir;
using Cslive.Model;

namespace Cslive.Running;

/// <summary>
/// アプリの .deps.json と .runtimeconfig.json に、解釈実行のエンジンを動かすための設定を加える。
/// </summary>
internal static class EngineConfiguration
{
    private const string Library = "Cslive.Runtime/1.0.0.0";

    // 単体の .cs は NativeAOT 向けの設定になっていて、実行時のコード生成が禁止される。JIT には必要なので外す
    private const string DynamicCodeSwitch = "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported";

    // SDK と同じく、ハッシュに含まれる + をそのまま書く。古い xUnit のアダプターは \u002B を読めず、テストが 1 件もないと判断する
    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="projects">アプリに含まれるプロジェクト。</param>
    public static (string DepsFile, string RuntimeConfigFile) Create(HostModel host, string directory, IEnumerable<ProjectModel> projects, LocalPaths paths)
    {
        Directory.CreateDirectory(directory);
        Dictionary<string, (string Assembly, string File)> versions = projects
            .DistinctBy(x => x.AssemblyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.AssemblyName + ".dll", x => (x.AssemblyVersion, x.FileVersion), StringComparer.OrdinalIgnoreCase);
        return (
            Transform(host.DepsFile, Path.Combine(directory, "deps.json"), string.Join(' ', versions), x => ConfigureDependencies(x, versions)),
            Transform(host.RuntimeConfigFile, Path.Combine(directory, "runtimeconfig.json"), paths.Key, x => ConfigureRuntime(x, paths)));
    }

    private static string Transform(string source, string target, string parameters, Action<JsonNode> transform)
    {
        if (!File.Exists(source))
        {
            return source;
        }

        // 元のファイルが変わらない限り作り直さない。更新日時が変わると、アプリのフォルダーへのコピーも起きてしまう
        FileStamp stamp = FileStamp.Get(source);
        string stampFile = target + ".stamp";
        string expected = $"{source} {stamp.Length} {stamp.WriteTimeTicks} {parameters}";
        if (File.Exists(target) && File.Exists(stampFile) && File.ReadAllText(stampFile) == expected)
        {
            return target;
        }

        JsonNode root = JsonNode.Parse(File.ReadAllBytes(source))!;
        transform(root);
        File.WriteAllText(target, root.ToJsonString(s_jsonOptions));
        File.WriteAllText(stampFile, expected);
        return target;
    }

    private static void ConfigureDependencies(JsonNode root, Dictionary<string, (string Assembly, string File)> versions)
    {
        foreach ((_, JsonNode? target) in root["targets"]!.AsObject())
        {
            foreach ((_, JsonNode? library) in target!.AsObject())
            {
                foreach ((string path, JsonNode? file) in library!["runtime"]?.AsObject() ?? [])
                {
                    // SDK は参照先のプロジェクトの版を DLL から読み取るが、解析している時点ではまだ DLL がない
                    if (file!["fileVersion"] is not null && versions.TryGetValue(path, out (string Assembly, string File) version) && version.Assembly.Length > 0)
                    {
                        file.AsObject().Clear();
                        file["assemblyVersion"] = version.Assembly;
                        file["fileVersion"] = version.File;
                    }
                }
            }

            target![Library] = new JsonObject { ["runtime"] = new JsonObject { ["Cslive.Runtime.dll"] = new JsonObject() } };
        }

        root["libraries"]![Library] = new JsonObject { ["type"] = "reference", ["serviceable"] = false, ["sha512"] = "" };
    }

    private static void ConfigureRuntime(JsonNode root, LocalPaths paths)
    {
        JsonObject options = root["runtimeOptions"]!.AsObject();
        if (options["configProperties"] is not JsonObject properties)
        {
            options["configProperties"] = properties = [];
        }

        properties.Remove(DynamicCodeSwitch);
        AppStack.Configure(properties);
        properties[LocalTokens.SourceRootProperty] = paths.Root;
        properties[LocalTokens.WorkspaceProperty] = paths.Workspace;
        properties[LocalTokens.RevisionProperty] = paths.Revision;
    }
}
