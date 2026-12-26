using System.Diagnostics;

namespace Cslive.Runtime;

/// <summary>組み込みの型変換。</summary>
[StackTraceHidden]
internal static class Conversions
{
    /// <returns>変換の関数。object に入れた状態で変化がなければ null。</returns>
    public static Func<object?, object?>? Get(Type from, Type to, bool isChecked)
    {
        if (from == to || to == typeof(void))
        {
            return null;
        }

        Type? toUnderlying = Nullable.GetUnderlyingType(to);
        Type? fromUnderlying = Nullable.GetUnderlyingType(from);

        if (toUnderlying is not null)
        {
            Func<object?, object?>? inner = Get(fromUnderlying ?? from, toUnderlying, isChecked);
            return inner is null ? null : x => x is null ? null : inner(x);
        }

        if (fromUnderlying is not null)
        {
            if (!to.IsValueType)
            {
                return Boxer.For(from).Rebox;
            }

            Func<object?, object?>? inner = Get(fromUnderlying, to, isChecked);
            return x => x is null
                ? throw new InvalidOperationException("Nullable object must have a value.")
                : inner is null ? x : inner(x);
        }

        if (!from.IsValueType)
        {
            return to.IsValueType
                ? x => Unbox(x, to)
                : to.IsAssignableFrom(from) ? null : x => x is null || to.IsInstanceOfType(x) ? x : throw InvalidCast(x, to);
        }

        return to.IsValueType ? GetNumeric(from, to, isChecked) : Boxer.For(from).Rebox;
    }

    private static object Unbox(object? value, Type to)
    {
        if (value is null)
        {
            throw new NullReferenceException();
        }

        Type actual = value.GetType();
        if (actual == to)
        {
            return value;
        }

        // CLR は、列挙型とその基になる整数型の間の unboxing を認めている
        return Underlying(actual) == Underlying(to) && (actual.IsEnum || to.IsEnum)
            ? to.IsEnum ? Enum.ToObject(to, value) : Numeric.Convert(value, to, isChecked: false)
            : throw InvalidCast(value, to);
    }

    private static Func<object?, object?> GetNumeric(Type from, Type to, bool isChecked)
    {
        Type target = Underlying(to);
        return to.IsEnum
            ? x => Enum.ToObject(to, Numeric.Convert(ToUnderlying(x!), target, isChecked))
            : from.IsEnum
                ? x => Numeric.Convert(ToUnderlying(x!), target, isChecked)
                : x => Numeric.Convert(x!, target, isChecked);
    }

    public static Type Underlying(Type type) => type.IsEnum ? Enum.GetUnderlyingType(type) : type;

    public static object ToUnderlying(object value)
        => value is Enum ? Numeric.Convert(value, Enum.GetUnderlyingType(value.GetType()), isChecked: false) : value;

    private static InvalidCastException InvalidCast(object value, Type to)
        => new($"Unable to cast object of type '{value.GetType()}' to type '{to}'.");
}

/// <summary>数値型の間の変換。このファイル自体が C# としてコンパイルされるので、丸めや桁あふれの挙動は通常の C# と一致する。</summary>
[StackTraceHidden]
internal static class Numeric
{
    public static object Convert(object value, Type to, bool isChecked)
    {
        // 列挙型の値も、基になる整数型として読める
        return value switch
        {
            int x => FromSigned(x, to, isChecked),
            long x => FromSigned(x, to, isChecked),
            double x => FromFloat(x, to, isChecked),
            float x => FromFloat(x, to, isChecked),
            char x => FromUnsigned(x, to, isChecked),
            byte x => FromUnsigned(x, to, isChecked),
            uint x => FromUnsigned(x, to, isChecked),
            ulong x => FromUnsigned(x, to, isChecked),
            short x => FromSigned(x, to, isChecked),
            ushort x => FromUnsigned(x, to, isChecked),
            sbyte x => FromSigned(x, to, isChecked),
            nint x => FromSigned(x, to, isChecked),
            nuint x => FromUnsigned(x, to, isChecked),
            decimal x => FromDecimal(x, to),
            Enum x => Convert(((IConvertible)x).GetTypeCode() == TypeCode.UInt64
                ? ((IConvertible)x).ToUInt64(null) : ((IConvertible)x).ToInt64(null), to, isChecked),
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to {to}."),
        };
    }

