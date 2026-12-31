using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>ref / out / in 引数。</summary>
/// <param name="isObserved">呼び出しが例外で終わった後にも、渡した変数の値が使われうる。</param>
[StackTraceHidden]
internal sealed class RefArgumentExpr(Expr target, RefKind kind, bool isObserved) : Expr(target.Type)
{
    public Expr Target { get; } = target;

    public Location? Location { get; } = target as Location;

    public RefKind Kind { get; } = kind;

    /// <summary>
    /// 本物の参照を渡せるネイティブコードにする必要があるか。値を写して渡すと、ほかのスレッドやラムダと共有されうる場所では
    /// Interlocked などの原子性が失われ、例外が起きたときには、それまでに書き込まれた値が失われる。
    /// </summary>
    public bool NeedsAddress => isObserved || (Kind is RefKind.Ref or RefKind.ReadOnlyRef && Location is not (null or LocalExpr { Boxed: false }));

    /// <summary>
    /// 呼び出した後に、値を変数へ書き戻すか。読むだけの引数でも、`Unsafe.AsRef` を使って書き換えるライブラリがある。
    /// ほかと共有されないローカル変数なら、書き戻しても害はない。
    /// </summary>
    public bool IsWritten => Kind is RefKind.Ref or RefKind.Out || Location is LocalExpr { Boxed: false };

    public override object? Eval(Frame f) => throw new InvalidOperationException();

    public override void Emit(Emitter e)
    {
        if (Location is not null)
        {
            Location.EmitAddress(e);
        }
        else
        {
            e.EmitTemporaryAddress(Target);
        }
    }
}

/// <summary>配列や文字列から Span への変換。Span は object に入れられないので、これを含む式は必ずネイティブコードになる。</summary>
[StackTraceHidden]
internal sealed class SpanArgumentExpr(Expr value, Type type) : Expr(type)
{
    public override object? Eval(Frame f) => throw new InvalidOperationException();

    public override void Emit(Emitter e)
    {
        value.Emit(e);
        MethodInfo conversion = value.Type == typeof(string)
            ? typeof(MemoryExtensions).GetMethod(nameof(MemoryExtensions.AsSpan), [typeof(string)])!
            : Type.GetMethod("op_Implicit", [Type.GetGenericArguments()[0].MakeArrayType()])!;
        e.IL.Emit(OpCodes.Call, conversion);
    }
}

/// <summary>
/// リフレクションでは呼び出せない式。その式だけをその場でコンパイルして実行する。
/// </summary>
[StackTraceHidden]
internal sealed class NativeExpr(FunctionCode code, Expr inner) : Expr(inner.Type)
{
    private Func<Frame, object?>? _function;

    public override object? Eval(Frame f) => (_function ??= Emitter.CompileExpression(code, inner))(f);

    public override void Emit(Emitter e) => inner.Emit(e);

    public override void EmitEffect(Emitter e) => inner.EmitEffect(e);
}

/// <summary>引数の評価。通常の値と参照渡しが混ざったものを、順に評価して呼び出し後に書き戻す。</summary>
[StackTraceHidden]
internal readonly struct ArgumentList
{
    private readonly Expr[] _arguments;

    public ArgumentList(Expr[] arguments)
    {
        _arguments = arguments;
        HasReferences = arguments.Any(x => x is RefArgumentExpr);
    }

    public bool HasReferences { get; }

    public int Count => _arguments.Length;

    public Expr this[int index] => _arguments[index];

    /// <param name="offset">結果の先頭に空けておく数。this を入れる場合に使う。</param>
    public object?[] Eval(Frame f, out Target[]? targets, int offset = 0)
    {
        targets = HasReferences ? new Target[_arguments.Length] : null;
        object?[] values = _arguments.Length + offset == 0 ? [] : new object?[_arguments.Length + offset];
        for (int i = 0; i < _arguments.Length; i++)
        {
            if (_arguments[i] is not RefArgumentExpr reference)
            {
                values[i + offset] = _arguments[i].Eval(f);
            }
            else if (reference.Location is not { } location)
            {
                values[i + offset] = reference.Target.Eval(f);
            }
            else
            {
                targets![i] = location.Resolve(f);
                values[i + offset] = reference.Kind == RefKind.Out ? Values.Default(reference.Type) : location.Load(f, targets[i]);
            }
        }

        return values;
    }

    public void WriteBack(Frame f, object?[] values, Target[]? targets, int offset = 0)
    {
        if (targets is null)
        {
            return;
        }

        for (int i = 0; i < targets.Length; i++)
        {
            if (_arguments[i] is RefArgumentExpr { IsWritten: true, Location: { } location })
            {
                location.Store(f, targets[i], values[i + offset]);
            }
        }
    }

    public void Emit(Emitter e, MethodBase method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        for (int i = 0; i < _arguments.Length; i++)
        {
            if (_arguments[i] is RefArgumentExpr || _arguments[i].Type.IsByRefLike)
            {
                _arguments[i].Emit(e);
            }
            else
            {
                e.EmitAs(_arguments[i], parameters[i].ParameterType);
            }
        }
    }
}

