using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>
/// 式のノード。Eval が解釈実行、Emit が JIT で、同じ意味を持つ 2 つの実装を必ず隣に並べて書く。
/// </summary>
[StackTraceHidden]
internal abstract class Expr(Type type)
{
    public Type Type { get; } = type;

    public abstract object? Eval(Frame f);

    /// <summary>条件として評価する。結果を object に入れずに済むノードは上書きする。</summary>
    public virtual bool Test(Frame f) => (bool)Eval(f)!;

    /// <summary>値をスタックに積むコードを生成する。型が void なら何も積まない。</summary>
    public abstract void Emit(Emitter e);

    /// <summary>結果を使わない場合のコードを生成する。</summary>
    public virtual void EmitEffect(Emitter e)
    {
        Emit(e);
        if (Type != typeof(void))
        {
            e.IL.Emit(OpCodes.Pop);
        }
    }
}

/// <summary>格納先になれる式 (変数、フィールド、配列の要素)。</summary>
[StackTraceHidden]
internal abstract class Location(Type type) : Expr(type)
{
    /// <summary>格納先の対象や添字を評価する。値の評価より先に、一度だけ行う。</summary>
    public abstract Target Resolve(Frame f);

    public abstract object? Load(Frame f, in Target target);

    public abstract void Store(Frame f, in Target target, object? value);

    public override object? Eval(Frame f) => Load(f, Resolve(f));

    /// <summary>アドレスを積む。</summary>
    public abstract void EmitAddress(Emitter e);

    /// <summary>EmitStore に必要な対象や添字を積む。</summary>
    public abstract void EmitPrepare(Emitter e);

    /// <summary>EmitPrepare で積んだものと値を取り出して格納する。</summary>
    public abstract void EmitStore(Emitter e);
}

/// <summary>評価済みの対象と添字。</summary>
internal readonly struct Target(object? owner, object? index = null)
{
    public readonly object? Owner = owner;
    public readonly object? Index = index;
}

[StackTraceHidden]
internal sealed class ConstExpr(object? value, Type type) : Expr(type)
{
    private readonly bool _test = value is true;

    public object? Value { get; } = value;

    public override object? Eval(Frame f) => Value;

    public override bool Test(Frame f) => _test;

    public override void Emit(Emitter e)
    {
        if (Value is null)
        {
            e.LoadDefault(Type);
        }
        else if (Value.GetType() == Type)
        {
            e.LoadConstant(Value);
        }
        else
        {
            e.LoadObject(Value, Type);
        }
    }

    public override void EmitEffect(Emitter e)
    {
    }
}

[StackTraceHidden]
internal sealed class DefaultExpr(Type type) : Expr(type)
{
    private readonly object? _value = Values.Default(type);

    public override object? Eval(Frame f) => _value;

    public override void Emit(Emitter e) => e.LoadDefault(Type);
}

[StackTraceHidden]
internal sealed class LocalExpr(int slot, Type type, bool boxed) : Location(type)
{
    public int Slot { get; } = slot;

    public bool Boxed { get; } = boxed;

    public override object? Eval(Frame f)
    {
        object? value = f.Slots[Slot];
        return Boxed ? ((IStrongBox)value!).Value : value;
    }

    public override Target Resolve(Frame f) => default;

    public override object? Load(Frame f, in Target target) => Eval(f);

    public override void Store(Frame f, in Target target, object? value) => Store(f, value);

    public void Store(Frame f, object? value)
    {
        if (Boxed)
        {
            ((IStrongBox)f.Slots[Slot]!).Value = value;
        }
        else
        {
            f.Slots[Slot] = value;
        }
    }

    public override void Emit(Emitter e) => e.LoadSlot(Slot);

    public override void EmitAddress(Emitter e) => e.LoadSlotAddress(Slot);

    public override void EmitPrepare(Emitter e) => e.PrepareStoreSlot(Slot);

    public override void EmitStore(Emitter e) => e.StoreSlot(Slot);
}

[StackTraceHidden]
internal sealed class FieldExpr(Expr? instance, FieldInfo field) : Location(field.FieldType)
{
    private readonly bool _isStatic = field.IsStatic;
    private readonly bool _isVolatile = field.GetRequiredCustomModifiers().Contains(typeof(IsVolatile));

    // 値型の対象を書き換えるときは、書き換えたコピーを対象の格納先に戻す
    private readonly Location? _valueOwner = instance is { Type.IsValueType: true } ? instance as Location : null;
    private readonly PackedField? _packed = PackedField.Create(field);
    private bool _isInitialized;

    public Expr? Instance { get; } = instance;

    public FieldInfo Field { get; } = field;

    public override object? Eval(Frame f)
        => Read(_isStatic ? InitializeType() : Instance!.Eval(f) ?? throw new NullReferenceException());

    public override Target Resolve(Frame f)
        => _isStatic ? default : _valueOwner?.Resolve(f) ?? new Target(Instance!.Eval(f));

    public override object? Load(Frame f, in Target target) => Read(_isStatic ? InitializeType() : LoadOwner(f, target));

