using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml;
using Cslive.Cli;
using Cslive.Evaluation;
using Cslive.Interpretation.Incremental;
using Cslive.Model;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Cslive.Compilation;

/// <summary>
/// Avalonia の XAML は、C# のコンパイル後にアセンブリの IL を書き換えることで組み込まれる。
/// そのための MSBuild タスクを、MSBuild を介さずに直接呼び出す。
/// タスクはプロジェクトが参照している Avalonia のパッケージに入っているものを使うので、版の不一致は起きない。
/// </summary>
internal sealed partial class AvaloniaXamlCompiler(AvaloniaModel model, AnalyzerLoader loader, LocalPaths paths)
{
    private readonly Dictionary<string, (FileStamp Stamp, string Element)> _rootElements = new(StringComparer.Ordinal);
    private string _resourcesFingerprint = "";

    /// <summary>XAML やその他のアセットの現在の状態。</summary>
    public string GetInputsFingerprint()
    {
        using var fingerprint = new Fingerprint();
        foreach (AvaloniaResourceModel resource in model.Resources)
        {
            fingerprint.Add(resource.Link).AddFile(resource.Path);
        }

        foreach (string file in model.AnalyzerConfigFiles)
        {
            fingerprint.AddFile(file);
        }

        return fingerprint.ToHexString();
    }

    /// <summary>XAML やその他のアセットの内容を表す値。worktree が違っても、中身が同じなら一致する。</summary>
    public string GetContentFingerprint(ContentHashes contents)
    {
        using var fingerprint = new Fingerprint();
        foreach (AvaloniaResourceModel resource in model.Resources)
        {
            fingerprint.Add(resource.Link).Add(paths.Normalize(resource.Path)).Add(contents.Get(resource.Path));
        }

        foreach (string file in model.AnalyzerConfigFiles)
        {
            fingerprint.Add(paths.Normalize(file)).Add(contents.Get(file));
        }

        return fingerprint.ToHexString();
    }

    /// <summary>
    /// 参照元の XAML コンパイルに影響する部分だけの要約。
    /// 参照元は avares:// で指定された XAML を直接の呼び出しに変換するため、ファイルの一覧とルート要素の型に依存する。
    /// </summary>
    public string GetPublicSurface()
    {
        using var fingerprint = new Fingerprint();
        foreach (AvaloniaResourceModel resource in model.Resources.Where(x => IsXaml(x.Path)))
        {
            fingerprint.Add(resource.Link.Length > 0 ? resource.Link : paths.Normalize(resource.Path)).Add(GetRootElement(resource.Path));
        }

        return fingerprint.ToHexString();
    }

    /// <summary>参照先の変更が、XAML に関係するか。</summary>
    public bool IsAffected(NameChanges changes)
        => changes.IsUnbounded || changes.Affects([.. model.Resources.Where(x => IsXaml(x.Path) && File.Exists(x.Path))
            .SelectMany(x => IdentifierPattern().Matches(File.ReadAllText(x.Path)))
            .Select(x => Names.Hash(x.ValueSpan))

            // コレクションへの追加や、文字列からの変換は、名前を書かずに使われる
            .Concat(Names.ForMember("Add")).Append(Names.Hash("Parse")).Append(Names.Hash("ProvideValue"))
            .Distinct()]);

    [GeneratedRegex(@"\w+")]
    private static partial Regex IdentifierPattern();

    /// <summary>アセンブリに埋め込むリソースの束を、内容が変わっていれば作り直す。</summary>
    public bool TryUpdateResources(string projectDirectory, Action<CompileError> onError)
    {
        string fingerprint = GetInputsFingerprint();
        if (fingerprint == _resourcesFingerprint && File.Exists(model.ResourcesOutput))
        {
            return true;
        }

        ITaskItem[] resources = [.. model.Resources.Select(x =>
        {
            // タスクは ItemSpec をそのままアセットの名前に使うので、相対パスで渡す必要がある
            var item = new TaskItem(Path.GetRelativePath(projectDirectory, x.Path));
            item.SetMetadata("Link", x.Link);
            return item;
        })];

        bool succeeded = Execute("Avalonia.Build.Tasks.GenerateAvaloniaResourcesTask", onError, new()
        {
            ["Root"] = projectDirectory,
            ["Resources"] = resources,
            ["Output"] = model.ResourcesOutput,
            ["ReportImportance"] = "low",
        });
        _resourcesFingerprint = succeeded ? fingerprint : "";
        return succeeded;
    }