[StackTraceHidden]
internal sealed class CallExpr : Expr
{
    private readonly MethodInfo _method;
    private readonly Expr? _instance;
    private readonly ArgumentList _arguments;
    private readonly bool _isNonVirtual;
    private readonly int _id;

    // 値型のメソッドは自分自身を書き換えうるので、写しに対して呼び出し、結果を元の場所に戻す
    private readonly bool _mutatesInstance;
    private readonly Location? _instanceLocation;
    private MethodInvoker? _invoker;
    private InterpretedMethod? _direct;

    public CallExpr(MethodInfo method, Expr? instance, Expr[] arguments, CallKind kind, int id, bool isConstructor)
        : base(method.ReturnType.IsByRef ? method.ReturnType.GetElementType()! : method.ReturnType)
    {
        _method = method;
        _instance = instance;
        _arguments = new ArgumentList(arguments);
        _isNonVirtual = kind == CallKind.NonVirtual && method.IsVirtual;
        _id = _isNonVirtual || (method.IsVirtual && !method.IsFinal && !method.DeclaringType!.IsValueType) || !InterpretedMethod.Exists(method, id) ? -1 : id;
        _mutatesInstance = instance is { Type.IsValueType: true } && CanMutate(method, instance.Type);
        _instanceLocation = _mutatesInstance && IsWritable(instance!, isConstructor) ? (Location)instance! : null;
        IsNative = _isNonVirtual
            || method is DynamicMethod
            // ref 構造体のメソッドは、静的なものでもリフレクションでは呼び出せない
            || method.DeclaringType is { IsByRefLike: true }
            || arguments.Any(x => x.Type.IsByRefLike || x is RefArgumentExpr { NeedsAddress: true })
            || instance is { Type.IsByRefLike: true }
            || _instanceLocation is not null and not LocalExpr { Boxed: false }
            || (_id < 0 && CallerLookup.IsUsedBy(method));
    }

    /// <summary>リフレクションでは正しく呼び出せないので、ネイティブコードにする必要がある。</summary>
    public bool IsNative { get; }

    public override object? Eval(Frame f)
    {
        object? self = null;
        Target target = default;
        if (_instanceLocation is not null)
        {
            target = _instanceLocation.Resolve(f);
            self = Values.Copy(_instanceLocation.Load(f, target)!);
        }
        else if (_instance is not null)
        {
            self = _instance.Eval(f);
            if (_mutatesInstance)
            {
                self = Values.Copy(self!);
            }
        }

        if (_id < 0 && !_arguments.HasReferences && _arguments.Count <= 4 && _instanceLocation is null)
        {
            return InvokeSimple(f, self);
        }

        if (_instanceLocation is not null)
        {
            // リフレクションは箱の中身を直接書き換えるので、途中で例外が起きても、それまでの変更を反映できる
            object?[] values = _arguments.Eval(f, out Target[]? references);
            object? returned;
            try
            {
                returned = (_invoker ??= MethodInvoker.Create(_method)).Invoke(self, values.AsSpan());
            }
            finally
            {
                _instanceLocation.Store(f, target, self);
            }

            _arguments.WriteBack(f, values, references);
            return returned;
        }

        // 解釈実行するメソッドには、this も引数の 1 つとして渡す
        int offset = _id >= 0 && _instance is not null ? 1 : 0;
        object?[] arguments = _arguments.Eval(f, out Target[]? targets, offset);
        if (_instance is not null && self is null)
        {
            throw new NullReferenceException();
        }

        object? result;
        if (_id < 0)
        {
            result = (_invoker ??= MethodInvoker.Create(_method)).Invoke(self, arguments.AsSpan());
        }
        else
        {
            if (offset > 0)
            {
                arguments[0] = self;
            }

            result = (_direct ??= InterpretedMethod.Prepare(_method, _id)).CallDirectly(arguments);
        }

        _arguments.WriteBack(f, arguments, targets, offset);
        return result;
    }