    public override void Store(Frame f, in Target target, object? value)
    {
        if (_isStatic)
        {
            Field.SetValue(InitializeType(), value);
        }
        else if (_valueOwner is null)
        {
            Write(LoadOwner(f, target), value);
        }
        else
        {
            object owner = Values.Copy(LoadOwner(f, target));
            Write(owner, value);
            _valueOwner.Store(f, target, owner);
        }
    }

    public override void Emit(Emitter e)
    {
        if (!_isStatic)
        {
            // 値型の対象は、丸ごとコピーせずにアドレスから目的のフィールドだけを読む
            if (_valueOwner is not null)
            {
                _valueOwner.EmitAddress(e);
            }
            else
            {
                Instance!.Emit(e);
            }
        }

        EmitVolatile(e);
        e.IL.Emit(_isStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, Field);
    }

    public override void EmitAddress(Emitter e)
    {
        EmitPrepare(e);
        e.IL.Emit(_isStatic ? OpCodes.Ldsflda : OpCodes.Ldflda, Field);
    }

    public override void EmitPrepare(Emitter e)
    {
        if (_isStatic)
        {
            return;
        }

        if (_valueOwner is not null)
        {
            _valueOwner.EmitAddress(e);
        }
        else if (Instance!.Type.IsValueType)
        {
            e.EmitTemporaryAddress(Instance);
        }
        else
        {
            Instance.Emit(e);
        }
    }

    public override void EmitStore(Emitter e)
    {
        EmitVolatile(e);
        e.IL.Emit(_isStatic ? OpCodes.Stsfld : OpCodes.Stfld, Field);
    }

    private object? Read(object? owner) => _packed is null ? Field.GetValue(owner) : _packed.Read(owner!);

    private void Write(object owner, object? value)
    {
        if (_packed is null)
        {
            Field.SetValue(owner, value);
        }
        else
        {
            _packed.Write(owner, value!);
        }
    }

    private object LoadOwner(Frame f, in Target target)
        => (_valueOwner is null ? target.Owner : _valueOwner.Load(f, target)) ?? throw new NullReferenceException();

    // 静的フィールドの持ち主として渡す null を返す。リフレクションに初期化を任せると、失敗したときの例外が余分に包まれる
    private object? InitializeType()
    {
        if (!_isInitialized)
        {
            RuntimeHelpers.RunClassConstructor(Field.DeclaringType!.TypeHandle);
            _isInitialized = true;
        }

        return null;
    }

    private void EmitVolatile(Emitter e)
    {
        if (_isVolatile)
        {
            e.IL.Emit(OpCodes.Volatile);
        }
    }
}

[StackTraceHidden]
internal sealed class ElementExpr(Expr array, Expr[] indices) : Location(array.Type.GetElementType()!)
{
    private readonly Expr? _index = indices.Length == 1 && indices[0].Type == typeof(int) ? indices[0] : null;

    public override object? Eval(Frame f)
    {
        if (_index is null)
        {
            return Load(f, Resolve(f));
        }

        object target = array.Eval(f)!;
        return LoadElement(target, (int)_index.Eval(f)!);
    }

    public override Target Resolve(Frame f)
    {
        object? target = array.Eval(f);
        if (_index is not null)
        {
            return new Target(target, _index.Eval(f));
        }

        var positions = new long[indices.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = Convert.ToInt64(indices[i].Eval(f), CultureInfo.InvariantCulture);
        }

        return new Target(target, positions);
    }

    public override object? Load(Frame f, in Target target)
        => target.Index is int index ? LoadElement(target.Owner, index)
            : ((Array)(target.Owner ?? throw new NullReferenceException())).GetValue((long[])target.Index!);

    public override void Store(Frame f, in Target target, object? value)
    {
        if (target.Index is not int index)
        {
            ((Array)(target.Owner ?? throw new NullReferenceException())).SetValue(value, (long[])target.Index!);
            return;
        }

        switch (target.Owner)
        {
            case int[] ints when Type == typeof(int):
                ints[index] = (int)value!;
                break;
            case object?[] objects:
                objects[index] = value;
                break;
            case Array other:
                CheckRange(other, index);
                other.SetValue(value, index);
                break;
            default:
                throw new NullReferenceException();
        }
    }

    public override void Emit(Emitter e)
    {
        EmitPrepare(e);
        if (indices.Length == 1)
        {
            e.IL.Emit(OpCodes.Ldelem, Type);
        }
        else
        {
            e.IL.Emit(OpCodes.Call, array.Type.GetMethod("Get")!);
        }
    }

    public override void EmitAddress(Emitter e)
    {
        EmitPrepare(e);
        if (indices.Length == 1)
        {
            if (!Type.IsValueType)
            {
                e.IL.Emit(OpCodes.Readonly);
            }

            e.IL.Emit(OpCodes.Ldelema, Type);
        }
        else
        {
            e.IL.Emit(OpCodes.Call, array.Type.GetMethod("Address")!);
        }
    }

    public override void EmitPrepare(Emitter e)
    {
        array.Emit(e);
        foreach (Expr index in indices)
        {
            index.Emit(e);
            if (indices.Length > 1)
            {
                e.Convert(index.Type, typeof(int), isChecked: true);
            }
            else if (index.Type != typeof(int))
            {
                e.Convert(index.Type, typeof(nint), isChecked: true);
            }
        }
    }

