using System.Diagnostics;
using System.Runtime.CompilerServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>関数の 1 回の呼び出しに対応する作業領域。await や yield で中断している間も残る。</summary>
[StackTraceHidden]
internal sealed class Frame(FunctionCode function, object?[] slots)
{
    public FunctionCode Function = function;

    /// <summary>this、引数、ローカル変数。捕捉される変数は値の代わりに StrongBox が入る。</summary>
    public object?[] Slots = slots;

    public object? Result;

    /// <summary>実行中の文の行番号。例外の報告に使う。</summary>
    public int Line;

    /// <summary>次に実行する (または再開する) ブロック。</summary>
    public int Block;

    /// <summary>中断するために領域を抜けている途中。finally を実行してはいけない。</summary>
    public bool IsSuspending;

    /// <summary>await を含む finally が終わり、待たせておいた例外を投げ直している。この関数の位置はもう記録してある。</summary>
    public bool IsRethrowing;

    /// <summary>イテレーターが途中で破棄された。再開した位置から直ちに抜け、finally だけを実行する。</summary>
    public bool IsDisposing;

    /// <summary>yield return した値。</summary>
    public object? Current;

    /// <summary>待っている処理。</summary>
    public object? Awaiter;

    public Awaitable? Awaitable;

    // JIT したコードから使う、型付きの読み書き。まだ代入されていないスロットは null なので既定値として扱う
    public static T Get<T>(Frame f, int slot) => f.Slots[slot] is { } value ? (T)value : default!;

    public static void Set<T>(Frame f, int slot, T value) => f.Slots[slot] = value;
}

/// <summary>関数を特定の型引数の組について組み立てた、実行可能な形。</summary>
[StackTraceHidden]
internal sealed class FunctionCode
{
    /// <summary>解釈実行の本体。スタックトレースの中から、解釈実行している関数を見つけるための目印にもなる。</summary>
    public const string StepMethod = nameof(StepCore);

    private readonly Boxer?[] _boxers;
    private Block[]? _blocks;

    public FunctionCode(IrNode node, TypeContext context, InterpretedMethod? owner)
    {
        var info = (FunctionInfo)node.Operands[0]!;
        Node = node;
        Info = info;
        Context = context;
        Owner = owner;
        ReturnType = context.GetType(info.ReturnType);
        SlotTypes = Array.ConvertAll(info.SlotTypes, x => x.Length == 0 ? typeof(Closure) : context.GetType(x));
        Boxed = new bool[SlotTypes.Length];
        _boxers = new Boxer?[SlotTypes.Length];
        foreach (int slot in info.BoxedSlots)
        {
            Boxed[slot] = true;
            _boxers[slot] = Boxer.For(SlotTypes[slot]);
        }

        ParameterTypes = SlotTypes[FirstParameter..(FirstParameter + info.ParameterCount)];
    }

    /// <summary>組み立てる前の IR。</summary>
    public IrNode Node { get; }

    public FunctionInfo Info { get; }

    public TypeContext Context { get; }

    public Type ReturnType { get; }

    public Type[] SlotTypes { get; }

    public Type[] ParameterTypes { get; }

    public bool[] Boxed { get; }

    /// <summary>この関数を持つメソッド。ラムダとローカル関数では null。</summary>
    public InterpretedMethod? Owner { get; }

    public Block[] Blocks => _blocks!;

    public Region[] Regions { get; private set; } = [];

    /// <summary>async メソッドやイテレーターを開始する関数。</summary>
    public Func<Frame, object?>? Starter { get; set; }

    /// <summary>スロットに入るローカル関数の中身。</summary>
    public Dictionary<int, FunctionCode> LocalFunctions { get; } = [];

    /// <summary>JIT の状態。</summary>
    public NativeCode Native { get; } = new();

    /// <summary>out 引数があり、呼び出し元に結果を返す必要がある。</summary>
    public bool HasReferenceParameters => (Info.Flags & FunctionFlags.HasOutParameters) != 0;

    public bool IsInstance => (Info.Flags & FunctionFlags.Instance) != 0;

    public bool IsAsync => (Info.Flags & FunctionFlags.Async) != 0;