    public override void Emit(Emitter e)
    {
        ILGenerator il = e.IL;
        bool isSelf = _id >= 0 && e.IsCurrentMethod(_method, _id);
        if (isSelf)
        {
            e.LoadConstants();
        }

        bool isValueInstance = _instance is { Type.IsValueType: true };
        if (_instance is not null)
        {
            if (!isValueInstance)
            {
                _instance.Emit(e);
            }
            else if (_instanceLocation is not null)
            {
                _instanceLocation.EmitAddress(e);
            }
            else
            {
                e.EmitTemporaryAddress(_instance);
            }
        }

        _arguments.Emit(e, _method);
        if (isSelf)
        {
            il.Emit(OpCodes.Call, e.Method);
        }
        else if (isValueInstance && _method.DeclaringType != _instance!.Type)
        {
            il.Emit(OpCodes.Constrained, _instance.Type);
            il.Emit(OpCodes.Callvirt, _method);
        }
        else
        {
            // 仮想でないインスタンスメソッドも、対象が null なら例外になるように callvirt で呼ぶ
            il.Emit(_method.IsStatic || _isNonVirtual || isValueInstance ? OpCodes.Call : OpCodes.Callvirt, _method);
        }

        if (_method.ReturnType.IsByRef)
        {
            il.Emit(OpCodes.Ldobj, Type);
        }
    }

    private object? InvokeSimple(Frame f, object? self)
    {
        MethodInvoker invoker = _invoker ??= MethodInvoker.Create(_method);
        object? a = _arguments.Count > 0 ? _arguments[0].Eval(f) : null;
        object? b = _arguments.Count > 1 ? _arguments[1].Eval(f) : null;
        object? c = _arguments.Count > 2 ? _arguments[2].Eval(f) : null;
        object? d = _arguments.Count > 3 ? _arguments[3].Eval(f) : null;
        if (_instance is not null && self is null)
        {
            throw new NullReferenceException();
        }

        return _arguments.Count switch
        {
            0 => invoker.Invoke(self),
            1 => invoker.Invoke(self, a),
            2 => invoker.Invoke(self, a, b),
            3 => invoker.Invoke(self, a, b, c),
            _ => invoker.Invoke(self, a, b, c, d),
        };
    }

    // init アクセサーは、読み取り専用の構造体でも自分自身を書き換える
    private static bool CanMutate(MethodInfo method, Type type)
        => method.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit))
            || !type.IsPrimitive && !type.IsEnum && type != typeof(decimal)
            && !method.IsDefined(typeof(IsReadOnlyAttribute)) && !type.IsDefined(typeof(IsReadOnlyAttribute))
            && !(type.Assembly == typeof(object).Assembly
                && (method.Name is nameof(ToString) or nameof(GetHashCode) or nameof(Equals) or nameof(GetType) || method.Name.StartsWith("get_", StringComparison.Ordinal)));

    /// <summary>readonly フィールドに入った構造体のメソッドは、写しに対して呼び出される。</summary>
    private static bool IsWritable(Expr expression, bool isConstructor) => expression switch
    {
        LocalExpr => true,
        FieldExpr field => (!field.Field.IsInitOnly || isConstructor)
            && (field.Instance is not { Type.IsValueType: true } || IsWritable(field.Instance, isConstructor)),
        ElementExpr => true,
        _ => false,
    };
}

[StackTraceHidden]
internal sealed class NewExpr(ConstructorInfo constructor, Expr[] arguments) : Expr(constructor.DeclaringType!)
{
    private readonly ArgumentList _arguments = new(arguments);
    private ConstructorInvoker? _invoker;

    public bool IsNative { get; } = arguments.Any(x => x.Type.IsByRefLike || x is RefArgumentExpr { NeedsAddress: true })
        || constructor.DeclaringType!.IsByRefLike
        || CallerLookup.IsUsedBy(constructor);

    public override object? Eval(Frame f)
    {
        object?[] values = _arguments.Eval(f, out Target[]? targets);
        object result = (_invoker ??= ConstructorInvoker.Create(constructor)).Invoke(values.AsSpan());
        _arguments.WriteBack(f, values, targets);
        return result;
    }

    public override void Emit(Emitter e)
    {
        _arguments.Emit(e, constructor);
        e.IL.Emit(OpCodes.Newobj, constructor);
    }
}

