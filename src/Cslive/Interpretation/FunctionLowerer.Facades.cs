using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

// 引数の名前や属性を調べられるラムダ
internal sealed partial class FunctionLowerer
{
    // Func と Action が受け取れる引数の数
    private const int MaxDelegateParameters = 16;

    private readonly List<string> _facades = [];

    /// <summary>
    /// ASP.NET Core の MapGet などは、渡されたデリゲートのメソッドから引数の名前や属性を調べる。
    /// そのような使われ方をするラムダとローカル関数には、元と同じ宣言を持つ「窓口」のメソッドを殻の中に用意し、それを通して呼び出してもらう。
    /// </summary>
    /// <returns>エンジンに渡す、窓口のクラスの名前。</returns>
    private string CreateFacade(IMethodSymbol function, SyntaxNode syntax)
    {
        FunctionLowerer root = GetRoot();
        (SyntaxList<AttributeListSyntax> attributes, ParameterListSyntax? parameters) = syntax switch
        {
            ParenthesizedLambdaExpressionSyntax x => (x.AttributeLists, x.ParameterList),
            LocalFunctionStatementSyntax x => (x.AttributeLists, x.ParameterList),
            _ => default,
        };
        if (parameters is null || parameters.Parameters.Any(x => x.Type is null) || root._symbol.IsGenericMethod || function.ReturnsByRef || function.ReturnsByRefReadonly)
        {
            throw new UnsupportedException("conversion of a lambda to Delegate", "Delegate 型へのラムダの変換");
        }

        INamedTypeSymbol type = GetFunctionType(function);
        if (ContainsAnonymousType(type))
        {
            throw new UnsupportedException("conversion of a lambda that uses an anonymous type to Delegate", "匿名型を使うラムダの Delegate 型への変換");
        }

        // 1 行に収めれば、後ろに続くコードの行番号がずれない
        string declaration = $"{GetText(attributes)} internal {ShellBuilder.GetTypeName(function.ReturnType)} "
            + $"{(function.MethodKind == MethodKind.LocalFunction ? "@" + function.Name : "Invoke")}{GetText([parameters])}";
        if (declaration.Contains('\n'))
        {
            throw new UnsupportedException("conversion of a lambda with a multi-line string in an attribute to Delegate", "複数行の文字列を属性に含むラムダの Delegate 型への変換");
        }

        string name = $"{ShellBuilder.FacadePrefix}{root._id}_{root._facades.Count}";
        string arguments = string.Join(", ", function.Parameters.Select(x => "@" + x.Name));

        // ラムダの名前はコンパイラが付けたものなので表示されない。ローカル関数の名前は、ルートの一覧などに表示される
        string generated = function.MethodKind == MethodKind.LocalFunction ? "" : ", global::System.Runtime.CompilerServices.CompilerGenerated";
        root._facades.Add($"[global::System.Diagnostics.StackTraceHidden{generated}] {(root.IsEntryPoint ? "internal" : "private")} sealed class {name}({ShellBuilder.GetTypeName(type)} __target) "
            + $"{{ {declaration} => __target({arguments}); }} ");
        return root.IsEntryPoint ? $"[{_context.Compilation.AssemblyName}]{name}" : Names.GetNestedType(root._symbol.ContainingType, name);

        static string GetText(IEnumerable<SyntaxNode> nodes) => string.Join(' ', nodes.SelectMany(x => x.DescendantTokens()).Select(x => x.Text));
    }

    /// <summary>匿名型は、殻のソースコードに名前を書けない。</summary>
    private static bool ContainsAnonymousType(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => ContainsAnonymousType(array.ElementType),
        INamedTypeSymbol named => named.IsAnonymousType || named.TypeArguments.Any(ContainsAnonymousType),
        _ => false,
    };

    /// <summary>トップレベルのコード。</summary>
    private bool IsEntryPoint => _symbol.DeclaringSyntaxReferences is [var reference, ..] && reference.GetSyntax() is CompilationUnitSyntax;

    /// <summary>ラムダやローカル関数と同じ引数と戻り値を持つ、Func または Action。</summary>
    private INamedTypeSymbol GetFunctionType(IMethodSymbol function)
    {
        ITypeSymbol[] types = [.. function.Parameters.Select(x => x.Type), .. function.ReturnsVoid ? [] : (ITypeSymbol[])[function.ReturnType]];
        if (function.Parameters.Length > MaxDelegateParameters || types.Any(x => x.IsRefLikeType) || function.Parameters.Any(x => x.RefKind != Microsoft.CodeAnalysis.RefKind.None))
        {
            throw new UnsupportedException("conversion of a method that Func and Action cannot represent to Delegate", "Func や Action では表せないメソッドの Delegate 型への変換");
        }

        string name = function.ReturnsVoid ? "System.Action" : "System.Func";
        return types.Length == 0 ? _context.GetType(name) : _context.GetType($"{name}`{types.Length}").Construct(types);
    }

    /// <summary>`var f = (int x) => ...` のように、型を書かずに宣言したラムダ。後で Delegate 型に変換されることがある。</summary>
    private static bool IsNaturallyTyped(SyntaxNode? syntax)
        => syntax is ParenthesizedLambdaExpressionSyntax { Parent: EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsVar: true } } } };

    /// <summary>デリゲートの Delegate 型などへの変換。中のメソッドを調べられるものとみなす。</summary>
    private IrNode LowerDelegateConversion(IOperation operand, ITypeSymbol type)
    {
        if (operand is IDelegateCreationOperation creation)
        {
            // 省略可能な引数を持つものなどは、コンパイラが専用のデリゲートを作る。そこまでは真似せず、Func か Action で代用する
            ITypeSymbol exposed = !creation.Type!.IsAnonymousType ? creation.Type
                : GetFunctionType(creation.Target switch
                {
                    IFlowAnonymousFunctionOperation x => x.Symbol,
                    IMethodReferenceOperation x => x.Method,
                    _ => throw new UnsupportedException("conversion to Delegate", "Delegate 型への変換"),
                });
            return ConvertTo(LowerDelegateCreation(creation, exposed), exposed, type);
        }

        if (operand is not ILocalReferenceOperation { Local.DeclaringSyntaxReferences: [var reference] }
            || !IsNaturallyTyped((reference.GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value))
        {
            // どこで作られたラムダなのか分からない。同じメソッドの中で作ったものなら、メソッドごとネイティブにすれば正しく動く
            throw new UnsupportedException("conversion of a delegate to Delegate", "デリゲートの Delegate 型への変換");
        }

        return ConvertTo(Lower(operand), operand.Type!, type);
    }
}
