using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Cslive.Runtime;

/// <summary>
/// 型ごとに一度だけ作って使い回すもの。
/// 型を強く参照しないので、AssemblyLoadContext に読み込んだプラグインなどを、アプリが解放できなくなることはない。
/// </summary>
[StackTraceHidden]
internal sealed class TypeCache<T>(ConditionalWeakTable<Type, T>.CreateValueCallback create)
    where T : class
{
    private readonly ConditionalWeakTable<Type, T> _items = [];

    public T Get(Type type) => _items.GetValue(type, create);

    /// <summary>これまでに作ったもの。</summary>
    public IEnumerable<T> Values => _items.Select(x => x.Value);
}