[StackTraceHidden]
internal sealed class DelegateInvokeExpr(Expr target, Expr[] arguments) : Expr(target.Type.GetMethod("Invoke")!.ReturnType)
{
    private readonly ArgumentList _arguments = new(arguments);
    private readonly MethodInfo _invoke = target.Type.GetMethod("Invoke")!;
    private MethodInvoker? _invoker;

    public bool IsNative { get; } = arguments.Any(x => x.Type.IsByRefLike || x is RefArgumentExpr { NeedsAddress: true });

    public override object? Eval(Frame f)
    {
        object? function = target.Eval(f);
        object?[] values = _arguments.Eval(f, out Target[]? targets);
        object? result = (_invoker ??= MethodInvoker.Create(_invoke)).Invoke(function ?? throw new NullReferenceException(), values.AsSpan());
        _arguments.WriteBack(f, values, targets);
        return result;
    }

    public override void Emit(Emitter e)
    {
        target.Emit(e);
        _arguments.Emit(e, _invoke);
        e.IL.Emit(OpCodes.Callvirt, _invoke);
    }
}

/// <summary>メソッドグループからのデリゲートの作成。</summary>
[StackTraceHidden]
internal sealed class MethodDelegateExpr(Type type, MethodInfo method, Expr? target, bool isNonVirtual) : Expr(type)
{
    public bool IsNative => isNonVirtual && method.IsVirtual;

    public override object? Eval(Frame f)
    {
        if (target is null)
        {
            return Delegate.CreateDelegate(Type, method);
        }

        object? self = target.Eval(f);
        if (self is null && !method.IsStatic)
        {
            throw new NullReferenceException();
        }

        return Delegate.CreateDelegate(Type, target.Type.IsValueType ? Values.Copy(self!) : self, method);
    }

    public override void Emit(Emitter e)
    {
        if (target is null)
        {
            e.IL.Emit(OpCodes.Ldnull);
        }
        else
        {
            target.Emit(e);
            e.Convert(target.Type, typeof(object), isChecked: false);
        }

        if (method.IsVirtual && !isNonVirtual)
        {
            e.IL.Emit(OpCodes.Dup);
            e.IL.Emit(OpCodes.Ldvirtftn, method);
        }
        else
        {
            e.IL.Emit(OpCodes.Ldftn, method);
        }

        e.IL.Emit(OpCodes.Newobj, Type.GetConstructor([typeof(object), typeof(nint)])!);
    }
}

/// <summary>関数と、それが捕捉した変数の組。</summary>
[StackTraceHidden]
internal sealed class Closure(FunctionCode code, object?[] captured)
{
    // この関数を指すものがまだ残っているかどうかを、後から調べるための目印
    private readonly object? _use = LiveUpdate.IsEnabled ? code.Uses.Add() : null;

    private Delegate? _delegate;
    private Dictionary<Type, Delegate>? _conversions;
    private Closure? _replacement;

    public FunctionCode Code { get; } = code;

    public object?[] Captured { get; } = captured;

    /// <summary>JIT した関数の先頭の引数として渡すもの。this だけを捕捉するものでは this そのもの、それ以外では捕捉した変数の配列。</summary>
    public object Environment { get; } = code.CapturesOnlyThis ? captured[0]! : captured;

    public static object?[] Capture(FunctionCode code, Frame f)
    {
        int[] sources = code.Info.CapturedFrom;
        var captured = new object?[sources.Length];
        for (int i = 0; i < captured.Length; i++)
        {
            captured[i] = f.Slots[sources[i]];
        }

        return captured;
    }

    /// <summary>デリゲートとして、エンジンの外から呼ばれたときの入口。</summary>
    public object? Invoke(ReadOnlySpan<object?> arguments)
    {
        bool isCompleted = false;
        try
        {
            object? result = Run(arguments, out _);
            isCompleted = true;
            return result;
        }
        catch (Exception e) when (SourceTrace.Publish(e))
        {
            throw;
        }
        finally
        {
            if (!isCompleted)
            {
                SourceTrace.Complete();
            }
        }
    }

    /// <summary>this だけを捕捉する関数を呼び出す。</summary>
    public static object? InvokeOn(FunctionCode code, object self, ReadOnlySpan<object?> arguments)
        => (code.CapturesOnlyThis ? new Closure(code, [self]) : code.GetInstanceClosure(self)).Invoke(arguments);

