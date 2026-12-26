using System.Collections.Concurrent;
using System.Text;
using Cslive.Ir;
using Microsoft.CodeAnalysis;

namespace Cslive.Interpretation;

/// <summary>解釈実行では表せない処理が見つかった。そのメソッドは通常どおりコンパイルする。</summary>
internal sealed class UnsupportedException(string english, string japanese) : Exception(english)
{
    public LocalizedText Reason { get; } = new(english, japanese);
}

/// <summary>Roslyn のシンボルを、実行時にリフレクションで探すための名前にする。書式は TypeContext.GetType を参照。</summary>
/// <param name="getId">このアセンブリのメソッドの番号。解釈実行の対象にならないものは -1。</param>
internal sealed class SymbolNames(IAssemblySymbol assembly, Func<IMethodSymbol, int> getId)
{
    private readonly ConcurrentDictionary<ITypeSymbol, string> _types = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, MethodRef> _methods = new(SymbolEqualityComparer.Default);

    public string GetType(ITypeSymbol type) => _types.GetOrAdd(type, x =>
    {
        var builder = new StringBuilder();
        Append(builder, x);
        return builder.ToString();
    });

    public MethodRef GetMethod(IMethodSymbol method) => _methods.GetOrAdd(method, x =>
    {
        IMethodSymbol definition = x.OriginalDefinition;
        if (definition.IsVararg || definition.ContainingType is null || (int)definition.ContainingType.TypeKind > (int)TypeKind.FunctionPointer)
        {
            throw new UnsupportedException($"call to {x.Name}", $"{x.Name} の呼び出し");
        }

        return new MethodRef
        {
            DeclaringType = GetType(x.ContainingType),
            Name = definition.MetadataName,
            ParameterTypes = [.. definition.Parameters.Select(GetParameter)],
            TypeArguments = [.. x.TypeArguments.Select(GetType)],
            ReturnType = definition.MethodKind == MethodKind.Conversion ? GetType(definition.ReturnType) : "",
            Id = SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly, assembly) ? getId(definition) : -1,
        };
    });

    /// <summary>殻にだけ存在する、入れ子のクラス。</summary>
    public string GetNestedType(INamedTypeSymbol outer, string name)
    {
        string type = GetType(outer);
        int arguments = type.IndexOf('⟨');
        return arguments < 0 ? $"{type}+{name}" : $"{type[..arguments]}+{name}{type[arguments..]}";
    }

    private string GetParameter(IParameterSymbol parameter)
        => GetType(parameter.Type) + (parameter.RefKind == Microsoft.CodeAnalysis.RefKind.None ? "" : "&");

    private static void Append(StringBuilder builder, ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                // C# の int[][,] は「int[,] の配列」なので、要素の型を先に書く CLR の順番と逆になる
                Append(builder, array.ElementType);
                builder.Append('[').Append(',', array.Rank - 1).Append(']');
                break;
            case ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } parameter:
                if (parameter.DeclaringMethod!.MethodKind == MethodKind.LocalFunction)
                {
                    throw new UnsupportedException("generic local function", "ジェネリックなローカル関数");
                }

                builder.Append("!!").Append(parameter.Ordinal);
                break;
            case ITypeParameterSymbol parameter:
                builder.Append('!').Append(parameter.Ordinal + GetOuterArity(parameter.DeclaringType!));
                break;
            case IDynamicTypeSymbol:
                builder.Append("[System.Runtime]System.Object");
                break;
            case INamedTypeSymbol { IsAnonymousType: true, TypeKind: TypeKind.Class } anonymous:
                AppendAnonymous(builder, anonymous);
                break;
            case INamedTypeSymbol { IsAnonymousType: false, TypeKind: not TypeKind.Error } named:
                AppendNamed(builder, named.TupleUnderlyingType ?? named);
                break;
            default:
                throw new UnsupportedException($"type {type.ToDisplayString()}", $"型 {type.ToDisplayString()}");
        }
    }

    private static void AppendAnonymous(StringBuilder builder, INamedTypeSymbol type)
    {
        builder.Append('⦃');
        string separator = "";
        foreach (IPropertySymbol property in type.GetMembers().OfType<IPropertySymbol>())
        {
            builder.Append(separator).Append(property.Name).Append(':');
            Append(builder, property.Type);
            separator = "¦";
        }

        builder.Append('⦄');
    }

    private static void AppendNamed(StringBuilder builder, INamedTypeSymbol type)
    {
        builder.Append('[').Append(type.ContainingAssembly.Name).Append(']');
        if (type.ContainingNamespace is { IsGlobalNamespace: false } space)
        {
            builder.Append(space.ToDisplayString(s_namespaceFormat)).Append('.');
        }

        AppendNested(builder, type);
        if (type.IsUnboundGenericType)
        {
            // `typeof(List<>)`。型引数を書かなければ、型の定義そのものになる
            return;
        }

        ITypeSymbol[] arguments = [.. GetTypeArguments(type)];
        if (arguments.Length > 0)
        {
            builder.Append('⟨');
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append('¦');
                }

                Append(builder, arguments[i]);
            }

            builder.Append('⟩');
        }
    }

    private static readonly SymbolDisplayFormat s_namespaceFormat = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    private static void AppendNested(StringBuilder builder, INamedTypeSymbol type)
    {
        if (type.ContainingType is { } outer)
        {
            AppendNested(builder, outer);
            builder.Append('+');
        }

        builder.Append(type.MetadataName);
    }

    /// <summary>CLR では、入れ子の型が外側の型の型引数もすべて持つ。</summary>
    private static IEnumerable<ITypeSymbol> GetTypeArguments(INamedTypeSymbol type)
        => type.ContainingType is { } outer ? GetTypeArguments(outer).Concat(type.TypeArguments) : type.TypeArguments;

    private static int GetOuterArity(INamedTypeSymbol type)
    {
        int arity = 0;
        for (INamedTypeSymbol? outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            arity += outer.Arity;
        }

        return arity;
    }
}