    public override void EmitStore(Emitter e)
    {
        if (indices.Length == 1)
        {
            e.IL.Emit(OpCodes.Stelem, Type);
        }
        else
        {
            e.IL.Emit(OpCodes.Call, array.Type.GetMethod("Set")!);
        }
    }

    private static object? LoadElement(object? target, int index)
    {
        switch (target)
        {
            case int[] ints when target.GetType() == typeof(int[]):
                return Values.Box(ints[index]);
            case object?[] objects:
                return objects[index];
            case Array other:
                CheckRange(other, index);
                return other.GetValue(index);
            default:
                throw new NullReferenceException();
        }
    }

    // Array.GetValue は範囲外のときのメッセージが通常の配列アクセスと違うので、先に確認する
    private static void CheckRange(Array array, int index)
    {
        if ((uint)index >= (uint)array.Length)
        {
            throw new IndexOutOfRangeException();
        }
    }
}

[StackTraceHidden]
internal sealed class LengthExpr(Expr array) : Expr(typeof(int))
{
    public override object? Eval(Frame f) => Values.Box(((Array)(array.Eval(f) ?? throw new NullReferenceException())).Length);

    public override void Emit(Emitter e)
    {
        array.Emit(e);
        e.IL.Emit(OpCodes.Ldlen);
        e.IL.Emit(OpCodes.Conv_I4);
    }
}

[StackTraceHidden]
internal sealed class UnaryExpr(UnaryOp op, Expr operand, bool isChecked) : Expr(operand.Type)
{
    private readonly Func<object?, object?> _function = Operators.GetUnary(op, operand.Type, isChecked);

    public override object? Eval(Frame f) => _function(operand.Eval(f));

    public override bool Test(Frame f) => op == UnaryOp.Not && operand.Type == typeof(bool) ? !operand.Test(f) : (bool)Eval(f)!;

    public override void Emit(Emitter e)
    {
        if (Nullable.GetUnderlyingType(Type) is not { } underlying)
        {
            EmitOperator(e, Type, () => operand.Emit(e));
            return;
        }

        LocalBuilder value = e.EmitToTemporary(operand);
        Label whenNull = e.IL.DefineLabel();
        Label end = e.IL.DefineLabel();
        e.LoadHasValue(value);
        e.IL.Emit(OpCodes.Brfalse, whenNull);
        EmitOperator(e, underlying, () => e.LoadValueOrDefault(value));
        e.IL.Emit(OpCodes.Newobj, Type.GetConstructor([underlying])!);
        e.IL.Emit(OpCodes.Br, end);
        e.IL.MarkLabel(whenNull);
        e.LoadDefault(Type);
        e.IL.MarkLabel(end);
    }

    private void EmitOperator(Emitter e, Type type, Action emitOperand)
    {
        Type integer = Conversions.Underlying(type);
        if (op == UnaryOp.Negate && isChecked && integer != typeof(double) && integer != typeof(float) && integer != typeof(decimal))
        {
            e.LoadDefault(integer);
            emitOperand();
            e.IL.Emit(OpCodes.Sub_Ovf);
            return;
        }

        emitOperand();
        switch (op)
        {
            case UnaryOp.Not:
                e.IL.Emit(OpCodes.Ldc_I4_0);
                e.IL.Emit(OpCodes.Ceq);
                break;
            case UnaryOp.OnesComplement:
                e.IL.Emit(OpCodes.Not);
                if (Type.GetTypeCode(integer) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16)
                {
                    e.Convert(typeof(int), integer, isChecked: false);
                }

                break;
            default:
                if (integer == typeof(decimal))
                {
                    e.IL.Emit(OpCodes.Call, typeof(decimal).GetMethod("op_UnaryNegation")!);
                }
                else
                {
                    e.IL.Emit(OpCodes.Neg);
                }

                break;
        }
    }
}

