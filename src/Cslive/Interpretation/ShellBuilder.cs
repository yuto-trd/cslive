using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Interpretation;

/// <summary>解釈実行するメソッド。</summary>
/// <param name="Facades">このメソッドの中のラムダのために、一緒に宣言するクラス。</param>
internal sealed record InterpretedBody(int Id, IMethodSymbol Symbol, MethodBody Source, string Facades);

/// <summary>
/// 利用者のコードから「殻」を作る。型やメソッドの宣言はそのまま残し、解釈実行するメソッドの本体だけを
/// エンジンの呼び出しに差し替えたもので、CLR からは普通のアセンブリに見える。
/// </summary>
internal static partial class ShellBuilder
{
    /// <summary>エンジンとの橋渡しに使う、入れ子のクラスの名前。</summary>
    private const string SlotsName = "__cslive";

    /// <summary>ラムダの窓口になるクラスの名前。後ろに、メソッドの番号と、その中での通し番号が付く。</summary>
    public const string FacadePrefix = SlotsName + "_L";

    private const string Engine = "global::Cslive.Runtime.";

    // エンジンが型付きの入口を用意している引数の数 (this を含む)。構造体の this を参照で渡すものも、これに合わせてある
    private const int MaxArguments = 8;

    // 型引数や入れ子の型も省略せずに書く、ソースコードとして有効な型名
    private static readonly SymbolDisplayFormat s_typeFormat = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>本体を差し替えた、殻のソースコードを作る。行番号がずれないように、改行の数は変えない。</summary>
    /// <param name="interpreted">解釈実行するメソッド。それ以外は元のコードのまま残す。</param>
    public static SourceText Build(SyntaxTree tree, IEnumerable<InterpretedBody> interpreted, CancellationToken cancellationToken)
    {
        SourceText text = tree.GetText(cancellationToken);
        List<TextChange> changes = [];
        Dictionary<TypeDeclarationSyntax, StringBuilder> slots = [];
        foreach (InterpretedBody candidate in interpreted)
        {
            string lineBreaks = GetRemainingLines(tree, text, candidate.Source.Span, cancellationToken);
            if (candidate.Source.Declaration is CompilationUnitSyntax unit)
            {
                changes.Add(new TextChange(candidate.Source.Span, BuildEntryPoint(candidate) + lineBreaks));
                changes.Add(new TextChange(new TextSpan(unit.EndOfFileToken.SpanStart, 0), candidate.Facades.Length > 0 ? $"\n{candidate.Facades}\n" : ""));
                continue;
            }

            string stub = BuildStub(candidate, out string declarations);
            changes.Add(new TextChange(
                candidate.Source.Span,
                candidate.Source.Body is ArrowExpressionClauseSyntax ? $"{{ get {stub} }}{lineBreaks}" : stub + lineBreaks));
            if (candidate.Source.Declaration is MethodDeclarationSyntax method && method.Modifiers.FirstOrDefault(x => x.IsKind(SyntaxKind.AsyncKeyword)) is { RawKind: not 0 } modifier)
            {
                changes.Add(new TextChange(modifier.Span, ""));
            }

            declarations += candidate.Facades;
            if (declarations.Length > 0)
            {
                var type = (TypeDeclarationSyntax)candidate.Source.Declaration.Ancestors().First(x => x is TypeDeclarationSyntax);
                if (!slots.TryGetValue(type, out StringBuilder? builder))
                {
                    slots.Add(type, builder = new StringBuilder());
                }

                builder.Append(declarations);
            }
        }

        foreach ((TypeDeclarationSyntax type, StringBuilder declarations) in slots)
        {
            changes.Add(new TextChange(new TextSpan(type.CloseBraceToken.SpanStart, 0), declarations.ToString()));
        }

        return changes.Count == 0 ? text : text.WithChanges(changes.OrderBy(x => x.Span.Start));
    }