    public bool IsIterator => (Info.Flags & FunctionFlags.Iterator) != 0;

    public bool IsConstructor => (Info.Flags & FunctionFlags.Constructor) != 0;

    /// <summary>構造体の this を参照で受け取り、書き換えることができる。</summary>
    public bool IsMutatingStruct => (Info.Flags & FunctionFlags.MutableThis) != 0;

    /// <summary>最後まで一気に実行できず、途中で中断しうる。</summary>
    public bool IsResumable => IsAsync || IsIterator;

    public int FirstParameter => IsInstance ? 1 : 0;

    /// <summary>中身を組み立てる。最初に呼ばれたときに一度だけ行う。</summary>
    public void Prepare()
    {
        if (_blocks is not null)
        {
            return;
        }

        lock (_boxers)
        {
            if (_blocks is null)
            {
                (Regions, Block[] blocks) = NodeBuilder.Build(this);
                Volatile.Write(ref _blocks, blocks);
            }
        }
    }

    /// <summary>捕捉した変数のうち、ローカル関数が入っているものを引き継ぐ。</summary>
    public void InheritLocalFunctions(FunctionCode outer)
    {
        for (int i = 0; i < Info.CapturedFrom.Length; i++)
        {
            if (outer.LocalFunctions.TryGetValue(Info.CapturedFrom[i], out FunctionCode? function))
            {
                LocalFunctions[Info.CapturedTo[i]] = function;
            }
        }
    }

    public object? CreateBox(int slot, object? value) => _boxers[slot]!.CreateBox(value);

    /// <param name="arguments">インスタンスメソッドでは先頭が this になる。</param>
    public Frame CreateFrame(ReadOnlySpan<object?> arguments, object?[]? captured)
    {
        var slots = new object?[SlotTypes.Length];
        for (int slot = 0; slot < arguments.Length; slot++)
        {
            slots[slot] = Boxed[slot] ? _boxers[slot]!.CreateBox(arguments[slot]) : arguments[slot];
        }

        if (captured is not null)
        {
            int[] targets = Info.CapturedTo;
            for (int i = 0; i < targets.Length; i++)
            {
                slots[targets[i]] = captured[i];
            }
        }

        return new Frame(this, slots);
    }

    /// <summary>書き換えられた引数 (out 引数や、構造体の this) を呼び出し元に返す。</summary>
    public void CopyArguments(Frame frame, object?[] arguments)
    {
        for (int slot = 0; slot < arguments.Length; slot++)
        {
            if (!Boxed[slot])
            {
                arguments[slot] = frame.Slots[slot];
            }
        }
    }

    /// <summary>関数を実行して結果を返す。async やイテレーターの場合は、その入れ物 (Task など) を返す。</summary>
    public object? Run(Frame frame)
    {
        if (IsResumable)
        {
            return Resumable.Start(this, frame);
        }

        Step(frame);
        return frame.Result;
    }

    /// <summary>完了するか、await や yield で中断するまで実行する。</summary>
    /// <returns>完了したら true。</returns>
    public bool Step(Frame frame) => StackGuard.HasSpace() ? StepCore(frame) : StepOnNewStack(frame);

    // ラムダが引数を捕捉するので、よく通る Step とは分けておく。同じメソッドに書くと、呼び出しのたびに割り当てが起きる
    private bool StepOnNewStack(Frame frame) => StackGuard.Run(() => StepCore(frame));

    [StackTraceHidden]
    private bool StepCore(Frame frame)
    {
        try
        {
            while (true)
            {
                frame.IsSuspending = false;
                FrameUnit? unit = Native.GetUnit(frame.Block);
                int status = unit is null ? Interpreter.Run(frame, Regions[0], frame.Block) : unit(frame, frame.Block);
                if (status == Interpreter.Exit)
                {
                    return true;
                }

                if (status == Interpreter.Suspended)
                {
                    return false;
                }

                // JIT が済んだので、続きをネイティブコードで実行する
                Debug.Assert(status == Interpreter.Switched);
            }
        }
        catch (Exception e) when (SourceTrace.Record(e, frame))
        {
            // Record は常に false を返すので、ここには来ない。例外を捕まえずに発生位置だけを記録している
            throw;
        }
    }
}
