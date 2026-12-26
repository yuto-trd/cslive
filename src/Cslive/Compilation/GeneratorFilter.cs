using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Cslive.Compilation;

/// <summary>
/// SDK に付属するソースジェネレーターのうち、そのプロジェクトでは何も生成しないものを見分ける。
/// 既定で 10 個近くが渡されるが、読み込むだけで 0.2 秒ほどかかるので、使わないものは読み込まない。
/// </summary>
internal static class GeneratorFilter
{
    // アセンブリの名前と、それが処理する属性。どの属性もソースに現れなければ、出力は必ず空になる
    private static readonly Dictionary<string, string[]> s_attributes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Text.Json.SourceGeneration"] = ["JsonSerializable"],
        ["System.Text.RegularExpressions.Generator"] = ["GeneratedRegex"],
        ["Microsoft.Interop.LibraryImportGenerator"] = ["LibraryImport"],
        ["Microsoft.Interop.ComInterfaceGenerator"] = ["GeneratedComInterface", "GeneratedComClass"],
        ["Microsoft.Interop.JavaScript.JSImportGenerator"] = ["JSImport", "JSExport"],
        ["Microsoft.Extensions.Logging.Generators"] = ["LoggerMessage"],
        ["Microsoft.Extensions.Options.SourceGeneration"] = ["OptionsValidator"],

        // 警告を出すためのもので、コードは生成しない
        ["Microsoft.Interop.SourceGeneration"] = [],
        ["Microsoft.CodeAnalysis.NetAnalyzers"] = [],
        ["Microsoft.CodeAnalysis.CSharp.NetAnalyzers"] = [],
        ["Microsoft.CodeAnalysis.CodeStyle"] = [],
        ["Microsoft.CodeAnalysis.CSharp.CodeStyle"] = [],
        ["Microsoft.AspNetCore.App.Analyzers"] = [],
        ["Microsoft.AspNetCore.App.CodeFixes"] = [],
        ["Microsoft.AspNetCore.Components.Analyzers"] = [],
    };

    public static string[] Select(IEnumerable<string> analyzers, IEnumerable<SyntaxTree> sources, IEnumerable<string> additionalFiles)
    {
        string[] attributes = [.. s_attributes.Values.SelectMany(x => x)];
        var used = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        Parallel.ForEach(sources, x =>
        {
            string text = x.GetText().ToString();
            foreach (string attribute in attributes.Where(y => text.Contains(y, StringComparison.Ordinal)))
            {
                used[attribute] = true;
            }
        });
        bool hasRazor = additionalFiles.Any(x => Path.GetExtension(x).ToLowerInvariant() is ".razor" or ".cshtml");
        return [.. analyzers.Where(IsNeeded)];

        bool IsNeeded(string path)
            => s_attributes.TryGetValue(Path.GetFileNameWithoutExtension(path), out string[]? triggers)
                ? triggers.Any(used.ContainsKey)
                : hasRazor || !path.Contains("Microsoft.NET.Sdk.Razor", StringComparison.Ordinal);
    }
}