    /// <summary>殻のソースコードの位置から、どのメソッドのために書いたコードなのかを調べる。</summary>
    public static int? FindMethodId(Location location, CancellationToken cancellationToken)
        => location.SourceTree?.GetRoot(cancellationToken).FindNode(location.SourceSpan).AncestorsAndSelf()
            .Where(x => x is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                || (x is ClassDeclarationSyntax type && type.Identifier.ValueText.StartsWith(SlotsName, StringComparison.Ordinal)))
            .Select(x => EntryPattern().Match(x.ToString()))
            .FirstOrDefault(x => x.Success) is { } match
                ? int.Parse(match.Groups["id"].ValueSpan, CultureInfo.InvariantCulture)
                : null;

    // 配列の中の入口、個別の入口、ラムダの窓口のどれか
    [GeneratedRegex(SlotsName + @"\.M\[(?<id>\d+)\]|\bM(?<id>\d+)(?:\.| = )|class " + FacadePrefix + @"(?<id>\d+)_")]
    private static partial Regex EntryPattern();

    // ---- 候補の判定 ----

    /// <summary>宣言だけを見て、解釈実行できるメソッドかどうかを判定する。</summary>
    public static bool IsSupported(IMethodSymbol method)
    {
        if (method.ReturnsByRef || method.ReturnsByRefReadonly || method.ReturnType.IsRefLikeType || IsPointer(method.ReturnType)
            || method.ContainingType.IsRefLikeType || method.IsExtern || method.IsVararg
            || method.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface))
        {
            return false;
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.Ref || parameter.Type.IsRefLikeType || IsPointer(parameter.Type))
            {
                return false;
            }