    /// <param name="frame">実行に使ったフレーム。編集されていれば、<see cref="Code"/> とは別の関数のものになる。</param>
    public object? Run(ReadOnlySpan<object?> arguments, out Frame frame)
    {
        Closure current = this;
        while (current.Code.Replacement is { } replacement)
        {
            current = current._replacement ??= new Closure(replacement.Code, replacement.Rearrange(current.Captured));
        }

        FunctionCode code = current.Code;
        code.Prepare();
        Jit.CountCall(code);
        frame = code.CreateFrame(arguments, current.Captured);
        return code.Run(frame);
    }

    /// <summary>
    /// ローカル関数を変換したデリゲート。`+=` で登録したものを `-=` で外せるように、等しくなるべきものには同じものを返す。
    /// C# のコンパイラは、何も捕捉しない関数を静的メソッドに、this だけを捕捉する関数をインスタンスメソッドにするので、
    /// 外側のメソッドの別の呼び出しで作ったものとも等しくなる。
    /// </summary>
    public Delegate Convert(Type type, Facade? facade)
    {
        if (Code.IsInstanceMethod && facade is null)
        {
            return Code.GetExposedFactory(type)(this);
        }

        Closure shared = Code.Captures switch
        {
            CaptureKind.None => Code.SharedClosure ??= this,
            CaptureKind.Instance when FindInstance([]) is { } instance => Code.InstanceClosures.GetValue(instance, _ => this),
            _ => this,
        };
        lock (shared)
        {
            Dictionary<Type, Delegate> conversions = shared._conversions ??= [];
            if (!conversions.TryGetValue(type, out Delegate? converted))
            {
                converted = facade?.Create(type, shared) ?? Code.GetExposedFactory(type)(shared);
                conversions.Add(type, converted);
            }

            return converted;
        }
    }

    /// <summary>捕捉した this。ほかのローカル関数を通して捕捉していることもある。</summary>
    public object? FindInstance(HashSet<Closure> visited)
    {
        if (!visited.Add(this))
        {
            return null;
        }

        int index = Array.IndexOf(Code.Info.CapturedNames, FunctionInfo.CapturedThis);
        return index >= 0 ? Captured[index]
            : Captured.OfType<StrongBox<Closure>>().Select(x => x.Value?.FindInstance(visited)).FirstOrDefault(x => x is not null);
    }

    /// <summary>ローカル関数として呼び出すための、標準の型 (Func など) のデリゲート。</summary>
    public Delegate GetDelegate() => _delegate ??= Delegates.Create(Delegates.GetDefaultType(Code), this);
}

/// <summary>
/// 殻の中に用意された、元のラムダと同じ引数名や属性を持つメソッド。デリゲートの中のメソッドを調べる API のために、これを通して呼び出す。
/// </summary>
[StackTraceHidden]
internal sealed class Facade(Type type)
{
    private readonly ConstructorInfo _constructor = type.GetConstructors()[0];
    private readonly MethodInfo _method = type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)[0];

    public Delegate Create(Type delegateType, Closure closure) => _method.CreateDelegate(delegateType, _constructor.Invoke([closure.GetDelegate()]));
}

/// <summary>ラムダ式。評価すると、捕捉した変数を抱えたデリゲートになる。</summary>
[StackTraceHidden]
internal sealed class LambdaExpr(FunctionCode code, Type type, Facade? facade) : Expr(type)
{
    private Func<Closure, Delegate>? _factory;

    public override object? Eval(Frame f) => code.SharedDelegate ?? CreateDelegate(Closure.Capture(code, f));

    public override void Emit(Emitter e)
    {
        e.LoadObject(this, typeof(LambdaExpr));
        e.LoadCaptures(code);
        e.IL.Emit(OpCodes.Call, typeof(LambdaExpr).GetMethod(nameof(CreateDelegate), BindingFlags.Instance | BindingFlags.NonPublic)!);
        e.IL.Emit(OpCodes.Castclass, Type);
    }

    private Delegate CreateDelegate(object?[] captured)
    {
        // C# と同じく、何も捕捉しないラムダは一度だけ作って使い回す。何も捕捉しないローカル関数を呼ぶだけのものも同じ
        if (code.SharedDelegate is { } shared)
        {
            return shared;
        }

        var closure = new Closure(code, captured);
        Delegate created = facade?.Create(Type, closure) ?? (_factory ??= Delegates.CreateExposedFactory(Type, code))(closure);
        if (code.Captures == CaptureKind.None)
        {
            code.SharedDelegate = created;
        }

        return created;
    }
}