[StackTraceHidden]
internal sealed class BinaryExpr(BinaryOp op, Expr left, Expr right, bool isChecked)
    : Expr(Operators.IsComparison(op) ? typeof(bool) : left.Type)
{
    private readonly bool _isInt32 = left.Type == typeof(int);
    private readonly Func<object?, object?, object?> _function = Operators.GetBinary(op, left.Type, isChecked);

    public override object? Eval(Frame f) => _function(left.Eval(f), right.Eval(f));

    public override bool Test(Frame f)
    {
        if (!_isInt32)
        {
            return (bool)_function(left.Eval(f), right.Eval(f))!;
        }

        int x = (int)left.Eval(f)!;
        int y = (int)right.Eval(f)!;
        return op switch
        {
            BinaryOp.Equal => x == y,
            BinaryOp.NotEqual => x != y,
            BinaryOp.LessThan => x < y,
            BinaryOp.LessThanOrEqual => x <= y,
            BinaryOp.GreaterThan => x > y,
            _ => x >= y,
        };
    }

    public override void Emit(Emitter e)
    {
        if (Nullable.GetUnderlyingType(left.Type) is { } underlying)
        {
            EmitLifted(e, underlying);
            return;
        }

        left.Emit(e);
        right.Emit(e);
        EmitOperator(e, left.Type);
    }

    private void EmitLifted(Emitter e, Type underlying)
    {
        LocalBuilder x = e.EmitToTemporary(left);
        LocalBuilder y = e.EmitToTemporary(right);
        ILGenerator il = e.IL;

        if (underlying == typeof(bool) && op is BinaryOp.And or BinaryOp.Or)
        {
            // x が true、または x が null で y が false なら、結果は & では y、| では x になる。それ以外では逆
            Label first = il.DefineLabel();
            Label second = il.DefineLabel();
            Label end = il.DefineLabel();
            e.LoadValueOrDefault(x);
            il.Emit(OpCodes.Brtrue, first);
            e.LoadValueOrDefault(y);
            il.Emit(OpCodes.Brtrue, second);
            e.LoadHasValue(x);
            il.Emit(OpCodes.Brtrue, second);
            il.MarkLabel(first);
            il.Emit(OpCodes.Ldloc, op == BinaryOp.And ? y : x);
            il.Emit(OpCodes.Br, end);
            il.MarkLabel(second);
            il.Emit(OpCodes.Ldloc, op == BinaryOp.And ? x : y);
            il.MarkLabel(end);
            return;
        }

        if (op is BinaryOp.Equal or BinaryOp.NotEqual)
        {
            e.LoadValueOrDefault(x);
            e.LoadValueOrDefault(y);
            EmitOperator(e, underlying, BinaryOp.Equal);
            e.LoadHasValue(x);
            e.LoadHasValue(y);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.And);
            if (op == BinaryOp.NotEqual)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
            }

            return;
        }

        if (Operators.IsComparison(op))
        {
            e.LoadValueOrDefault(x);
            e.LoadValueOrDefault(y);
            EmitOperator(e, underlying);
            e.LoadHasValue(x);
            e.LoadHasValue(y);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.And);
            return;
        }

        Label whenNull = il.DefineLabel();
        Label done = il.DefineLabel();
        e.LoadHasValue(x);
        e.LoadHasValue(y);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brfalse, whenNull);
        e.LoadValueOrDefault(x);
        e.LoadValueOrDefault(y);
        EmitOperator(e, underlying);
        il.Emit(OpCodes.Newobj, Type.GetConstructor([underlying])!);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(whenNull);
        e.LoadDefault(Type);
        il.MarkLabel(done);
    }

    private void EmitOperator(Emitter e, Type type) => EmitOperator(e, type, op);

    private void EmitOperator(Emitter e, Type type, BinaryOp op)
    {
        ILGenerator il = e.IL;
        type = Conversions.Underlying(type);
        if (type == typeof(string) || type == typeof(decimal))
        {
            string name = op switch
            {
                BinaryOp.Add => "op_Addition",
                BinaryOp.Subtract => "op_Subtraction",
                BinaryOp.Multiply => "op_Multiply",
                BinaryOp.Divide => "op_Division",
                BinaryOp.Remainder => "op_Modulus",
                BinaryOp.Equal => "op_Equality",
                BinaryOp.NotEqual => "op_Inequality",
                BinaryOp.LessThan => "op_LessThan",
                BinaryOp.LessThanOrEqual => "op_LessThanOrEqual",
                BinaryOp.GreaterThan => "op_GreaterThan",
                _ => "op_GreaterThanOrEqual",
            };
            il.Emit(OpCodes.Call, type.GetMethod(name, [type, type])!);
            return;
        }

        bool isFloat = type == typeof(double) || type == typeof(float);
        bool isUnsigned = type == typeof(uint) || type == typeof(ulong) || type == typeof(nuint);
        bool overflows = isChecked && !isFloat;
        switch (op)
        {
            case BinaryOp.Add:
                il.Emit(!overflows ? OpCodes.Add : isUnsigned ? OpCodes.Add_Ovf_Un : OpCodes.Add_Ovf);
                break;
            case BinaryOp.Subtract:
                il.Emit(!overflows ? OpCodes.Sub : isUnsigned ? OpCodes.Sub_Ovf_Un : OpCodes.Sub_Ovf);
                break;
            case BinaryOp.Multiply:
                il.Emit(!overflows ? OpCodes.Mul : isUnsigned ? OpCodes.Mul_Ovf_Un : OpCodes.Mul_Ovf);
                break;
            case BinaryOp.Divide:
                il.Emit(isUnsigned ? OpCodes.Div_Un : OpCodes.Div);
                break;
            case BinaryOp.Remainder:
                il.Emit(isUnsigned ? OpCodes.Rem_Un : OpCodes.Rem);
                break;
            case BinaryOp.And:
                il.Emit(OpCodes.And);
                break;
            case BinaryOp.Or:
                il.Emit(OpCodes.Or);
                break;
            case BinaryOp.Xor:
                il.Emit(OpCodes.Xor);
                break;
            case BinaryOp.ShiftLeft or BinaryOp.ShiftRight or BinaryOp.UnsignedShiftRight:
                // C# ではシフトする量の上位ビットが無視されるが、IL ではそうならない
                il.Emit(OpCodes.Ldc_I4, type == typeof(long) || type == typeof(ulong) ? 63 : type == typeof(int) || type == typeof(uint) ? 31 : (IntPtr.Size * 8) - 1);
                il.Emit(OpCodes.And);
                il.Emit(op == BinaryOp.ShiftLeft ? OpCodes.Shl : op == BinaryOp.UnsignedShiftRight || isUnsigned ? OpCodes.Shr_Un : OpCodes.Shr);
                break;
            case BinaryOp.Equal:
                il.Emit(OpCodes.Ceq);
                break;
            case BinaryOp.LessThan:
                il.Emit(isUnsigned ? OpCodes.Clt_Un : OpCodes.Clt);
                break;
            case BinaryOp.GreaterThan:
                il.Emit(isUnsigned ? OpCodes.Cgt_Un : OpCodes.Cgt);
                break;
            default:
                // 残りは逆の比較の否定にする。浮動小数点数では、NaN との比較が false になるように unordered な命令を使う
                il.Emit(op switch
                {
                    BinaryOp.NotEqual => OpCodes.Ceq,
                    BinaryOp.LessThanOrEqual => isUnsigned || isFloat ? OpCodes.Cgt_Un : OpCodes.Cgt,
                    _ => isUnsigned || isFloat ? OpCodes.Clt_Un : OpCodes.Clt,
                });
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
                break;
        }
    }
}