            // 列挙の中止を表す引数は、列挙を始めるときに差し替わる
            if (ReceivesEnumeratorToken(parameter))
            {
                return false;
            }
        }

        // 型引数に ref struct を許すジェネリックメソッドは、値を object に入れられない
        for (INamedTypeSymbol? type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            // 変性のあるインターフェイスの中には、入れ子のクラスを宣言できない
            if (type.TypeParameters.Any(x => x.AllowsRefLikeType || x.Variance != VarianceKind.None))
            {
                return false;
            }
        }

        return !method.TypeParameters.Any(x => x.AllowsRefLikeType)
            && !method.GetAttributes().Any(x => x.AttributeClass?.Name is "UnmanagedCallersOnlyAttribute" or "ModuleInitializerAttribute" or "AsyncMethodBuilderAttribute");
    }

    public static bool IsPointer(ITypeSymbol type)
        => type is IPointerTypeSymbol or IFunctionPointerTypeSymbol || (type is IArrayTypeSymbol array && IsPointer(array.ElementType));

    // ---- 置き換えるコード ----

    /// <summary>型引数のない場所で宣言されたメソッドの入口を、番号の順に並べた配列。モジュールに 1 つだけ作る。</summary>
    public static string BuildTable(int count)
        => $"internal static class {SlotsName} {{ internal static readonly {Engine}InterpretedMethod[] M = {Engine}Interp.GetAll(typeof({SlotsName}), {count}); }}";

    /// <summary>構造体のメソッドで、this を参照で渡し、書き換えられた結果を反映するか。</summary>
    /// <remarks>
    /// readonly struct でも、コンストラクターと init アクセサーは this を書き換えられる (IsReadOnly はそれを除いて判定される)。
    /// async メソッドとイテレーターは写しに対して動くので、書き換えても元の値には影響しない。
    /// </remarks>
    public static bool PassesThisByReference(IMethodSymbol method, bool isIterator)
        => !method.IsStatic && method.ContainingType.IsValueType && !method.IsReadOnly && !method.IsAsync && !isIterator;

    /// <param name="declarations">同じ型の中に加える宣言。</param>
    private static string BuildStub(InterpretedBody candidate, out string declarations)
    {
        IMethodSymbol method = candidate.Symbol;
        var builder = new StringBuilder("{ ");

        // プライマリコンストラクターの引数は、本体で使われていないとフィールドにならない。
        // `_` という名前の引数があると `_ = ...` は代入になってしまうので、値を捨てるだけの変数を宣言する
        foreach (string parameter in GetPrimaryConstructorParameters(candidate))
        {
            builder.Append("if (false) { var __p = ").Append(parameter).Append("; } ");
        }

        if (method.Parameters.Any(x => x.RefKind == RefKind.Out))
        {
            return builder.Append(BuildCallWithOutput(candidate, out declarations)).Append(" }").ToString();
        }

        string entry;
        if (method.IsGenericMethod || IsInsideGenericType(method.ContainingType))
        {
            // 型引数の組ごとに別の入口が必要なので、同じ型引数を持つ入れ物を作る
            string slots = GetSlots(candidate);
            entry = $"{slots}.M{candidate.Id}";
            declarations = BuildSlots(candidate, "");
        }
        else
        {
            entry = $"global::{SlotsName}.M[{candidate.Id}]";
            declarations = "";
        }

        bool byReference = PassesThisByReference(method, candidate.Source.IsIterator);
        List<string> types = [.. method.Parameters.Select(x => GetPassedType(x.Type))];
        List<string> arguments = [.. method.Parameters.Select(GetName)];
        if (!method.IsStatic)
        {
            types.Insert(0, GetPassedType(method.ContainingType));
            arguments.Insert(0, byReference ? "ref this" : "this");
        }

        if (types.Count > MaxArguments)
        {
            return builder.Append(BuildCallWithArray(candidate, entry)).Append(" }").ToString();
        }

        string name = (method.ReturnsVoid ? "Execute" : "Invoke") + (byReference ? "On" : "");
        if (!method.ReturnsVoid)
        {
            types.Add(GetPassedType(method.ReturnType));
        }

        string call = $"{entry}.{name}{(types.Count > 0 ? $"<{string.Join(", ", types)}>" : "")}({string.Join(", ", arguments)})";
        return builder.Append(method.ReturnsVoid ? call : $"return {ConvertResult(call, method.ReturnType)}").Append("; }").ToString();
    }

    /// <summary>
    /// エンジンの入口に渡すときの型。参照型はすべて object にまとめて、コンパイラと CLR が扱う型の数を減らす。
    /// エンジンの Delegates.GetEntryType と同じ規則にすること。
    /// </summary>
    private static string GetPassedType(ITypeSymbol type) => type.IsReferenceType && type is not ITypeParameterSymbol ? "object" : GetTypeName(type);

    // 戻り値の型が正しいことは分かっているので、実行時の確認を省く
    private static string ConvertResult(string value, ITypeSymbol type)
        => GetPassedType(type) != "object" || GetTypeName(type) == "object" ? value
            : $"global::System.Runtime.CompilerServices.Unsafe.As<{GetTypeName(type)}>({value})";

    /// <summary>引数が多すぎて、型付きの入口がない場合の呼び出し。</summary>
    private static string BuildCallWithArray(InterpretedBody candidate, string entry)
    {
        IMethodSymbol method = candidate.Symbol;
        string array = $"object?[] __a = new object?[] {{ {string.Join(", ", method.Parameters.Select(GetName).Prepend("this").Skip(method.IsStatic ? 1 : 0))} }}; ";
        string call = method.ReturnsVoid ? $"{entry}.Call(__a);" : $"return ({GetTypeName(method.ReturnType)}){entry}.Call(__a)!;";
        return PassesThisByReference(method, candidate.Source.IsIterator)
            ? $"{array}try {{ {call} }} finally {{ this = ({GetTypeName(method.ContainingType)})__a[0]!; }}"
            : array + call;
    }

    /// <summary>out 引数を持つメソッドの呼び出し。JIT した後のために、専用のデリゲート型も宣言する。</summary>
    private static string BuildCallWithOutput(InterpretedBody candidate, out string declarations)
    {
        IMethodSymbol method = candidate.Symbol;
        int id = candidate.Id;
        bool byReference = PassesThisByReference(method, candidate.Source.IsIterator);
        string returnType = method.ReturnsVoid ? "void" : GetTypeName(method.ReturnType);
        List<string> parameters = [.. method.Parameters.Select((x, i) => $"{(x.RefKind == RefKind.Out ? "out " : "")}{GetTypeName(x.Type)} p{i}")];
        List<string> arguments = [.. method.Parameters.Select(x => (x.RefKind == RefKind.Out ? "out " : "") + GetName(x))];
        List<string> values = [.. method.Parameters.Select(x => x.RefKind == RefKind.Out ? "null" : GetName(x))];
        if (!method.IsStatic)
        {
            parameters.Insert(0, $"{(byReference ? "ref " : "")}{GetTypeName(method.ContainingType)} self");
            arguments.Insert(0, byReference ? "ref this" : "this");
            values.Insert(0, "this");
        }

        string slots = GetSlots(candidate);
        declarations = BuildSlots(candidate, $"internal delegate {returnType} D{id}({string.Join(", ", parameters)}); internal static D{id}? F{id}; ");
        var builder = new StringBuilder($"if ({slots}.F{id} is {{ }} __f) {{ {(method.ReturnsVoid ? "" : "return ")}__f({string.Join(", ", arguments)}); {(method.ReturnsVoid ? "return; " : "")}}} ");
        List<(string Target, string Type, int Index)> outputs =
            [.. method.Parameters.Where(x => x.RefKind == RefKind.Out).Select(x => (GetName(x), GetTypeName(x.Type), x.Ordinal + (method.IsStatic ? 0 : 1)))];
        if (byReference)
        {
            outputs.Add(("this", GetTypeName(method.ContainingType), 0));
        }

        // 例外で終わった場合も、それまでに書き込まれた値を呼び出し元に見せる。書き込まれていない引数は null のまま
        builder.Append($"object?[] __a = new object?[] {{ {string.Join(", ", values)} }}; bool __ok = false; try {{ ");
        builder.Append(method.ReturnsVoid ? $"{slots}.M{id}.Call(__a); " : $"var __r = ({returnType}){slots}.M{id}.Call(__a)!; ");
        builder.AppendJoin("", outputs.Select(x => $"{x.Target} = ({x.Type})__a[{x.Index}]!; "));
        builder.Append($"__ok = true; {(method.ReturnsVoid ? "" : "return __r; ")}}} finally {{ if (!__ok) {{ ");
        builder.AppendJoin("", outputs.Select(x => $"if (__a[{x.Index}] is not null) {x.Target} = ({x.Type})__a[{x.Index}]!; "));
        return builder.Append("} }").ToString();
    }

    private static bool IsInsideGenericType(INamedTypeSymbol type) => type.Arity > 0 || (type.ContainingType is { } outer && IsInsideGenericType(outer));

    /// <summary>メソッドと同じ型の中に作る、入れ物のクラス。</summary>
    private static string GetSlots(InterpretedBody candidate)
        => candidate.Symbol.IsGenericMethod
            ? $"{SlotsName}_{candidate.Id}<{string.Join(", ", candidate.Symbol.TypeParameters.Select(x => x.Name))}>"
            : SlotsName;

    private static string BuildSlots(InterpretedBody candidate, string members)
    {
        string slots = GetSlots(candidate);
        return $"private static {(candidate.Symbol.IsGenericMethod ? "" : "partial ")}class {slots}{GetConstraints(candidate.Symbol)} "
            + $"{{ {members}internal static readonly {Engine}InterpretedMethod M{candidate.Id} = {Engine}Interp.Get(typeof({slots}), {candidate.Id}); }} ";
    }

    private static string BuildEntryPoint(InterpretedBody candidate)
    {
        IMethodSymbol method = candidate.Symbol;
        string entry = $"global::{SlotsName}.M[{candidate.Id}]";
        return method switch
        {
            { IsAsync: true, ReturnType: INamedTypeSymbol { TypeArguments.Length: 1 } }
                => $"return await global::System.Runtime.CompilerServices.Unsafe.As<global::System.Threading.Tasks.Task<int>>({entry}.Invoke<object, object>(args));",
            { IsAsync: true } => $"await global::System.Runtime.CompilerServices.Unsafe.As<global::System.Threading.Tasks.Task>({entry}.Invoke<object, object>(args));",
            { ReturnsVoid: true } => $"{entry}.Execute<object>(args);",
            _ => $"return {entry}.Invoke<object, int>(args);",
        };
    }

    /// <summary>本体で使われている、プライマリコンストラクターの引数。使うかどうかで型のフィールドが変わる。</summary>
    public static IEnumerable<string> GetPrimaryConstructorParameters(InterpretedBody candidate)
    {
        INamedTypeSymbol type = candidate.Symbol.ContainingType;
        if (candidate.Symbol.IsStatic || candidate.Symbol.MethodKind == MethodKind.Constructor || type.IsRecord
            || type.InstanceConstructors.FirstOrDefault(x => x.DeclaringSyntaxReferences is [var reference] && reference.GetSyntax() is TypeDeclarationSyntax)
                is not { } constructor)
        {
            return [];
        }

        HashSet<string> names = [.. constructor.Parameters.Select(x => x.Name)];
        names.ExceptWith(candidate.Symbol.Parameters.Select(x => x.Name));
        return candidate.Source.Body.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Select(x => x.Identifier.ValueText)
            .Where(x => names.Contains(x) && type.GetMembers(x).IsEmpty)
            .Distinct()
            .Select(x => "@" + x);
    }

    private static string GetName(IParameterSymbol parameter) => parameter.MetadataName == "value" && parameter.IsImplicitlyDeclared ? "value" : "@" + parameter.Name;

    /// <summary>非同期イテレーターが列挙されるときに、`WithCancellation` で指定されたトークンを受け取る引数。</summary>
    public static bool ReceivesEnumeratorToken(IParameterSymbol parameter)
        => parameter.GetAttributes().Any(x => x.AttributeClass?.Name == "EnumeratorCancellationAttribute");

    public static string GetTypeName(ITypeSymbol type) => type.ToDisplayString(s_typeFormat);

    private static string GetConstraints(IMethodSymbol method)
    {
        var builder = new StringBuilder();
        foreach (ITypeParameterSymbol parameter in method.TypeParameters)
        {
            List<string> constraints = [];
            if (parameter.HasUnmanagedTypeConstraint)
            {
                constraints.Add("unmanaged");
            }
            else if (parameter.HasValueTypeConstraint)
            {
                constraints.Add("struct");
            }
            else if (parameter.HasReferenceTypeConstraint)
            {
                constraints.Add("class");
            }
            else if (parameter.HasNotNullConstraint)
            {
                constraints.Add("notnull");
            }

            constraints.AddRange(parameter.ConstraintTypes.Select(GetTypeName));
            if (parameter.HasConstructorConstraint && !parameter.HasValueTypeConstraint)
            {
                constraints.Add("new()");
            }

            if (constraints.Count > 0)
            {
                builder.Append($" where {parameter.Name} : {string.Join(", ", constraints)}");
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 取り除いた本体の代わりに置く空行。`#if` などの指示は、対になるものが本体の外にあることもあるので、元の行に残しておく。
    /// </summary>
    private static string GetRemainingLines(SyntaxTree tree, SourceText text, TextSpan span, CancellationToken cancellationToken)
    {
        var directives = tree.GetRoot(cancellationToken).DescendantTrivia(span)
            .Where(x => x.IsDirective && span.Contains(x.SpanStart))
            .ToDictionary(x => text.Lines.GetLineFromPosition(x.SpanStart).LineNumber, x => x.ToString().TrimEnd());
        int first = text.Lines.GetLineFromPosition(span.Start).LineNumber;
        int last = text.Lines.GetLineFromPosition(span.End).LineNumber;
        var builder = new StringBuilder();
        for (int line = first + 1; line <= last; line++)
        {
            builder.Append('\n').Append(directives.GetValueOrDefault(line));
        }

        return builder.ToString();
    }
}
