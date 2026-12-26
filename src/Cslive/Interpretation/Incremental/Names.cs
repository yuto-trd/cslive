using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cslive.Interpretation.Incremental;

/// <summary>
/// コードに現れる名前を 32 ビットに縮めて扱う。違う名前が同じ値になっても、余計に変換し直すだけで害はない。
/// </summary>
internal static class Names
{
    // 名前を書かずにメンバーを使う構文を表す、目印の名前
    private const string ForEach = "<foreach>";
    private const string Using = "<using>";
    private const string Await = "<await>";
    private const string Deconstruct = "<deconstruct>";
    private const string Add = "<add>";
    private const string Index = "<index>";
    private const string Query = "<query>";
    private const string Interpolate = "<interpolate>";
    private const string LockScope = "<lock>";
    private const string ImplicitNew = "<new>";

    // 名前を書かずに使われることのあるメンバー
    private static readonly Dictionary<string, string[]> s_implicitUses = new(StringComparer.Ordinal)
    {
        ["GetEnumerator"] = [ForEach], ["MoveNext"] = [ForEach], ["Current"] = [ForEach],
        ["GetAsyncEnumerator"] = [ForEach], ["MoveNextAsync"] = [ForEach],
        ["Dispose"] = [Using, ForEach], ["DisposeAsync"] = [Using, ForEach],
        ["GetAwaiter"] = [Await], ["IsCompleted"] = [Await], ["GetResult"] = [Await], ["OnCompleted"] = [Await], ["UnsafeOnCompleted"] = [Await],
        ["Deconstruct"] = [Deconstruct],
        ["Add"] = [Add], ["Create"] = [Add],
        ["Count"] = [Index], ["Length"] = [Index], ["Slice"] = [Index],
        ["Select"] = [Query], ["SelectMany"] = [Query], ["Where"] = [Query], ["Join"] = [Query], ["GroupJoin"] = [Query], ["GroupBy"] = [Query],
        ["OrderBy"] = [Query], ["OrderByDescending"] = [Query], ["ThenBy"] = [Query], ["ThenByDescending"] = [Query], ["Cast"] = [Query],
        ["AppendLiteral"] = [Interpolate], ["AppendFormatted"] = [Interpolate], ["ToStringAndClear"] = [Interpolate],
        ["EnterScope"] = [LockScope],
    };

    /// <summary>FNV-1a。プロセスをまたいで保存するので、実行ごとに変わる string.GetHashCode は使えない。</summary>
    public static uint Hash(ReadOnlySpan<char> name)
    {
        uint hash = 2166136261;
        foreach (char c in name)
        {
            hash = (hash ^ c) * 16777619;
        }

        return hash;
    }

    /// <summary>メンバーが変わったときに、影響を受けるコードを探すための名前。</summary>
    public static uint[] ForMember(string name)
        => s_implicitUses.TryGetValue(name, out string[]? uses) ? [Hash(name), .. uses.Select(x => Hash(x))] : [Hash(name)];

    /// <summary>補間文字列ハンドラーのコンストラクターは、`$"..."` を渡すだけで呼び出される。</summary>
    public static uint[] ForConstructor(string typeName)
        => typeName.Contains("Handler", StringComparison.Ordinal)
            ? [ForCreation(typeName), Hash(ImplicitNew), Hash(Interpolate)]
            : [ForCreation(typeName), Hash(ImplicitNew)];

    public static uint ForCreation(string typeName) => Hash($"new {typeName}");

    public static uint[] ForIndexer() => [Hash(Index)];

    /// <summary>レコードなどのプライマリコンストラクター。引数は、プロパティか隠れたフィールドになる。</summary>
    public static uint[] ForPrimaryConstructor(string typeName, IEnumerable<string> parameters)
        => [.. ForConstructor(typeName), Hash(Deconstruct), .. parameters.Select(x => Hash(x))];

    /// <summary>`FooAttribute` は `[Foo]` とも書ける。</summary>
    public static uint[] ForType(string name)
        => name.EndsWith("Attribute", StringComparison.Ordinal) ? [Hash(name), Hash(name.AsSpan(0, name.Length - "Attribute".Length))] : [Hash(name)];

    /// <summary>型を継承または実装している宣言の目印。抽象メンバーを加えると、そのメンバーの名前が書かれていない派生型にも影響する。</summary>
    public static uint ForDerivation(string typeName) => Hash($": {typeName}");

    /// <summary>識別子として書かれている名前。</summary>
    public static IEnumerable<uint> GetIdentifiers(SyntaxNode node)
        => node.DescendantTokens().Where(x => x.IsKind(SyntaxKind.IdentifierToken)).Select(x => Hash(x.ValueText));

    /// <summary>構文が使っている名前を加える。名前を書かずに使うものは、構文から判断して目印を加える。</summary>
    public static void AddUsed(HashSet<uint> names, SyntaxNodeOrToken item)
    {
        if (item.AsNode() is { } node)
        {
            foreach (string use in GetImplicitUses(node))
            {
                names.Add(Hash(use));
            }
        }
        else if (item.IsKind(SyntaxKind.IdentifierToken))
        {
            names.Add(Hash(item.AsToken().ValueText));
        }
    }

    public static string GetRightmostName(TypeSyntax? type) => type switch
    {
        SimpleNameSyntax x => x.Identifier.ValueText,
        QualifiedNameSyntax x => x.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax x => x.Name.Identifier.ValueText,
        NullableTypeSyntax x => GetRightmostName(x.ElementType),
        _ => "",
    };

    private static string[] GetImplicitUses(SyntaxNode node) => node switch
    {
        ForEachVariableStatementSyntax => [ForEach, Await, Deconstruct],
        CommonForEachStatementSyntax => [ForEach, Await],
        UsingStatementSyntax => [Using, Await],
        LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 } => [Using, Await],
        AwaitExpressionSyntax => [Await],
        ParenthesizedVariableDesignationSyntax or TupleExpressionSyntax or PositionalPatternClauseSyntax => [Deconstruct],
        InitializerExpressionSyntax or CollectionExpressionSyntax => [Add],
        ElementAccessExpressionSyntax or ElementBindingExpressionSyntax or ImplicitElementAccessSyntax or RangeExpressionSyntax or ListPatternSyntax => [Index],
        QueryExpressionSyntax => [Query],
        InterpolatedStringExpressionSyntax => [Interpolate],
        LockStatementSyntax => [LockScope],
        ImplicitObjectCreationExpressionSyntax => [ImplicitNew],
        ObjectCreationExpressionSyntax x => [$"new {GetRightmostName(x.Type)}"],

        // 基底型のコンストラクターは、書かなくても呼び出される
        BaseTypeSyntax x => [$"new {GetRightmostName(x.Type)}", $": {GetRightmostName(x.Type)}"],
        AttributeSyntax x => [$"new {GetRightmostName(x.Name)}", $"new {GetRightmostName(x.Name)}Attribute"],
        _ => [],
    };
}
