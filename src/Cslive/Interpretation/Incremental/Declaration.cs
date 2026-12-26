using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Interpretation.Incremental;

internal enum DeclarationKind : byte
{
    /// <summary>名前を通して使われるもの (メソッド、プロパティ、フィールドなど)。</summary>
    Member,

    /// <summary>宣言した型の名前を書かずに使われるもの (拡張メソッドと、using の別名)。</summary>
    Unowned,

    /// <summary>型の宣言。基底型や制約、演算子など、型の性質を決めるものを含む。</summary>
    Type,

    /// <summary>名前しか書かれていない型の宣言と、名前空間。同じものの宣言が、ほかのファイルにもあるかもしれない。</summary>
    TypePart,

    /// <summary>global using など、名前からは影響範囲が分からないもの。</summary>
    Global,
}

/// <summary>ファイルや参照アセンブリに含まれる 1 つの宣言。</summary>
/// <param name="Owner">宣言した型。型そのものの宣言では、その型自身。</param>
/// <param name="Key">同じ宣言かどうかを見分ける名前。オーバーロードは 1 つにまとめる。</param>
/// <param name="Hash">宣言の内容。使う側に影響しない初期化子などは含まない。</param>
/// <param name="Names">変わったときに、影響を受けるコードを探すための名前。</param>
/// <param name="Types">宣言の中で使っている型の名前。</param>
/// <param name="Values">定数や省略可能な引数の既定値などで使っている名前。</param>
internal sealed record Declaration(string Owner, string Key, DeclarationKind Kind, uint Hash, uint[] Names, uint[] Types, uint[] Values)
{
    /// <summary>名前空間が増えると、同じ名前の型より優先して見つかるようになることがある。途中の名前空間も含めて、型と同じように扱う。</summary>
    public static IEnumerable<Declaration> ForNamespace(string name)
    {
        string[] parts = name.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            string path = $"namespace {string.Join('.', parts.Take(i + 1))}";
            yield return new Declaration(path, path, DeclarationKind.TypePart, 0, [Incremental.Names.Hash(parts[i])], [], []);
        }
    }
}

/// <summary>1 つのファイル (または参照アセンブリ) の宣言の一覧。</summary>
/// <param name="Overrides">
/// using の別名と、名前空間の中の using をまとめた値。変わると、宣言の中の型名が別の型を指すようになることがある。
/// ファイルの先頭にある普通の using は、ほかで見つからない名前にしか使われないので、増減してもエラーになるだけで意味は変わらない。
/// </param>
internal sealed record DeclarationSet(uint Overrides, Declaration[] Declarations)
{
    public static DeclarationSet Empty { get; } = new(0, []);

    public static DeclarationSet Merge(uint overrides, IEnumerable<Declaration> declarations)
        => new(overrides, [.. declarations.GroupBy(x => (x.Key, x.Kind)).Select(x => x.Count() == 1 ? x.First() : new Declaration(
            x.First().Owner,
            x.Key.Key,
            x.Key.Kind,
            x.Aggregate(0u, (sum, y) => unchecked(sum + y.Hash)),
            [.. x.SelectMany(y => y.Names).Distinct()],
            [.. x.SelectMany(y => y.Types).Distinct()],
            [.. x.SelectMany(y => y.Values).Distinct()]))]);
}

/// <summary>ソースファイルから宣言を取り出す。</summary>
internal sealed class DeclarationReader
{
    private readonly TextSpan[] _bodies;
    private readonly List<Declaration> _declarations = [];

    private DeclarationReader(IEnumerable<MethodBody> bodies) => _bodies = [.. bodies.Select(x => x.Span)];

    public static DeclarationSet Read(SyntaxTree tree, IEnumerable<MethodBody> bodies)
    {
        var unit = (CompilationUnitSyntax)tree.GetRoot();
        var reader = new DeclarationReader(bodies);
        reader.ReadMembers(unit.Members, "", "");
        return DeclarationSet.Merge(reader.ReadUsings(unit), reader._declarations);
    }

