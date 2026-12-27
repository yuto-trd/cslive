using System.Text.Json.Nodes;
using Cslive.Compilation;
using Cslive.Evaluation;
using Cslive.Ir;

namespace Cslive.Running;

/// <summary>
/// アプリの .deps.json と .runtimeconfig.json に、解釈実行のエンジンを動かすための設定を加える。
/// </summary>
internal static class EngineConfiguration
{
    private const string Library = "Cslive.Runtime/1.0.0.0";

    // 単体の .cs は NativeAOT 向けの設定になっていて、実行時のコード生成が禁止される。JIT には必要なので外す
    private const string DynamicCodeSwitch = "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported";

    public static (string DepsFile, string RuntimeConfigFile) Create(string depsFile, string runtimeConfigFile, string directory, LocalPaths paths)
    {
        Directory.CreateDirectory(directory);
        return (
            Transform(depsFile, Path.Combine(directory, "deps.json"), "", AddLibrary),
            Transform(runtimeConfigFile, Path.Combine(directory, "runtimeconfig.json"), paths.Key, x => ConfigureRuntime(x, paths)));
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
        File.WriteAllText(target, root.ToJsonString(new() { WriteIndented = true }));
        File.WriteAllText(stampFile, expected);
        return target;
    }

    private static void AddLibrary(JsonNode root)
    {
        foreach ((_, JsonNode? target) in root["targets"]!.AsObject())
        {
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
