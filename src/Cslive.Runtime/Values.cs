using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Cslive.Runtime;

/// <summary>
/// 解釈実行中の値の扱い。値型はすべて object に入れて持つ。
/// 同じ object を複数の変数が共有しうるので、構造体を書き換えるときは必ず Copy してからにする。
/// </summary>
[StackTraceHidden]
internal static class Values
{
    public static readonly object True = true;
    public static readonly object False = false;

    private static readonly ConcurrentDictionary<Type, object> s_defaults = new();
    private static readonly object[] s_integers = CreateIntegers();

    public static object Box(bool value) => value ? True : False;

    public static object Box(int value) => (uint)(value + 128) < 1152u ? s_integers[value + 128] : value;

    public static object? Default(Type type)
        => type.IsValueType && Nullable.GetUnderlyingType(type) is null && type != typeof(void)
            ? s_defaults.GetOrAdd(type, RuntimeHelpers.GetUninitializedObject)
            : null;

    public static object Copy(object value) => RuntimeHelpers.GetObjectValue(value)!;

    /// <summary>ToString などの中で、自分自身を書き換える可能性のある構造体か。標準ライブラリのものは書き換えないとみなす。</summary>
    public static bool IsMutable(Type type)
        => (Nullable.GetUnderlyingType(type) ?? type) is { IsValueType: true, IsEnum: false } actual
            && actual.Assembly != typeof(object).Assembly && !actual.IsDefined(typeof(IsReadOnlyAttribute), inherit: false);

    private static object[] CreateIntegers()
    {
        var integers = new object[1152];
        for (int i = 0; i < integers.Length; i++)
        {
            integers[i] = i - 128;
        }

        return integers;
    }
}

/// <summary>型引数を知らないコードから、特定の型の値を扱うための窓口。</summary>
[StackTraceHidden]
internal abstract class Boxer
{
    private static readonly ConcurrentDictionary<Type, Boxer> s_boxers = new();

    /// <summary>ラムダに捕捉された変数を入れる箱 (StrongBox) を作る。</summary>
    public abstract IStrongBox CreateBox(object? value);

    /// <summary>
    /// `(object)x` に当たる変換。C# では変換のたびに別のオブジェクトになるので、変数が持っているものをそのまま渡さない。
    /// </summary>
    public abstract object? Rebox(object? value);

    public static Boxer For(Type type) => s_boxers.GetOrAdd(
        type, static x => (Boxer)Activator.CreateInstance(typeof(Typed<>).MakeGenericType(x))!);

    [StackTraceHidden]
    private sealed class Typed<T> : Boxer
    {
        public override IStrongBox CreateBox(object? value) => new StrongBox<T>(value is null ? default! : (T)value);

        public override object? Rebox(object? value) => value is null ? null : (object?)(T)value;
    }
}