[StackTraceHidden]
internal sealed class LogicalExpr(bool isAnd, Expr left, Expr right) : Expr(typeof(bool))
{
    public override object? Eval(Frame f) => Values.Box(Test(f));

    public override bool Test(Frame f) => isAnd ? left.Test(f) && right.Test(f) : left.Test(f) || right.Test(f);

    public override void Emit(Emitter e)
    {
        Label shortcut = e.IL.DefineLabel();
        Label end = e.IL.DefineLabel();
        left.Emit(e);
        e.IL.Emit(isAnd ? OpCodes.Brfalse : OpCodes.Brtrue, shortcut);
        right.Emit(e);
        e.IL.Emit(OpCodes.Br, end);
        e.IL.MarkLabel(shortcut);
        e.IL.Emit(isAnd ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        e.IL.MarkLabel(end);
    }
}

[StackTraceHidden]
internal sealed class ConditionalExpr(Expr condition, Expr whenTrue, Expr whenFalse) : Expr(whenTrue.Type)
{
    public override object? Eval(Frame f) => condition.Test(f) ? whenTrue.Eval(f) : whenFalse.Eval(f);

    public override bool Test(Frame f) => condition.Test(f) ? whenTrue.Test(f) : whenFalse.Test(f);

    public override void Emit(Emitter e)
    {
        Label otherwise = e.IL.DefineLabel();
        Label end = e.IL.DefineLabel();
        condition.Emit(e);
        e.IL.Emit(OpCodes.Brfalse, otherwise);
        e.EmitAs(whenTrue, Type);
        e.IL.Emit(OpCodes.Br, end);
        e.IL.MarkLabel(otherwise);
        e.EmitAs(whenFalse, Type);
        e.IL.MarkLabel(end);
    }
}

[StackTraceHidden]
internal sealed class ConvertExpr(Expr operand, Type type, bool isChecked) : Expr(type)
{
    private readonly Func<object?, object?>? _function = Conversions.Get(operand.Type, type, isChecked);

    public override object? Eval(Frame f)
    {
        object? value = operand.Eval(f);
        return _function is null ? value : _function(value);
    }

    public override void Emit(Emitter e)
    {
        operand.Emit(e);
        e.Convert(operand.Type, Type, isChecked);
    }
}

[StackTraceHidden]
internal sealed class TypeIsExpr(Expr operand, Type target) : Expr(typeof(bool))
{
    private readonly Type _target = Nullable.GetUnderlyingType(target) ?? target;

    public override object? Eval(Frame f) => Values.Box(Test(f));

    public override bool Test(Frame f) => _target.IsInstanceOfType(operand.Eval(f));

    public override void Emit(Emitter e)
    {
        operand.Emit(e);
        e.Convert(operand.Type, typeof(object), isChecked: false);
        e.IL.Emit(OpCodes.Isinst, _target);
        e.IL.Emit(OpCodes.Ldnull);
        e.IL.Emit(OpCodes.Cgt_Un);
    }
}

[StackTraceHidden]
internal sealed class TypeAsExpr(Expr operand, Type type) : Expr(type)
{
    private readonly Type _target = Nullable.GetUnderlyingType(type) ?? type;

    public override object? Eval(Frame f)
    {
        object? value = operand.Eval(f);
        return _target.IsInstanceOfType(value) ? value : null;
    }

    public override void Emit(Emitter e)
    {
        operand.Emit(e);
        e.Convert(operand.Type, typeof(object), isChecked: false);
        e.IL.Emit(OpCodes.Isinst, Type);
        if (Type.IsValueType)
        {
            e.IL.Emit(OpCodes.Unbox_Any, Type);
        }
    }
}

[StackTraceHidden]
internal sealed class IsNullExpr(Expr operand) : Expr(typeof(bool))
{
    public override object? Eval(Frame f) => Values.Box(operand.Eval(f) is null);

