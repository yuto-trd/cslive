using System.Diagnostics;
using System.Numerics;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>組み込みの演算子。オペランドは型変換を済ませてあり、両辺とも同じ型になっている (シフトの右辺だけは int)。</summary>
[StackTraceHidden]
internal static class Operators
{
    public static bool IsComparison(BinaryOp op) => op >= BinaryOp.Equal;

    public static Func<object?, object?, object?> GetBinary(BinaryOp op, Type type, bool isChecked)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return Lift(op, underlying, GetBinary(op, underlying, isChecked));
        }

        if (type.IsEnum)
        {
            Func<object?, object?, object?> inner = GetBinary(op, Enum.GetUnderlyingType(type), isChecked);
            return IsComparison(op)
                ? (x, y) => inner(Conversions.ToUnderlying(x!), Conversions.ToUnderlying(y!))
                : (x, y) => Enum.ToObject(type, inner(Conversions.ToUnderlying(x!), Conversions.ToUnderlying(y!))!);
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.Int32 => GetInt32(op, isChecked),
            TypeCode.UInt32 => GetInteger<uint>(op, isChecked),
            TypeCode.Int64 => GetInteger<long>(op, isChecked),
            TypeCode.UInt64 => GetInteger<ulong>(op, isChecked),
            TypeCode.Double => GetNumber<double>(op, isChecked),
            TypeCode.Single => GetNumber<float>(op, isChecked),
            TypeCode.Char => GetNumber<char>(op, isChecked),
            TypeCode.Byte => GetInteger<byte>(op, isChecked),
            TypeCode.SByte => GetInteger<sbyte>(op, isChecked),
            TypeCode.Int16 => GetInteger<short>(op, isChecked),
            TypeCode.UInt16 => GetInteger<ushort>(op, isChecked),
            TypeCode.Decimal => GetNumber<decimal>(op, isChecked),
            TypeCode.Boolean => GetBoolean(op),
            TypeCode.String => op == BinaryOp.Equal
                ? static (x, y) => Values.Box((string?)x == (string?)y)
                : static (x, y) => Values.Box((string?)x != (string?)y),
            _ when type == typeof(nint) => GetInteger<nint>(op, isChecked),
            _ when type == typeof(nuint) => GetInteger<nuint>(op, isChecked),
            _ => op == BinaryOp.Equal
                ? static (x, y) => Values.Box(ReferenceEquals(x, y))
                : static (x, y) => Values.Box(!ReferenceEquals(x, y)),
        };
    }

    public static Func<object?, object?> GetUnary(UnaryOp op, Type type, bool isChecked)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            Func<object?, object?> inner = GetUnary(op, underlying, isChecked);
            return x => x is null ? null : inner(x);
        }

        if (type.IsEnum)
        {
            Func<object?, object?> inner = GetUnary(op, Enum.GetUnderlyingType(type), isChecked);
            return x => Enum.ToObject(type, inner(Conversions.ToUnderlying(x!))!);
        }

        return op switch
        {
            UnaryOp.Not => static x => Values.Box(!(bool)x!),
            UnaryOp.OnesComplement => Type.GetTypeCode(type) switch
            {
                TypeCode.Int32 => static x => Values.Box(~(int)x!),
                TypeCode.UInt32 => static x => ~(uint)x!,
                TypeCode.Int64 => static x => ~(long)x!,
                TypeCode.UInt64 => static x => ~(ulong)x!,
                TypeCode.Byte => static x => unchecked((byte)~(byte)x!),
                TypeCode.SByte => static x => (sbyte)~(sbyte)x!,
                TypeCode.Int16 => static x => (short)~(short)x!,
                TypeCode.UInt16 => static x => unchecked((ushort)~(ushort)x!),
                _ when type == typeof(nint) => static x => ~(nint)x!,
                _ => static x => ~(nuint)x!,
            },
            _ => Type.GetTypeCode(type) switch
            {
                TypeCode.Int32 => isChecked ? static x => checked(-(int)x!) : static x => Values.Box(unchecked(-(int)x!)),
                TypeCode.Int64 => isChecked ? static x => checked(-(long)x!) : static x => unchecked(-(long)x!),
                TypeCode.Double => static x => -(double)x!,
                TypeCode.Single => static x => -(float)x!,
                TypeCode.Decimal => static x => -(decimal)x!,
                _ => isChecked ? static x => checked(-(nint)x!) : static x => unchecked(-(nint)x!),
            },
        };
    }

    private static Func<object?, object?, object?> GetInt32(BinaryOp op, bool isChecked) => op switch
    {
        BinaryOp.Add => isChecked ? static (x, y) => checked((int)x! + (int)y!) : static (x, y) => Values.Box(unchecked((int)x! + (int)y!)),
        BinaryOp.Subtract => isChecked ? static (x, y) => checked((int)x! - (int)y!) : static (x, y) => Values.Box(unchecked((int)x! - (int)y!)),
        BinaryOp.Multiply => isChecked ? static (x, y) => checked((int)x! * (int)y!) : static (x, y) => Values.Box(unchecked((int)x! * (int)y!)),
        BinaryOp.Divide => static (x, y) => Values.Box((int)x! / (int)y!),
        BinaryOp.Remainder => static (x, y) => Values.Box((int)x! % (int)y!),
        BinaryOp.And => static (x, y) => Values.Box((int)x! & (int)y!),
        BinaryOp.Or => static (x, y) => Values.Box((int)x! | (int)y!),
        BinaryOp.Xor => static (x, y) => Values.Box((int)x! ^ (int)y!),
        BinaryOp.ShiftLeft => static (x, y) => Values.Box((int)x! << (int)y!),
        BinaryOp.ShiftRight => static (x, y) => Values.Box((int)x! >> (int)y!),
        BinaryOp.UnsignedShiftRight => static (x, y) => Values.Box((int)x! >>> (int)y!),
        _ => GetComparison<int>(op),
    };

    private static Func<object?, object?, object?> GetInteger<T>(BinaryOp op, bool isChecked) where T : struct, IBinaryInteger<T> => op switch
    {
        BinaryOp.And => static (x, y) => (T)x! & (T)y!,
        BinaryOp.Or => static (x, y) => (T)x! | (T)y!,
        BinaryOp.Xor => static (x, y) => (T)x! ^ (T)y!,
        BinaryOp.ShiftLeft => static (x, y) => (T)x! << (int)y!,
        BinaryOp.ShiftRight => static (x, y) => (T)x! >> (int)y!,
        BinaryOp.UnsignedShiftRight => static (x, y) => (T)x! >>> (int)y!,
        _ => GetNumber<T>(op, isChecked),
    };

    private static Func<object?, object?, object?> GetNumber<T>(BinaryOp op, bool isChecked) where T : struct, INumber<T> => op switch
    {
        BinaryOp.Add => isChecked ? static (x, y) => checked((T)x! + (T)y!) : static (x, y) => unchecked((T)x! + (T)y!),
        BinaryOp.Subtract => isChecked ? static (x, y) => checked((T)x! - (T)y!) : static (x, y) => unchecked((T)x! - (T)y!),
        BinaryOp.Multiply => isChecked ? static (x, y) => checked((T)x! * (T)y!) : static (x, y) => unchecked((T)x! * (T)y!),
        BinaryOp.Divide => static (x, y) => (T)x! / (T)y!,
        BinaryOp.Remainder => static (x, y) => (T)x! % (T)y!,
        _ => GetComparison<T>(op),
    };

    private static Func<object?, object?, object?> GetComparison<T>(BinaryOp op) where T : struct, INumber<T> => op switch
    {
        BinaryOp.Equal => static (x, y) => Values.Box((T)x! == (T)y!),
        BinaryOp.NotEqual => static (x, y) => Values.Box((T)x! != (T)y!),
        BinaryOp.LessThan => static (x, y) => Values.Box((T)x! < (T)y!),
        BinaryOp.LessThanOrEqual => static (x, y) => Values.Box((T)x! <= (T)y!),
        BinaryOp.GreaterThan => static (x, y) => Values.Box((T)x! > (T)y!),
        BinaryOp.GreaterThanOrEqual => static (x, y) => Values.Box((T)x! >= (T)y!),
        _ => throw new NotSupportedException($"operation {op} on {typeof(T)}"),
    };

    private static Func<object?, object?, object?> GetBoolean(BinaryOp op) => op switch
    {
        BinaryOp.And => static (x, y) => Values.Box((bool)x! & (bool)y!),
        BinaryOp.Or => static (x, y) => Values.Box((bool)x! | (bool)y!),
        BinaryOp.Xor or BinaryOp.NotEqual => static (x, y) => Values.Box((bool)x! ^ (bool)y!),
        BinaryOp.Equal => static (x, y) => Values.Box((bool)x! == (bool)y!),
        _ => throw new NotSupportedException($"operation {op} on bool"),
    };

    private static Func<object?, object?, object?> Lift(BinaryOp op, Type type, Func<object?, object?, object?> inner) => op switch
    {
        BinaryOp.Equal => (x, y) => x is null || y is null ? Values.Box(x is null && y is null) : inner(x, y),
        BinaryOp.NotEqual => (x, y) => x is null || y is null ? Values.Box((x is null) != (y is null)) : inner(x, y),
        // bool? の & と | は、片方だけで結果が決まることがある
        BinaryOp.And when type == typeof(bool) => static (x, y)
            => x is false || y is false ? Values.False : x is null || y is null ? null : Values.True,
        BinaryOp.Or when type == typeof(bool) => static (x, y)
            => x is true || y is true ? Values.True : x is null || y is null ? null : Values.False,
        _ when IsComparison(op) => (x, y) => x is null || y is null ? Values.False : inner(x, y),
        _ => (x, y) => x is null || y is null ? null : inner(x, y),
    };
}
