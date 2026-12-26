using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;

namespace Cslive.Runtime;

/// <summary>ブロックの終わり。次にどのブロックへ進むかを決める。</summary>
[StackTraceHidden]
internal abstract class Terminator
{
    public int Line { get; init; }

    /// <summary>中断した後に再開するブロック。中断しないものは -1。</summary>
    public virtual int Resume => -1;

    /// <returns>次のブロックの番号、または Interpreter の特別な行き先。</returns>
    public abstract int Next(Frame f);

    public abstract void Emit(Emitter e, Region region);
}

[StackTraceHidden]
internal sealed class JumpEnd(int target) : Terminator
{
    public override int Next(Frame f) => target;

    public override void Emit(Emitter e, Region region) => e.Jump(region, target);
}

[StackTraceHidden]
internal sealed class BranchEnd(Expr condition, int whenTrue, int whenFalse) : Terminator
{
    public override int Next(Frame f) => condition.Test(f) ? whenTrue : whenFalse;

    public override void Emit(Emitter e, Region region)
    {
        Label otherwise = e.IL.DefineLabel();
        condition.Emit(e);
        e.IL.Emit(OpCodes.Brfalse, otherwise);
        e.Jump(region, whenTrue);
        e.IL.MarkLabel(otherwise);
        e.Jump(region, whenFalse);
    }
}

[StackTraceHidden]
internal sealed class ReturnEnd(Expr? value) : Terminator
{
    public override int Next(Frame f)
    {
        f.Result = value?.Eval(f);
        return Interpreter.Exit;
    }

    public override void Emit(Emitter e, Region region)
    {
        if (value is not null)
        {
            e.EmitResult(value);
        }

        e.Jump(region, Interpreter.Exit);
    }
}

[StackTraceHidden]
internal sealed class ThrowEnd(Expr exception) : Terminator
{
    public override int Next(Frame f) => throw SourceTrace.Reset((Exception?)exception.Eval(f)) ?? new NullReferenceException();

    public override void Emit(Emitter e, Region region)
    {
        exception.Emit(e);
        e.IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.Reset))!);
        e.IL.Emit(OpCodes.Throw);
    }
}

/// <summary>`throw;`。catch の本体は CLR の catch の外で動くので、捕まえておいた例外を投げ直す。</summary>
[StackTraceHidden]
internal sealed class RethrowEnd(int slot) : Terminator
{
    public override int Next(Frame f)
    {
        ExceptionDispatchInfo.Throw((Exception)f.Slots[slot]!);
        return Interpreter.Exit;
    }

    public override void Emit(Emitter e, Region region)
    {
        e.LoadSlot(slot);
        e.IL.Emit(OpCodes.Call, typeof(ExceptionDispatchInfo).GetMethod(nameof(ExceptionDispatchInfo.Throw), [typeof(Exception)])!);
        e.IL.Emit(OpCodes.Ldnull);
        e.IL.Emit(OpCodes.Throw);
    }
}

[StackTraceHidden]
internal sealed class EndFinallyEnd : Terminator
{
    public override int Next(Frame f) => Interpreter.EndFinally;

    public override void Emit(Emitter e, Region region) => e.EmitEndFinally(region);
}

[StackTraceHidden]
internal sealed class EndFilterEnd : Terminator
{
    public override int Next(Frame f) => Interpreter.EndFilter;

    public override void Emit(Emitter e, Region region) => e.EmitEndFilter();
}

[StackTraceHidden]
internal sealed class AwaitEnd(Expr value, Awaitable awaitable, int resume) : Terminator
{
    public override int Resume => resume;

    public override int Next(Frame f)
    {
        if (Begin(f, value.Eval(f), awaitable))
        {
            return resume;
        }

        f.Block = resume;
        f.IsSuspending = true;
        return Interpreter.Suspended;
    }

    public override void Emit(Emitter e, Region region)
    {
        Label suspend = e.IL.DefineLabel();
        LocalBuilder local = e.EmitToTemporary(value);
        e.LoadFrame();
        e.IL.Emit(OpCodes.Ldloc, local);
        e.Convert(value.Type, typeof(object), isChecked: false);
        e.LoadObject(awaitable, typeof(Awaitable));
        e.IL.Emit(OpCodes.Call, typeof(AwaitEnd).GetMethod(nameof(Begin), BindingFlags.Static | BindingFlags.NonPublic)!);
        e.IL.Emit(OpCodes.Brfalse, suspend);
        e.Jump(region, resume);
        e.IL.MarkLabel(suspend);
        e.EmitSuspend(region, resume);
    }

    /// <returns>すでに完了していて、待つ必要がなければ true。</returns>
    private static bool Begin(Frame f, object? value, Awaitable awaitable)
    {
        f.Awaitable = awaitable;
        f.Awaiter = awaitable.GetAwaiter(value ?? throw new NullReferenceException());
        return awaitable.IsCompleted(f.Awaiter);
    }
}

/// <summary>直前の await の結果。待っていた処理が失敗していれば、ここで例外が起きる。</summary>
[StackTraceHidden]
internal sealed class AwaitResultExpr(Type type) : Expr(type)
{
    public override object? Eval(Frame f) => GetResult(f);

    public override void Emit(Emitter e)
    {
        e.LoadFrame();
        e.IL.Emit(OpCodes.Call, typeof(AwaitResultExpr).GetMethod(nameof(GetResult), BindingFlags.Static | BindingFlags.NonPublic)!);
        if (Type == typeof(void))
        {
            e.IL.Emit(OpCodes.Pop);
        }
        else
        {
            e.IL.Emit(OpCodes.Unbox_Any, Type);
        }
    }

    private static object? GetResult(Frame f)
    {
        object awaiter = f.Awaiter!;
        f.Awaiter = null;
        return f.Awaitable!.GetResult(awaiter);
    }
}

[StackTraceHidden]
internal sealed class YieldEnd(Expr value, int resume) : Terminator
{
    public override int Resume => resume;

    public override int Next(Frame f)
    {
        f.Current = value.Eval(f);
        f.Block = resume;
        f.IsSuspending = true;
        return Interpreter.Suspended;
    }

    public override void Emit(Emitter e, Region region)
    {
        LocalBuilder local = e.EmitToTemporary(value);
        e.LoadFrame();
        e.IL.Emit(OpCodes.Ldloc, local);
        e.Convert(value.Type, typeof(object), isChecked: false);
        e.IL.Emit(OpCodes.Stfld, typeof(Frame).GetField(nameof(Frame.Current))!);
        e.EmitSuspend(region, resume);
    }
}