    public override bool Test(Frame f) => operand.Eval(f) is null;

    public override void Emit(Emitter e)
    {
        if (Nullable.GetUnderlyingType(operand.Type) is not null)
        {
            e.EmitAddressOf(operand);
            e.IL.Emit(OpCodes.Call, operand.Type.GetProperty("HasValue")!.GetMethod!);
            e.IL.Emit(OpCodes.Ldc_I4_0);
        }
        else if (operand.Type.IsValueType)
        {
            // 型引数が値型だった場合。null にはならない
            operand.EmitEffect(e);
            e.IL.Emit(OpCodes.Ldc_I4_0);
            return;
        }
        else
        {
            operand.Emit(e);
            e.IL.Emit(OpCodes.Ldnull);
        }

        e.IL.Emit(OpCodes.Ceq);
    }
}

[StackTraceHidden]
internal sealed class AssignExpr(Location target, Expr value) : Expr(target.Type)
{
    private readonly LocalExpr? _local = target as LocalExpr;

    public override object? Eval(Frame f)
    {
        object? result;
        if (_local is not null)
        {
            result = value.Eval(f);
            _local.Store(f, result);
            return result;
        }

        Target resolved = target.Resolve(f);
        result = value.Eval(f);
        target.Store(f, resolved, result);
        return result;
    }

    public override void Emit(Emitter e)
    {
        target.EmitPrepare(e);
        e.EmitAs(value, Type);
        LocalBuilder result = e.IL.DeclareLocal(Type);
        e.IL.Emit(OpCodes.Dup);
        e.IL.Emit(OpCodes.Stloc, result);
        target.EmitStore(e);
        e.IL.Emit(OpCodes.Ldloc, result);
    }

    public override void EmitEffect(Emitter e)
    {
        target.EmitPrepare(e);
        e.EmitAs(value, Type);
        target.EmitStore(e);
    }
}

/// <summary>`x += y` や `x++`。格納先の対象や添字を一度だけ評価して、読み出しと書き込みの両方に使う。</summary>
[StackTraceHidden]
internal sealed class UpdateExpr(Location target, LocalExpr old, Expr value, bool returnsOld) : Expr(target.Type)
{
    private readonly LocalExpr? _local = target as LocalExpr;

    public override object? Eval(Frame f)
    {
        Target resolved = target.Resolve(f);
        object? before = target.Load(f, resolved);
        f.Slots[old.Slot] = before;
        object? after = value.Eval(f);
        target.Store(f, resolved, after);
        return returnsOld ? before : after;
    }

    public override void Emit(Emitter e) => Emit(e, needsResult: true);

    public override void EmitEffect(Emitter e) => Emit(e, needsResult: false);

    private void Emit(Emitter e, bool needsResult)
    {
        if (_local is not null)
        {
            _local.Emit(e);
            old.EmitStore(e);
            _local.EmitPrepare(e);
            e.EmitAs(value, Type);
            _local.EmitStore(e);
            if (needsResult)
            {
                (returnsOld ? old : _local).Emit(e);
            }

            return;
        }

        target.EmitAddress(e);
        e.IL.Emit(OpCodes.Dup);
        e.IL.Emit(OpCodes.Ldobj, Type);
        old.EmitStore(e);
        e.EmitAs(value, Type);
        LocalBuilder? result = needsResult && !returnsOld ? e.IL.DeclareLocal(Type) : null;
        if (result is not null)
        {
            e.IL.Emit(OpCodes.Dup);
            e.IL.Emit(OpCodes.Stloc, result);
        }

        e.IL.Emit(OpCodes.Stobj, Type);
        if (result is not null)
        {
            e.IL.Emit(OpCodes.Ldloc, result);
        }
        else if (needsResult)
        {
            old.Emit(e);
        }
    }
}

[StackTraceHidden]
internal sealed class SequenceExpr(Expr[] effects, Expr? result) : Expr(result?.Type ?? typeof(void))
{
    public override object? Eval(Frame f)
    {
        foreach (Expr effect in effects)
        {
            effect.Eval(f);
        }

        return result?.Eval(f);
    }

    public override bool Test(Frame f)
    {
        foreach (Expr effect in effects)
        {
            effect.Eval(f);
        }

        return result!.Test(f);
    }

    public override void Emit(Emitter e)
    {
        foreach (Expr effect in effects)
        {
            effect.EmitEffect(e);
        }

        result?.Emit(e);
    }

