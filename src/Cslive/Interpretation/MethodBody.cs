using System.Security.Cryptography;
using System.Text;
using Cslive.Interpretation.Incremental;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Interpretation;

/// <summary>構文の上で見つかる、メソッドやアクセサーの本体。</summary>
/// <param name="Declaration">メソッドやプロパティの宣言。トップレベルのコードではファイル全体。</param>
/// <param name="Body">意味解析の対象にする構文。</param>
/// <param name="Span">本体の範囲。殻では、この部分だけを別のコードに置き換える。</param>
internal sealed record MethodBody(SyntaxNode Declaration, SyntaxNode Body, TextSpan Span)
{
    public bool IsIterator => Body.DescendantNodes(x => x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).Any(x => x is YieldStatementSyntax);

    /// <summary>ファイルの中の本体を、書かれた順に列挙する。本体だけを編集しても順番は変わらないので、そのまま番号として使える。</summary>
    public static List<MethodBody> Find(SyntaxTree tree)
    {
        List<MethodBody> bodies = [];
        SyntaxNode root = tree.GetRoot();
        if (root is CompilationUnitSyntax unit && unit.Members.OfType<GlobalStatementSyntax>().ToArray() is { Length: > 0 } statements)
        {
            bodies.Add(new MethodBody(unit, unit, TextSpan.FromBounds(statements[0].SpanStart, statements[^1].Span.End)));
        }

        foreach (SyntaxNode node in root.DescendantNodes(IsContainer))
        {
            if (TryCreate(node) is { } body)
            {
                bodies.Add(body);
            }
        }

        return bodies;
    }

    /// <summary>ファイルの宣言部分を要約する。本体の編集やコメントの変更では変わらない。</summary>
    /// <returns>宣言部分で使っている名前。</returns>
    public static uint[] ReadSurface(IncrementalHash hash, SyntaxTree tree, IReadOnlyList<MethodBody> bodies)
    {
        HashSet<uint> names = [];
        int next = 0;
        foreach (SyntaxNodeOrToken item in tree.GetRoot().DescendantNodesAndTokensAndSelf(x => !IsInsideBody(x)))
        {
            if (IsInsideBody(item))
            {
                continue;
            }

            Names.AddUsed(names, item);
            if (item.IsToken)
            {
                AddText(hash, item.AsToken().Text);
            }
        }

        if (bodies.FirstOrDefault() is { Declaration: CompilationUnitSyntax unit })
        {
            // トップレベルのコードに await や値を返す return があるかどうかで、Main の戻り値の型が変わる
            IEnumerable<SyntaxNode> nodes = unit.Members.OfType<GlobalStatementSyntax>()
                .SelectMany(x => x.DescendantNodes(y => y is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)));
            bool isAsync = nodes.Any(x => x is AwaitExpressionSyntax || x.ChildTokens().Any(y => y.IsKind(SyntaxKind.AwaitKeyword)));
            bool hasResult = nodes.Any(x => x is ReturnStatementSyntax { Expression: not null });
            AddText(hash, $"{isAsync} {hasResult}");
        }

        // 宣言の型が null を許すかどうかは、ソースジェネレーターの出力に影響する
        for (DirectiveTriviaSyntax? directive = tree.GetRoot().GetFirstDirective(); directive is not null; directive = directive.GetNextDirective())
        {
            if (directive is NullableDirectiveTriviaSyntax)
            {
                AddText(hash, directive.ToString());
            }
        }

        return [.. names.Order()];

