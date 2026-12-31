using System.Collections.Concurrent;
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

/// <summary>ラムダやローカル関数が捕捉するもの。後のものほど、同じものとみなせる範囲が狭い。</summary>
internal enum CaptureKind
{
    None,
    Instance,
    Variables,
}

/// <summary>関数を特定の型引数の組について組み立てた、実行可能な形。</summary>
[StackTraceHidden]
internal sealed class FunctionCode
{
    /// <summary>解釈実行の本体。スタックトレースの中から、解釈実行している関数を見つけるための目印にもなる。</summary>
    public const string StepMethod = nameof(StepCore);

    private readonly Boxer?[] _boxers;
    private readonly List<FunctionCode> _children = [];
    private Block[]? _blocks;
    private volatile FunctionReplacement? _replacement;
    private volatile bool _isRetired;
    private CaptureKind? _captures;
    private ConditionalWeakTable<object, Closure>? _instanceClosures;
    private ConcurrentDictionary<Type, Func<Closure, Delegate>>? _exposedFactories;
    private Type? _marker;
    private static int s_markers;

    /// <param name="owner">この関数を持つメソッド。ラムダとローカル関数では null。</param>
    /// <param name="parent">この関数を宣言している関数。メソッドでは null。</param>
    public FunctionCode(IrNode node, TypeContext context, InterpretedMethod? owner, FunctionCode? parent)
    {
        Root = parent?.Root ?? this;
        parent?._children.Add(this);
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
        CapturesOnlyThis = info.CapturedNames is [FunctionInfo.CapturedThis];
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

    /// <summary>この関数を含む、最も外側の関数。</summary>
    public FunctionCode Root { get; }

    /// <summary>直接の内側にあるラムダとローカル関数。中身を組み立てるまでは空。</summary>
    public IReadOnlyList<FunctionCode> Children => Volatile.Read(ref _blocks) is null ? [] : _children;

    /// <summary>
    /// 実行中の編集で、メソッドが新しいものに置き換えられた。もう始まっている呼び出しは最後まで実行できるが、JIT した結果を新しく公開してはいけない。
    /// </summary>
    public bool IsRetired => Root._isRetired;

    /// <summary>代わりに呼び出すべき、編集後の関数。</summary>
    public FunctionReplacement? Replacement
    {
        get => _replacement;
        set => _replacement = value;
    }

    /// <summary>編集前の関数。これを指すクロージャーが、この関数に転送されてくる。</summary>
    public FunctionCode? Predecessor { get; set; }

    /// <summary>この関数を指すクロージャーが残っているかどうか。</summary>
    public UseMark Uses { get; } = new();

    /// <summary>ラムダやローカル関数が、外側の何を必要としているか。</summary>
    public CaptureKind Captures => _captures ??= GetCaptures([]);

    /// <summary>this だけを直接捕捉する。this が分かれば、クロージャーを取っておかなくても呼び出せる。</summary>
    public bool CapturesOnlyThis { get; }

    /// <summary>
    /// C# のコンパイラが、同じ型のインスタンスメソッドにするもの。
    /// ローカル関数を通して this を捕捉するものは、this ごとにクロージャーを取っておく必要がある。編集するときに手放せなくなるので、watch では対象にしない。
    /// </summary>
    public bool IsInstanceMethod => CapturesOnlyThis || (Captures == CaptureKind.Instance && !LiveUpdate.IsEnabled);

    /// <summary>
    /// ほかの関数と見分けるための型。橋渡しのメソッドの型引数にすると、関数ごとに別のメソッドになる。
    /// アプリの型を元に作るので、アプリが AssemblyLoadContext を解放すれば一緒に消える。
    /// </summary>
    public Type Marker => LazyInitializer.EnsureInitialized(ref _marker, CreateMarker);

    /// <summary>アプリに渡すデリゲートを作る処理。</summary>
    public Func<Closure, Delegate> GetExposedFactory(Type type)
        => LazyInitializer.EnsureInitialized(ref _exposedFactories, static () => new())
            .GetOrAdd(type, static (type, code) => Delegates.CreateExposedFactory(type, code), this);

    /// <summary>何も捕捉しないローカル関数。</summary>
    public Closure? SharedClosure { get; set; }

    /// <summary>this だけを捕捉するローカル関数を、this ごとに 1 つにまとめたもの。</summary>
    public ConditionalWeakTable<object, Closure> InstanceClosures => LazyInitializer.EnsureInitialized(ref _instanceClosures, static () => []);

    public Closure GetInstanceClosure(object self)
        => InstanceClosures.TryGetValue(self, out Closure? closure) ? closure : throw new InvalidOperationException();

    /// <summary><see cref="IsInstanceMethod"/> の場合に、this から、JIT した関数に渡すものを求める。</summary>
    public object GetEnvironment(object self) => CapturesOnlyThis ? self : GetInstanceClosure(self).Environment;

    /// <summary>何も捕捉しないラムダを、使い回すために取っておいたもの。</summary>
    public Delegate? SharedDelegate { get; set; }

    /// <summary>使い回すために取っておいたものを手放し、ほかから使われていなければ消えるようにする。</summary>
    public void ForgetShared()
    {
        SharedDelegate = null;
        SharedClosure = null;
        _instanceClosures = null;
    }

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

    public bool IsLambda => Info.Name.EndsWith(FunctionInfo.LambdaSuffix, StringComparison.Ordinal);

    public bool IsInstance => (Info.Flags & FunctionFlags.Instance) != 0;

    public bool IsAsync => (Info.Flags & FunctionFlags.Async) != 0;

    public bool IsIterator => (Info.Flags & FunctionFlags.Iterator) != 0;

    /// <summary>アプリの入口。編集されても、もう一度実行されることはない。</summary>
    public bool IsEntryPoint => (Info.Flags & FunctionFlags.EntryPoint) != 0;

    public bool IsConstructor => (Info.Flags & FunctionFlags.Constructor) != 0;

    /// <summary>構造体の this を参照で受け取り、書き換えることができる。</summary>
    public bool IsMutatingStruct => (Info.Flags & FunctionFlags.MutableThis) != 0;

    /// <summary>最後まで一気に実行できず、途中で中断しうる。</summary>
    public bool IsResumable => IsAsync || IsIterator;

    /// <summary>引数に書き込まれた値を、呼び出し元に返す必要がある。中断しうる関数は、引数の写しに対して動く。</summary>
    public bool WritesArguments => !IsResumable && (HasReferenceParameters || IsMutatingStruct);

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

    /// <summary>置き換えられたことにして、JIT した結果をもう使わせないようにする。Root を lock してから呼ぶ。</summary>
    public void Retire()
    {
        _isRetired = true;
        ClearNative(this);

        static void ClearNative(FunctionCode code)
        {
            code.Native.Typed = null;
            foreach (FunctionCode child in code.Children)
            {
                ClearNative(child);
            }
        }
    }

    /// <summary>通し番号を、配列の次元数の組み合わせで表す。新しい型をコンパイルせずに、違う型をいくらでも作れる。</summary>
    private Type CreateMarker()
    {
        const int Ranks = 31;
        Type marker = Root.Owner!.Slots;
        for (uint number = (uint)Interlocked.Increment(ref s_markers); number > 0; number /= Ranks)
        {
            marker = marker.MakeArrayType((int)(number % Ranks) + 2);
        }

        return marker;
    }

    private CaptureKind GetCaptures(HashSet<FunctionCode> visited)
    {
        var result = CaptureKind.None;
        if (!visited.Add(this))
        {
            return result;
        }

        for (int i = 0; i < Info.CapturedNames.Length; i++)
        {
            CaptureKind kind = Info.CapturedNames[i] == FunctionInfo.CapturedThis ? CaptureKind.Instance
                : LocalFunctions.TryGetValue(Info.CapturedTo[i], out FunctionCode? function) ? function.GetCaptures(visited)
                : CaptureKind.Variables;
            result = kind > result ? kind : result;
        }

        return result;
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
                    // もう使わないものを参照し続けると、アプリが手放したオブジェクトが回収されない
                    foreach (int slot in Blocks[frame.Block].Released)
                    {
                        frame.Slots[slot] = null;
                    }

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