    private static object FromSigned(long x, Type to, bool isChecked) => Type.GetTypeCode(to) switch
    {
        TypeCode.Int32 => Values.Box(isChecked ? checked((int)x) : unchecked((int)x)),
        TypeCode.Int64 => x,
        TypeCode.Double => (double)x,
        TypeCode.Single => (float)x,
        TypeCode.Decimal => (decimal)x,
        TypeCode.Char => isChecked ? checked((char)x) : unchecked((char)x),
        TypeCode.Byte => isChecked ? checked((byte)x) : unchecked((byte)x),
        TypeCode.SByte => isChecked ? checked((sbyte)x) : unchecked((sbyte)x),
        TypeCode.Int16 => isChecked ? checked((short)x) : unchecked((short)x),
        TypeCode.UInt16 => isChecked ? checked((ushort)x) : unchecked((ushort)x),
        TypeCode.UInt32 => isChecked ? checked((uint)x) : unchecked((uint)x),
        TypeCode.UInt64 => isChecked ? checked((ulong)x) : unchecked((ulong)x),
        _ when to == typeof(nint) => isChecked ? checked((nint)x) : unchecked((nint)x),
        _ when to == typeof(nuint) => isChecked ? checked((nuint)x) : unchecked((nuint)x),
        _ => throw Unsupported(to),
    };

    private static object FromUnsigned(ulong x, Type to, bool isChecked) => Type.GetTypeCode(to) switch
    {
        TypeCode.Int32 => Values.Box(isChecked ? checked((int)x) : unchecked((int)x)),
        TypeCode.Int64 => isChecked ? checked((long)x) : unchecked((long)x),
        TypeCode.Double => (double)x,
        TypeCode.Single => (float)x,
        TypeCode.Decimal => (decimal)x,
        TypeCode.Char => isChecked ? checked((char)x) : unchecked((char)x),
        TypeCode.Byte => isChecked ? checked((byte)x) : unchecked((byte)x),
        TypeCode.SByte => isChecked ? checked((sbyte)x) : unchecked((sbyte)x),
        TypeCode.Int16 => isChecked ? checked((short)x) : unchecked((short)x),
        TypeCode.UInt16 => isChecked ? checked((ushort)x) : unchecked((ushort)x),
        TypeCode.UInt32 => isChecked ? checked((uint)x) : unchecked((uint)x),
        TypeCode.UInt64 => x,
        _ when to == typeof(nint) => isChecked ? checked((nint)x) : unchecked((nint)x),
        _ when to == typeof(nuint) => isChecked ? checked((nuint)x) : unchecked((nuint)x),
        _ => throw Unsupported(to),
    };

    private static object FromFloat(double x, Type to, bool isChecked) => Type.GetTypeCode(to) switch
    {
        TypeCode.Double => x,
        TypeCode.Single => (float)x,
        TypeCode.Int32 => Values.Box(isChecked ? checked((int)x) : unchecked((int)x)),
        TypeCode.Int64 => isChecked ? checked((long)x) : unchecked((long)x),
        TypeCode.Decimal => (decimal)x,
        TypeCode.Char => isChecked ? checked((char)x) : unchecked((char)x),
        TypeCode.Byte => isChecked ? checked((byte)x) : unchecked((byte)x),
        TypeCode.SByte => isChecked ? checked((sbyte)x) : unchecked((sbyte)x),
        TypeCode.Int16 => isChecked ? checked((short)x) : unchecked((short)x),
        TypeCode.UInt16 => isChecked ? checked((ushort)x) : unchecked((ushort)x),
        TypeCode.UInt32 => isChecked ? checked((uint)x) : unchecked((uint)x),
        TypeCode.UInt64 => isChecked ? checked((ulong)x) : unchecked((ulong)x),
        _ when to == typeof(nint) => isChecked ? checked((nint)x) : unchecked((nint)x),
        _ when to == typeof(nuint) => isChecked ? checked((nuint)x) : unchecked((nuint)x),
        _ => throw Unsupported(to),
    };

    private static object FromDecimal(decimal x, Type to) => Type.GetTypeCode(to) switch
    {
        TypeCode.Decimal => x,
        TypeCode.Double => (double)x,
        TypeCode.Single => (float)x,
        TypeCode.Int32 => Values.Box((int)x),
        TypeCode.Int64 => (long)x,
        TypeCode.Char => (char)x,
        TypeCode.Byte => (byte)x,
        TypeCode.SByte => (sbyte)x,
        TypeCode.Int16 => (short)x,
        TypeCode.UInt16 => (ushort)x,
        TypeCode.UInt32 => (uint)x,
        TypeCode.UInt64 => (ulong)x,
        _ => throw Unsupported(to),
    };

    private static InvalidCastException Unsupported(Type to) => new($"Cannot convert a number to {to}.");
}