        // 構文を前から順にたどるので、調べる本体も順に進めればよい
        bool IsInsideBody(SyntaxNodeOrToken item)
        {
            while (next < bodies.Count && bodies[next].Span.End <= item.SpanStart)
            {
                next++;
            }

            return next < bodies.Count && bodies[next].Span.Contains(item.Span);
        }
    }

    /// <summary>すべての本体を空にしたソース。行の位置もわざとずらす。</summary>
    public static SyntaxTree RemoveBodies(SyntaxTree tree, CancellationToken cancellationToken)
    {
        SourceText text = tree.GetText(cancellationToken);
        IEnumerable<TextChange> changes = Find(tree).Select(x => new TextChange(x.Span, x switch
        {
            { Declaration: CompilationUnitSyntax } => "\n;",
            _ when text[x.Span.Start] == '{' => "{\n}",
            _ => "=>\nthrow null!;",
        }));
        return CSharpSyntaxTree.ParseText(text.WithChanges(changes), (CSharpParseOptions)tree.Options, tree.FilePath, cancellationToken);
    }

    /// <summary>本体を、例外を投げるだけのものに替えたソース。必要なのは宣言だけでも、最後までコンパイルしなければならない場合に使う。</summary>
    public static SyntaxTree StubBodies(SyntaxTree tree, CancellationToken cancellationToken)
    {
        SourceText text = tree.GetText(cancellationToken);
        TextChange[] changes = [.. Find(tree).Where(x => !x.DeclaresFields()).Select(x => new TextChange(x.Span, x switch
        {
            { Declaration: CompilationUnitSyntax } => ";",
            _ when text[x.Span.Start] == '{' => x.IsIterator ? "{ throw null!; yield break; }" : "{ throw null!; }",
            _ => "=> throw null!;",
        }))];
        return changes.Length == 0 ? tree
            : CSharpSyntaxTree.ParseText(text.WithChanges(changes), (CSharpParseOptions)tree.Options, tree.FilePath, cancellationToken);
    }

    /// <summary>`field` やプライマリコンストラクターの引数を使っていて、本体があることで型にフィールドが増えるか。</summary>
    private bool DeclaresFields() => GetPrimaryConstructorNames().Any() || Body.DescendantTokens().Any(x => x.ValueText == "field");

    /// <summary>変換の結果を左右する名前。本体のほか、宣言の中の型や、このメソッドを含む型の名前も含む。</summary>
    public uint[] GetUsedNames()
    {
        HashSet<uint> names = [];
        IEnumerable<SyntaxNode> nodes = Declaration.FirstAncestorOrSelf<BasePropertyDeclarationSyntax>() switch
        {
            IndexerDeclarationSyntax x => [Body, x.Type, x.ParameterList],
            { } x => [Body, x.Type],
            null => [Body],
        };
        foreach (SyntaxNodeOrToken item in nodes.SelectMany(x => x.DescendantNodesAndTokensAndSelf()))
        {
            Names.AddUsed(names, item);
        }

        // `this` や、基底型のメンバーは、型の名前を書かなくても使える
        names.UnionWith(Declaration.Ancestors().OfType<TypeDeclarationSyntax>().Select(x => Names.Hash(x.Identifier.ValueText)));
        return [.. names.Order()];
    }

    /// <summary>編集の前後で同じメソッドかどうかを見分けるための、宣言の内容。本体やファイル内での位置は含まない。</summary>
    public string GetKey()
    {
        IEnumerable<string> path = Declaration.AncestorsAndSelf().Reverse().Select(x => x switch
        {
            BaseNamespaceDeclarationSyntax y => y.Name.ToString(),
            TypeDeclarationSyntax y => $"{y.Identifier.ValueText}`{y.Arity}",
            MethodDeclarationSyntax y => $"{y.ExplicitInterfaceSpecifier}{y.Identifier.ValueText}`{y.Arity}{GetText(y.ParameterList)}",
            BaseMethodDeclarationSyntax y => $"{y.Kind()}{GetText(y.ParameterList)}",
            PropertyDeclarationSyntax y => $"{y.ExplicitInterfaceSpecifier}{y.Identifier.ValueText}",
            EventDeclarationSyntax y => $"{y.ExplicitInterfaceSpecifier}{y.Identifier.ValueText}",
            IndexerDeclarationSyntax y => $"{y.ExplicitInterfaceSpecifier}{GetText(y.ParameterList)}",
            AccessorDeclarationSyntax y => y.Keyword.ValueText,
            _ => "",
        });
        return string.Join('.', path.Where(x => x.Length > 0));

        static string GetText(SyntaxNode node) => string.Join(' ', node.DescendantTokens().Select(x => x.Text));
    }

    /// <summary>本体で使われていそうな、プライマリコンストラクターの引数。使うかどうかで型のフィールドが変わる。</summary>
    public IEnumerable<string> GetPrimaryConstructorNames()
    {
        ParameterListSyntax? parameters = Declaration.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.ParameterList;
        if (parameters is null)
        {
            return [];
        }

        HashSet<string> names = [.. parameters.Parameters.Select(x => x.Identifier.ValueText)];
        return Body.DescendantTokens().Select(x => x.ValueText).Where(names.Contains).Distinct();
    }

    public static void AddText(IncrementalHash hash, string text)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(text));
        hash.AppendData([0]);
    }

    private static bool IsContainer(SyntaxNode node)
        => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or BasePropertyDeclarationSyntax or AccessorListSyntax;

    private static MethodBody? TryCreate(SyntaxNode node)
    {
        switch (node)
        {
            // 静的コンストラクターとファイナライザーは CLR が特別に扱うので、そのまま残す
            case DestructorDeclarationSyntax:
            case ConstructorDeclarationSyntax constructor when constructor.Modifiers.Any(SyntaxKind.StaticKeyword):
                return null;
            case BaseMethodDeclarationSyntax x:
                return Create(x, x, x.Body, x.ExpressionBody, x.SemicolonToken);
            case AccessorDeclarationSyntax x when !UsesFieldKeyword(x):
                return Create(x, x, x.Body, x.ExpressionBody, x.SemicolonToken);
            case PropertyDeclarationSyntax { ExpressionBody: { } arrow } x when !UsesFieldKeyword(arrow):
                return Create(x, arrow, null, arrow, x.SemicolonToken);
            case IndexerDeclarationSyntax { ExpressionBody: { } arrow } x:
                return Create(x, arrow, null, arrow, x.SemicolonToken);
            default:
                return null;
        }
    }

    private static MethodBody? Create(SyntaxNode declaration, SyntaxNode node, BlockSyntax? block, ArrowExpressionClauseSyntax? arrow, SyntaxToken semicolon)
        => block is not null ? new MethodBody(declaration, node, block.Span)
            : arrow is not null ? new MethodBody(declaration, node, TextSpan.FromBounds(arrow.SpanStart, semicolon.Span.End))
            : null;

    /// <summary>`field` キーワードを使うアクセサーがあるかどうかで、隠れたフィールドの有無が変わる。そのようなアクセサーは残す。</summary>
    private static bool UsesFieldKeyword(SyntaxNode node) => node.DescendantTokens().Any(x => x.Text == "field");
}