/// <summary>ローカル関数の宣言。</summary>
[StackTraceHidden]
internal sealed class LocalFunctionExpr(LocalExpr variable, FunctionCode code) : Expr(typeof(void))
{
    public override object? Eval(Frame f)
    {
        variable.Store(f, new Closure(code, Closure.Capture(code, f)));
        return null;
    }

    public override void Emit(Emitter e)
    {
        variable.EmitPrepare(e);
        e.LoadObject(code, typeof(FunctionCode));
        e.LoadCaptures(code);
        e.IL.Emit(OpCodes.Newobj, typeof(Closure).GetConstructors()[0]);
        variable.EmitStore(e);
    }
}

[StackTraceHidden]
internal sealed class LocalFunctionCallExpr(LocalExpr function, FunctionCode code, Expr[] arguments) : Expr(code.ReturnType)
{
    private readonly ArgumentList _arguments = new(arguments);
    private MethodInvoker? _invoker;

    // JIT は複数のスレッドで同時に行われうるが、余分に作られても困らない
    private DynamicMethod? _caller;

    public bool IsNative { get; } = arguments.Any(x => x is RefArgumentExpr { NeedsAddress: true });

    public override object? Eval(Frame f)
    {
        var closure = (Closure)function.Eval(f)!;
        object?[] values = _arguments.Eval(f, out Target[]? targets);
        if (targets is not null)
        {
            object? result = Delegates.InvokeWithReferences(closure, values);
            _arguments.WriteBack(f, values, targets);
            return result;
        }

        if (code.Native.Typed is null)
        {
            // エンジンの中から呼んでいるので、例外が出ていくときに外から見えるようにする必要はない
            return closure.Run(values, out _);
        }

        Delegate target = closure.GetDelegate();
        return (_invoker ??= MethodInvoker.Create(target.GetType().GetMethod("Invoke")!)).Invoke(target, values.AsSpan());
    }

    public override void Emit(Emitter e)
    {
        if (_arguments.HasReferences)
        {
            EmitWithReferences(e);
            return;
        }

        if (e.IsCurrentFunction(code))
        {
            // 自分自身の再帰呼び出し。捕捉した変数も同じなので、デリゲートを経由せずに直接呼べる
            e.LoadConstants();
            e.LoadCapturedArgument();
            EmitArguments(e);
            e.IL.Emit(OpCodes.Call, e.Method);
            return;
        }

        Type type = Delegates.GetDefaultType(code);
        function.Emit(e);
        e.IL.Emit(OpCodes.Call, typeof(Closure).GetMethod(nameof(Closure.GetDelegate))!);
        e.IL.Emit(OpCodes.Castclass, type);
        EmitArguments(e);
        e.IL.Emit(OpCodes.Callvirt, type.GetMethod("Invoke")!);
    }

    private void EmitArguments(Emitter e)
    {
        for (int i = 0; i < _arguments.Count; i++)
        {
            e.EmitAs(_arguments[i], code.ParameterTypes[i]);
        }
    }

    /// <summary>out 引数を持つローカル関数。</summary>
    private void EmitWithReferences(Emitter e)
    {
        function.Emit(e);
        for (int i = 0; i < _arguments.Count; i++)
        {
            if (_arguments[i] is RefArgumentExpr reference)
            {
                reference.Emit(e);
            }
            else
            {
                e.EmitAs(_arguments[i], code.ParameterTypes[i]);
            }
        }

        e.IL.Emit(OpCodes.Call, _caller ??= Delegates.GetCaller(code, Array.ConvertAll(arguments, x => (x as RefArgumentExpr)?.Kind)));
    }
}

[StackTraceHidden]
internal sealed class LocalFunctionDelegateExpr(LocalExpr function, Type type, Facade? facade) : Expr(type)
{
    public override object? Eval(Frame f) => CreateDelegate((Closure)function.Eval(f)!);

    public override void Emit(Emitter e)
    {
        e.LoadObject(this, typeof(LocalFunctionDelegateExpr));
        function.Emit(e);
        e.IL.Emit(OpCodes.Call, typeof(LocalFunctionDelegateExpr).GetMethod(nameof(CreateDelegate), BindingFlags.Instance | BindingFlags.NonPublic)!);
        e.IL.Emit(OpCodes.Castclass, Type);
    }

    private Delegate CreateDelegate(Closure closure) => closure.Convert(Type, facade);
}