    public override void EmitEffect(Emitter e)
    {
        foreach (Expr effect in effects)
        {
            effect.EmitEffect(e);
        }

        result?.EmitEffect(e);
    }
}

[StackTraceHidden]
internal sealed class NewArrayExpr(Type elementType, Expr[] lengths)
    : Expr(lengths.Length == 1 ? elementType.MakeArrayType() : elementType.MakeArrayType(lengths.Length))
{
    public override object? Eval(Frame f)
    {
        var sizes = new int[lengths.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            sizes[i] = checked((int)Convert.ToInt64(lengths[i].Eval(f), CultureInfo.InvariantCulture));
            if (sizes[i] < 0)
            {
                throw new OverflowException();
            }
        }

        return Array.CreateInstance(elementType, sizes);
    }

    public override void Emit(Emitter e)
    {
        foreach (Expr length in lengths)
        {
            length.Emit(e);
            if (lengths.Length > 1)
            {
                e.Convert(length.Type, typeof(int), isChecked: true);
            }
            else if (length.Type != typeof(int))
            {
                e.Convert(length.Type, typeof(nint), isChecked: true);
            }
        }

        if (lengths.Length == 1)
        {
            e.IL.Emit(OpCodes.Newarr, elementType);
        }
        else
        {
            var parameters = new Type[lengths.Length];
            Array.Fill(parameters, typeof(int));
            e.IL.Emit(OpCodes.Newobj, Type.GetConstructor(parameters)!);
        }
    }
}

[StackTraceHidden]
internal sealed class ArrayInitExpr(Type elementType, Expr[] values) : Expr(elementType.MakeArrayType())
{
    public override object? Eval(Frame f)
    {
        var array = Array.CreateInstance(elementType, values.Length);
        if (array is object?[] objects)
        {
            for (int i = 0; i < values.Length; i++)
            {
                objects[i] = values[i].Eval(f);
            }
        }
        else
        {
            for (int i = 0; i < values.Length; i++)
            {
                array.SetValue(values[i].Eval(f), i);
            }
        }

        return array;
    }

    public override void Emit(Emitter e)
    {
        e.IL.Emit(OpCodes.Ldc_I4, values.Length);
        e.IL.Emit(OpCodes.Newarr, elementType);
        for (int i = 0; i < values.Length; i++)
        {
            e.IL.Emit(OpCodes.Dup);
            e.IL.Emit(OpCodes.Ldc_I4, i);
            e.EmitAs(values[i], elementType);
            e.IL.Emit(OpCodes.Stelem, elementType);
        }
    }
}

/// <summary>`a + b + c` のような文字列の連結。</summary>
[StackTraceHidden]
internal sealed class ConcatExpr(Expr[] values) : Expr(typeof(string))
{
    private readonly bool[] _needsCopy = [.. values.Select(x => Values.IsMutable(x.Type))];

    public override object? Eval(Frame f)
    {
        if (values.Length == 2)
        {
            return string.Concat(EvalText(f, 0), EvalText(f, 1));
        }

        var texts = new string?[values.Length];
        for (int i = 0; i < texts.Length; i++)
        {
            texts[i] = EvalText(f, i);
        }

        return string.Concat(texts);
    }

    private string? EvalText(Frame f, int index)
    {
        object? value = values[index].Eval(f);
        return (_needsCopy[index] ? Values.Copy(value!) : value)?.ToString();
    }

    public override void Emit(Emitter e)
    {
        if (values.Length <= 4)
        {
            foreach (Expr value in values)
            {
                EmitText(e, value);
            }

            var parameters = new Type[values.Length];
            Array.Fill(parameters, typeof(string));
            e.IL.Emit(OpCodes.Call, typeof(string).GetMethod(nameof(string.Concat), parameters)!);
            return;
        }

        e.IL.Emit(OpCodes.Ldc_I4, values.Length);
        e.IL.Emit(OpCodes.Newarr, typeof(string));
        for (int i = 0; i < values.Length; i++)
        {
            e.IL.Emit(OpCodes.Dup);
            e.IL.Emit(OpCodes.Ldc_I4, i);
            EmitText(e, values[i]);
            e.IL.Emit(OpCodes.Stelem_Ref);
        }

        e.IL.Emit(OpCodes.Call, typeof(string).GetMethod(nameof(string.Concat), [typeof(string[])])!);
    }

    private static void EmitText(Emitter e, Expr value)
    {
        value.Emit(e);
        if (value.Type != typeof(string))
        {
            e.IL.Emit(OpCodes.Call, typeof(ConcatExpr).GetMethod(nameof(ToText), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(value.Type));
        }
    }

    private static string? ToText<T>(T value) => value?.ToString();
}

/// <summary>補間文字列。部品は、そのままの文字列か、書式付きの値のどちらか。</summary>
[StackTraceHidden]
internal sealed class InterpolateExpr(string?[] literals, Expr?[] holes, int[] alignments, string?[] formats) : Expr(typeof(string))
{
    private readonly bool[] _needsCopy = [.. holes.Select(x => x is not null && Values.IsMutable(x.Type))];

    public override object? Eval(Frame f)
    {
        // 値を文字列にするのは、次の値を評価する前でなければならない。ToString の結果が後の評価で変わりうるため
        var handler = new DefaultInterpolatedStringHandler(0, holes.Length);
        for (int i = 0; i < literals.Length; i++)
        {
            if (literals[i] is { } literal)
            {
                handler.AppendLiteral(literal);
            }
            else
            {
                object? value = holes[i]!.Eval(f);
                handler.AppendFormatted(_needsCopy[i] ? Values.Copy(value!) : value, alignments[i], formats[i]);
            }
        }

        return handler.ToStringAndClear();
    }