    /// <param name="input">C# のコンパイル結果。隣に同名の .pdb が必要。</param>
    /// <param name="output">書き換え後のアセンブリの出力先。</param>
    public bool TryCompile(string input, string output, IEnumerable<string> references, Action<CompileError> onError)
    {
        var assembly = new TaskItem(input);
        assembly.SetMetadata("AvaloniaCompileOutput", output);

        var properties = new Dictionary<string, object>
        {
            ["AssemblyFile"] = assembly,
            ["References"] = references.Select(x => new TaskItem(x)).ToArray<ITaskItem>(),
            ["AnalyzerConfigFiles"] = model.AnalyzerConfigFiles.Select(x => new TaskItem(x)).ToArray<ITaskItem>(),
        };
        foreach ((string name, string value) in model.TaskProperties)
        {
            // 書き出す XAML の場所を組み立てるためだけに使われるので、目印を渡せる
            properties[name] = name == "ProjectDirectory" && paths.UsesTokens ? paths.Normalize(value + Path.DirectorySeparatorChar) : value;
        }

        return Execute("Avalonia.Build.Tasks.CompileAvaloniaXamlTask", onError, properties);
    }

    private bool Execute(string typeName, Action<CompileError> onError, Dictionary<string, object> properties)
    {
        Type type = loader.LoadFromPath(model.TasksAssembly).GetType(typeName, throwOnError: true)!;
        var task = (ITask)Activator.CreateInstance(type)!;
        var engine = new BuildEngine(x => onError(x with { Path = paths.Restore(x.Path) }));
        task.BuildEngine = engine;

        foreach ((string name, object value) in properties)
        {
            if (type.GetProperty(name) is { } property)
            {
                property.SetValue(task, value is string text ? ConvertTo(property.PropertyType, text) : value);
            }
            else if (name is "References" or "AssemblyFile")
            {
                throw new CsliveException(
                    "This version of Avalonia is not supported. Update to 11.3 or later.",
                    "このバージョンの Avalonia には対応していません。11.3 以降に更新してください。");
            }
        }

        bool succeeded = task.Execute();
        if (!succeeded && !engine.HasErrors)
        {
            onError(new CompileError("", 0, 0, 0, "AVLN", _ => UserLanguage.Select("XAML compilation failed.", "XAML のコンパイルに失敗しました。")));
        }

        return succeeded && !engine.HasErrors;
    }

    private static object ConvertTo(Type type, string value)
        => type == typeof(bool) ? value.Equals("true", StringComparison.OrdinalIgnoreCase) : value;

    private static bool IsXaml(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".axaml" or ".xaml" or ".paml";

    private string GetRootElement(string path)
    {
        FileStamp stamp = FileStamp.Get(path);
        if (_rootElements.TryGetValue(path, out var cached) && cached.Stamp == stamp)
        {
            return cached.Element;
        }

        string element = "";
        try
        {
            using XmlReader reader = XmlReader.Create(path);
            element = reader.MoveToContent() == XmlNodeType.Element ? reader.Name : "";
        }
        catch (Exception e) when (e is XmlException or IOException)
        {
            // 書きかけの XAML。詳しいエラーはコンパイル時に出る
        }

        _rootElements[path] = (stamp, element);
        return element;
    }

    /// <summary>タスクから見た MSBuild の代役。エラーの通知だけを受け取る。</summary>
    private sealed class BuildEngine(Action<CompileError> onError) : IBuildEngine
    {
        public bool HasErrors { get; private set; }

        public bool ContinueOnError => false;

        public int LineNumberOfTaskNode => 0;

        public int ColumnNumberOfTaskNode => 0;

        public string ProjectFileOfTaskNode => "";

        public void LogErrorEvent(BuildErrorEventArgs e)
        {
            HasErrors = true;
            string message = e.Message ?? "";
            onError(new CompileError(e.File ?? "", e.LineNumber, e.ColumnNumber, 0, e.Code ?? "AVLN", _ => message));
        }

        public void LogWarningEvent(BuildWarningEventArgs e)
        {
        }

        public void LogMessageEvent(BuildMessageEventArgs e)
        {
        }

        public void LogCustomEvent(CustomBuildEventArgs e)
        {
        }

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs)
            => throw new NotSupportedException();
    }
}
