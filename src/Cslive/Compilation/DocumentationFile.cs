using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Compilation;

/// <summary>
/// GenerateDocumentationFile を指定したプロジェクトの XML ドキュメント。
/// Roslyn に出力させるとメソッドの本体までコンパイルすることになるので、型とメンバーごとの内容を取り出して、同じ形に並べる。
/// </summary>
internal static class DocumentationFile
{
    private const string Indent = "        ";

    /// <param name="assemblyName">ファイルの先頭に書かれるアセンブリの名前。</param>
    public static byte[] Create(CSharpCompilation compilation, string assemblyName, CancellationToken cancellationToken)
    {
        List<ISymbol> symbols = [];
        AddMembers(compilation.SourceModule.GlobalNamespace, symbols);
        IEnumerable<string> members = symbols
            .AsParallel().AsOrdered().WithCancellation(cancellationToken)
            .Select(x => x.GetDocumentationCommentXml(expandIncludes: true, cancellationToken: cancellationToken) ?? "")
            .Where(x => x.Length > 0);

        // コンパイラと同じく、改行は OS に合わせる
        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\"?>").AppendLine("<doc>")
            .AppendLine("    <assembly>").AppendLine($"        <name>{assemblyName}</name>").AppendLine("    </assembly>")
            .AppendLine("    <members>");
        foreach (string member in members)
        {
            foreach (string line in member.TrimEnd('\r', '\n').Split('\n'))
            {
                builder.Append(Indent).AppendLine(line.TrimEnd('\r'));
            }
        }

        builder.AppendLine("    </members>").AppendLine("</doc>");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static void AddMembers(INamespaceOrTypeSymbol container, List<ISymbol> symbols)
    {
        foreach (ISymbol member in container.GetMembers())
        {
            if (member is not INamespaceSymbol)
            {
                symbols.Add(member);
            }

            if (member is INamespaceOrTypeSymbol inner)
            {
                AddMembers(inner, symbols);
            }
        }
    }

    /// <summary>ドキュメントのコメントだけを表す値。宣言が同じなら、この値が同じ間は作り直さなくてよい。</summary>
    public static byte[] HashComments(SourceText text)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string content = text.ToString();
        ReadOnlySpan<char> rest = content;
        while (rest.IndexOf('/') is >= 0 and var start)
        {
            // 文字列の中にある目印なども拾うが、作り直す回数が増えるだけで、結果は変わらない
            rest = rest[start..];
            int length = rest.StartsWith("///") ? rest.IndexOfAny('\r', '\n')
                : rest.StartsWith("/**") ? rest.IndexOf("*/")
                : 1;
            length = length < 0 ? rest.Length : length;
            if (length > 1)
            {
                hash.AppendData(MemoryMarshal.AsBytes(rest[..length]));
                hash.AppendData("\n"u8);
            }

            rest = rest[Math.Max(length, 1)..];
        }

        return hash.GetHashAndReset();
    }
}