    /// <returns>名前の解決で優先される using をまとめた値。</returns>
    private uint ReadUsings(CompilationUnitSyntax unit)
    {
        uint overrides = 0;
        foreach (UsingDirectiveSyntax directive in unit.DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
        {
            uint hash = GetHash(directive.DescendantTokens());
            if (directive.GlobalKeyword.RawKind != 0)
            {
                _declarations.Add(new Declaration("", directive.ToString(), DeclarationKind.Global, hash, [], [], []));
            }

            if (directive.Alias is not null || directive.Parent is BaseNamespaceDeclarationSyntax)
            {
                overrides = unchecked(overrides * 31 + hash);
            }

            if (directive.Alias is { Name.Identifier.ValueText: var alias })
            {
                string target = Names.GetRightmostName(directive.NamespaceOrType);
                _declarations.Add(new Declaration(
                    "",
                    $"using {alias}",
                    DeclarationKind.Unowned,
                    hash,
                    [Names.Hash(alias), Names.ForCreation(alias), Names.ForDerivation(alias)],
                    [.. Names.GetIdentifiers(directive.NamespaceOrType).Distinct()],
                    [Names.ForCreation(target), Names.ForDerivation(target)]));
            }
        }

        return overrides;
    }

    private void ReadMembers(IEnumerable<MemberDeclarationSyntax> members, string owner, string typeName)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax x:
                    string path = owner + string.Join('.', x.Name.DescendantTokens().Where(y => y.IsKind(SyntaxKind.IdentifierToken)).Select(y => y.ValueText));
                    _declarations.AddRange(Declaration.ForNamespace(path));
                    ReadMembers(x.Members, $"{path}.", "");
                    break;
                case EnumDeclarationSyntax x:
                    // 途中に値を足すと後ろの値もずれるので、全体を 1 つの宣言とみなす
                    AddType(owner, x.Identifier.ValueText, 0, isPlain: x.BaseList is null, x.BaseList?.DescendantTokens() ?? []);
                    Add($"{owner}{x.Identifier.ValueText}", "", DeclarationKind.Member, x, [.. x.Members.SelectMany(y => Names.ForMember(y.Identifier.ValueText))], hasValues: true);
                    break;
                case DelegateDeclarationSyntax x:
                    AddType(owner, x.Identifier.ValueText, x.Arity, isPlain: false, x.DescendantTokens());
                    break;
                case ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax or RecordDeclarationSyntax:
                    ReadType((TypeDeclarationSyntax)member, owner);
                    break;
                case BaseFieldDeclarationSyntax x:
                    foreach (VariableDeclaratorSyntax variable in x.Declaration.Variables)
                    {
                        bool isConstant = x.Modifiers.Any(SyntaxKind.ConstKeyword);
                        Add(owner, variable.Identifier.ValueText, DeclarationKind.Member, x, GetNames(x, variable.Identifier), isConstant);
                    }

                    break;
                case MethodDeclarationSyntax x:
                    bool isExtension = x.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true;
                    Add(owner, x.Identifier.ValueText, isExtension ? DeclarationKind.Unowned : DeclarationKind.Member, x, Names.ForMember(x.Identifier.ValueText));
                    break;
                case PropertyDeclarationSyntax x:
                    Add(owner, x.Identifier.ValueText, DeclarationKind.Member, x, GetNames(x, x.Identifier));
                    break;
                case EventDeclarationSyntax x:
                    Add(owner, x.Identifier.ValueText, DeclarationKind.Member, x, Names.ForMember(x.Identifier.ValueText));
                    break;
                case IndexerDeclarationSyntax x:
                    Add(owner, "[]", DeclarationKind.Member, x, Names.ForIndexer());
                    break;
                case ConstructorDeclarationSyntax x when !x.Modifiers.Any(SyntaxKind.StaticKeyword):
                    Add(owner, "()", DeclarationKind.Member, x, Names.ForConstructor(typeName));
                    break;
                case ConstructorDeclarationSyntax or DestructorDeclarationSyntax or GlobalStatementSyntax:
                    // ほかのコードからは使われない
                    break;
                case OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax:
                    // 名前を書かずに使われるので、型そのものが変わったものとして扱う
                    Add(owner, member.Kind().ToString(), DeclarationKind.Type, member, Names.ForType(typeName));
                    break;
                default:
                    // 拡張ブロックなど
                    Add(owner, member.Kind().ToString(), DeclarationKind.Global, member, []);
                    break;
            }
        }

        // required の付いたメンバーは、値を指定していないすべての `new` をエラーにする
        uint[] GetNames(MemberDeclarationSyntax member, SyntaxToken name) => member.Modifiers.Any(SyntaxKind.RequiredKeyword)
            ? [.. Names.ForMember(name.ValueText), .. Names.ForConstructor(typeName)]
            : Names.ForMember(name.ValueText);
    }

    private void ReadType(TypeDeclarationSyntax type, string owner)
    {
        string name = type.Identifier.ValueText;
        bool isPlain = type.AttributeLists.Count == 0 && type.BaseList is null && type.ConstraintClauses.Count == 0;
        IEnumerable<SyntaxToken> header = type.AttributeLists.SelectMany(x => x.DescendantTokens())
            .Concat(type.Modifiers.Where(x => !x.IsKind(SyntaxKind.PartialKeyword)))
            .Append(type.Keyword)
            .Concat(type is RecordDeclarationSyntax record ? [record.ClassOrStructKeyword] : [])
            .Concat(type.TypeParameterList?.DescendantTokens() ?? [])

            // 基底型のコンストラクターに渡す引数は、使う側には影響しない
            .Concat(type.BaseList?.DescendantTokens(x => x is not ArgumentListSyntax) ?? [])
            .Concat(type.ConstraintClauses.SelectMany(x => x.DescendantTokens()));
        string path = AddType(owner, name, type.Arity, isPlain, header);
        if (type.ParameterList is { } parameters)
        {
            Add(path, "()", DeclarationKind.Member, parameters, Names.ForPrimaryConstructor(name, parameters.Parameters.Select(x => x.Identifier.ValueText)));
        }

        ReadMembers(type.Members, $"{path}+", name);
    }

    private string AddType(string owner, string name, int arity, bool isPlain, IEnumerable<SyntaxToken> header)
    {
        string path = arity == 0 ? owner + name : $"{owner}{name}`{arity}";
        SyntaxToken[] tokens = [.. header];
        _declarations.Add(new Declaration(
            path,
            path,
            isPlain ? DeclarationKind.TypePart : DeclarationKind.Type,
            GetHash(tokens),
            Names.ForType(name),
            [.. tokens.Where(x => x.IsKind(SyntaxKind.IdentifierToken)).Select(x => Names.Hash(x.ValueText)).Distinct()],
            []));
        return path;
    }

    /// <param name="hasValues">初期化子の値が、使う側に埋め込まれる (定数と列挙型)。</param>
    private void Add(string owner, string name, DeclarationKind kind, SyntaxNode node, uint[] names, bool hasValues = false)
    {
        // `private int x = 1;` の `= 1` は、殻の中で実行されるだけで、使う側には影響しない。引数の既定値は使う側に埋め込まれる
        bool IsVisible(SyntaxNode x) => hasValues || x is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax or PropertyDeclarationSyntax };
        SyntaxToken[] tokens = [.. node.DescendantTokens(IsVisible).Where(x => !IsInsideBody(x))];
        _declarations.Add(new Declaration(
            owner.TrimEnd('+'),
            $"{owner}|{name}",
            kind,
            GetHash(tokens),
            names,
            [.. tokens.Where(x => x.IsKind(SyntaxKind.IdentifierToken)).Select(x => Names.Hash(x.ValueText)).Distinct()],
            [.. node.DescendantNodes(IsVisible).Where(x => x is EqualsValueClauseSyntax or AttributeArgumentListSyntax && IsVisible(x) && !IsInsideBody(x.GetFirstToken()))
                .SelectMany(Names.GetIdentifiers).Distinct()]));
    }

    private bool IsInsideBody(SyntaxToken token)
    {
        int index = Array.BinarySearch(_bodies, token.Span, Comparer<TextSpan>.Create((x, y) => x.Start.CompareTo(y.Start)));
        index = index < 0 ? ~index - 1 : index;
        return index >= 0 && _bodies[index].Contains(token.SpanStart);
    }

    private static uint GetHash(IEnumerable<SyntaxToken> tokens)
    {
        uint hash = 2166136261;
        foreach (SyntaxToken token in tokens)
        {
            hash = (hash ^ Names.Hash(token.Text)) * 16777619;
        }

        return hash;
    }
}