    public override void Emit(Emitter e)
    {
        Type type = typeof(DefaultInterpolatedStringHandler);
        LocalBuilder handler = e.IL.DeclareLocal(type);
        e.IL.Emit(OpCodes.Ldloca, handler);
        e.IL.Emit(OpCodes.Ldc_I4, literals.Sum(x => x?.Length ?? 0));
        e.IL.Emit(OpCodes.Ldc_I4, holes.Count(x => x is not null));
        e.IL.Emit(OpCodes.Call, type.GetConstructor([typeof(int), typeof(int)])!);
        for (int i = 0; i < literals.Length; i++)
        {
            // 値の評価が例外を投げることもあるので、ハンドラーのアドレスをスタックに積んだままにしない
            if (literals[i] is { } literal)
            {
                e.IL.Emit(OpCodes.Ldloca, handler);
                e.IL.Emit(OpCodes.Ldstr, literal);
                e.IL.Emit(OpCodes.Call, type.GetMethod(nameof(DefaultInterpolatedStringHandler.AppendLiteral))!);
                continue;
            }

            Expr hole = holes[i]!;
            LocalBuilder value = e.EmitToTemporary(hole);
            e.IL.Emit(OpCodes.Ldloca, handler);
            e.IL.Emit(OpCodes.Ldloc, value);
            e.IL.Emit(OpCodes.Ldc_I4, alignments[i]);
            e.LoadString(formats[i]);
            e.IL.Emit(OpCodes.Call, s_append.MakeGenericMethod(hole.Type));
        }

        e.IL.Emit(OpCodes.Ldloca, handler);
        e.IL.Emit(OpCodes.Call, type.GetMethod(nameof(DefaultInterpolatedStringHandler.ToStringAndClear))!);
    }

    private static readonly MethodInfo s_append = typeof(DefaultInterpolatedStringHandler).GetMethods()
        .Single(x => x.IsGenericMethodDefinition && x.GetParameters().Length == 3);
}

[StackTraceHidden]
internal sealed class NullableValueExpr(Expr operand) : Expr(Nullable.GetUnderlyingType(operand.Type)!)
{
    public override object? Eval(Frame f)
        => operand.Eval(f) ?? throw new InvalidOperationException("Nullable object must have a value.");

    public override void Emit(Emitter e)
    {
        e.EmitAddressOf(operand);
        e.IL.Emit(OpCodes.Call, operand.Type.GetProperty("Value")!.GetMethod!);
    }
}

/// <summary>Nullable&lt;T&gt; のメンバーの呼び出し。解釈実行中の null は null のままなので、リフレクションでは呼び出せない。</summary>
[StackTraceHidden]
internal sealed class NullableMemberExpr(Expr instance, MethodInfo method, Expr[] arguments) : Expr(method.ReturnType)
{
    private readonly object? _default = Values.Default(Nullable.GetUnderlyingType(instance.Type)!);

    public override object? Eval(Frame f)
    {
        object? value = instance.Eval(f);
        object? argument = arguments.Length > 0 ? arguments[0].Eval(f) : null;
        return method.Name switch
        {
            "get_HasValue" => Values.Box(value is not null),
            "get_Value" => value ?? throw new InvalidOperationException("Nullable object must have a value."),
            nameof(Nullable<>.GetValueOrDefault) => value ?? (arguments.Length > 0 ? argument : _default),
            nameof(ToString) => value?.ToString() ?? "",
            nameof(GetHashCode) => Values.Box(value?.GetHashCode() ?? 0),
            nameof(Equals) => Values.Box(value is null ? argument is null : value.Equals(argument)),
            nameof(GetType) => (value ?? throw new NullReferenceException()).GetType(),
            _ => throw new NotSupportedException($"Nullable<T>.{method.Name}"),
        };
    }

    public override void Emit(Emitter e)
    {
        if (method.DeclaringType == typeof(object) && method.Name == nameof(GetType))
        {
            instance.Emit(e);
            e.Convert(instance.Type, typeof(object), isChecked: false);
            e.IL.Emit(OpCodes.Callvirt, method);
            return;
        }

        e.EmitAddressOf(instance);
        ParameterInfo[] parameters = method.GetParameters();
        for (int i = 0; i < arguments.Length; i++)
        {
            e.EmitAs(arguments[i], parameters[i].ParameterType);
        }

        if (method.DeclaringType != instance.Type)
        {
            e.IL.Emit(OpCodes.Constrained, instance.Type);
            e.IL.Emit(OpCodes.Callvirt, method);
        }
        else
        {
            e.IL.Emit(OpCodes.Call, method);
        }
    }
}

/// <summary>ブロックに入るたびに新しい箱を作る。ループの各周で作ったラムダが、別々の変数を捕捉するようになる。</summary>
[StackTraceHidden]
internal sealed class BoxExpr(int[] slots) : Expr(typeof(void))
{
    public override object? Eval(Frame f)
    {
        foreach (int slot in slots)
        {
            f.Slots[slot] = f.Function.CreateBox(slot, null);
        }

        return null;
    }

    public override void Emit(Emitter e)
    {
        foreach (int slot in slots)
        {
            e.CreateSlotBox(slot);
        }
    }
}
