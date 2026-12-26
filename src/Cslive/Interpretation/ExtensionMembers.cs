using Microsoft.CodeAnalysis;

namespace Cslive.Interpretation;

/// <summary>
/// C# 14 の拡張ブロック (`extension(...) { }`) のメンバー。実体は、拡張ブロックを囲む静的クラスのメソッドになる。
/// SDK 9 までの Roslyn にはない API を使うので、直接は参照しない。
/// </summary>
internal static class ExtensionMembers
{
    // TypeKind.Extension
    private const TypeKind ExtensionKind = (TypeKind)14;

    private static readonly Func<IMethodSymbol, IMethodSymbol?>? s_getImplementation
        = typeof(IMethodSymbol).GetProperty("AssociatedExtensionImplementation")?.GetMethod?.CreateDelegate<Func<IMethodSymbol, IMethodSymbol?>>();

    public static bool Contains(ISymbol member) => member.ContainingType?.TypeKind == ExtensionKind;

    /// <summary>実際に呼び出される静的メソッド。拡張ブロックのメンバーでなければ null。</summary>
    public static IMethodSymbol? GetImplementation(IMethodSymbol method) => Contains(method) ? s_getImplementation?.Invoke(method) : null;
}
