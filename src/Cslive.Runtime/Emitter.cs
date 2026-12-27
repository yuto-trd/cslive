using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>JIT できない処理が見つかった。その関数は解釈実行のまま続ける。</summary>
[StackTraceHidden]
internal sealed class JitUnsupportedException(string message) : Exception(message);

/// <summary>フレームを受け取り、指定したブロックから続きを実行するネイティブコード。</summary>
internal delegate int FrameUnit(Frame frame, int start);

/// <summary>
/// ノードの木から IL を生成し、CLR の JIT でネイティブコードにする。単位は次の 3 つ。
/// 関数: 引数を型付きのまま受け取り、最初から最後まで実行する。
/// フレーム: 解釈実行と同じフレームを受け取り、途中のブロックから続ける (ループの途中や await の後)。
/// 式: リフレクションでは呼び出せない式を 1 つだけ実行する。
/// </summary>
[StackTraceHidden]
internal sealed class Emitter
{
    /// <summary>関数全体ではなく、一部分だけをコンパイルしたメソッドの名前に付ける。</summary>
    public const string InternalPrefix = "cslive:";

    private static readonly FieldInfo s_isSuspending = typeof(Frame).GetField(nameof(Frame.IsSuspending))!;
    private static readonly FieldInfo s_isDisposing = typeof(Frame).GetField(nameof(Frame.IsDisposing))!;
    private static readonly FieldInfo s_block = typeof(Frame).GetField(nameof(Frame.Block))!;
    private static readonly FieldInfo s_line = typeof(Frame).GetField(nameof(Frame.Line))!;
    private static readonly FieldInfo s_result = typeof(Frame).GetField(nameof(Frame.Result))!;

    private readonly List<object> _constants = [];

    // スロットの置き場所。引数として受け取ったものはその番号、それ以外は IL のローカル変数
    private readonly int[] _arguments;
    private readonly LocalBuilder?[] _locals;
    private readonly bool[] _isModified;

    private readonly Type[] _parameters;
    private readonly bool _hasFrame;
    private readonly bool _isClosure;
    private readonly InterpretedMethod? _currentMethod;
    private readonly int[] _entries;

    private readonly Label[] _labels = [];
    private readonly Dictionary<int, Label> _resumeLabels = [];
    private readonly Dictionary<Region, Label> _tryLabels = [];
    private readonly Dictionary<Region, List<object>> _items = [];
    private readonly Dictionary<Region, SortedSet<int>> _finallyTargets = [];
    private Label _exit;
    private Label _suspend;
    private Label _handlerEnd;
    private int _filterTarget;
    private bool _isProtected;
    private LocalBuilder? _state;
    private LocalBuilder? _result;
    private LocalBuilder? _currentLine;
    private int _lastLine;

    private Emitter(FunctionCode code, Type returnType, Type[] parameters, bool hasFrame, bool isClosure, InterpretedMethod? currentMethod, int[] entries)
    {
        Code = code;
        _parameters = [typeof(object[]), .. parameters];
        Method = new DynamicMethod(
            (hasFrame ? InternalPrefix : "") + code.Info.Name, returnType, _parameters, code.Context.Module.ManifestModule, skipVisibility: true);
        IL = Method.GetILGenerator(1024);
        _hasFrame = hasFrame;
        _isClosure = isClosure;
        _currentMethod = currentMethod;
        _entries = entries;
        _arguments = new int[code.SlotTypes.Length];
        Array.Fill(_arguments, -1);
        _locals = new LocalBuilder?[code.SlotTypes.Length];
        _isModified = new bool[code.SlotTypes.Length];
        if (entries.Length > 0 || !hasFrame)
        {
            _labels = Array.ConvertAll(code.Blocks, _ => IL.DefineLabel());
        }
    }

    public FunctionCode Code { get; }

    public ILGenerator IL { get; }

    public DynamicMethod Method { get; }

    /// <summary>メソッド全体をコンパイルする。</summary>
    /// <param name="type">先頭に this を加えた引数を持つデリゲートの型。</param>
    public static Delegate CompileMethod(FunctionCode code, InterpretedMethod method, Type type)
    {
        MethodInfo invoke = type.GetMethod("Invoke")!;
        Type[] parameters = Array.ConvertAll(invoke.GetParameters(), x => x.ParameterType);
        return new Emitter(code, invoke.ReturnType, parameters, hasFrame: false, isClosure: false, method, []).CompileFunction(type, firstArgument: 1);
    }

    /// <summary>ラムダやローカル関数全体をコンパイルする。捕捉したもの (<see cref="Closure.Environment"/>) が先頭の引数になる。</summary>
    public static Delegate CompileClosure(FunctionCode code, Type type)
        => new Emitter(code, code.ReturnType, [typeof(object), .. code.ParameterTypes], hasFrame: false, isClosure: true, null, [])
            .CompileFunction(type, firstArgument: 2);

    /// <summary>指定したブロックから始められるコードを生成する。</summary>
    public static FrameUnit CompileFrame(FunctionCode code, int[] entries)
        => new Emitter(code, typeof(int), [typeof(Frame), typeof(int)], hasFrame: true, isClosure: false, null, entries).CompileFrame();

    public static Func<Frame, object?> CompileExpression(FunctionCode code, Expr expression)
    {
        // ローカル変数を書き換えるなら、例外が起きた場合にもフレームに書き戻す必要がある。書き換えるかどうかは一度生成してみれば分かる
        var trial = new Emitter(code, typeof(object), [typeof(Frame)], hasFrame: true, isClosure: false, null, []);
        expression.Emit(trial);
        return new Emitter(code, typeof(object), [typeof(Frame)], hasFrame: true, isClosure: false, null, [])
            .CompileExpression(expression, writesBack: trial._isModified.Contains(true));
    }

    public bool IsCurrentMethod(MethodInfo method, int id) => _currentMethod is not null && InterpretedMethod.Find(method, id) == _currentMethod;

    public bool IsCurrentFunction(FunctionCode code) => _isClosure && code == Code;

    // ---- 定数 ----

    public void LoadConstants() => IL.Emit(OpCodes.Ldarg_0);

    public void LoadCapturedArgument() => IL.Emit(OpCodes.Ldarg_1);

    /// <summary>IL に直接書けない値を、コードに添付した配列から読み出す。</summary>
    public void LoadObject(object value, Type type)
    {
        // 1.0m と 1.00m のように、等しくても表示が違う値があるので、同じオブジェクトかどうかで比べる
        int index = _constants.FindIndex(x => ReferenceEquals(x, value));
        if (index < 0)
        {
            index = _constants.Count;
            _constants.Add(value);
        }

        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldc_I4, index);
        IL.Emit(OpCodes.Ldelem_Ref);
        if (type != typeof(object))
        {
            IL.Emit(type.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, type);
        }
    }

    public void LoadString(string? value)
    {
        if (value is null)
        {
            IL.Emit(OpCodes.Ldnull);
        }
        else
        {
            IL.Emit(OpCodes.Ldstr, value);
        }
    }

    public void LoadConstant(object value)
    {
        switch (value)
        {
            case string text:
                IL.Emit(OpCodes.Ldstr, text);
                break;
            case bool x:
                IL.Emit(x ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                break;
            case nint x:
                IL.Emit(OpCodes.Ldc_I8, (long)x);
                IL.Emit(OpCodes.Conv_I);
                break;
            case nuint x:
                IL.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)x));
                IL.Emit(OpCodes.Conv_U);
                break;
            case float x:
                IL.Emit(OpCodes.Ldc_R4, x);
                break;
            case double x:
                IL.Emit(OpCodes.Ldc_R8, x);
                break;
            case char x:
                IL.Emit(OpCodes.Ldc_I4, (int)x);
                break;
            default:
                switch (Type.GetTypeCode(value.GetType()))
                {
                    case TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32:
                        IL.Emit(OpCodes.Ldc_I4, (int)Numeric.Convert(value, typeof(int), isChecked: false));
                        break;
                    case TypeCode.Int64 or TypeCode.UInt64:
                        IL.Emit(OpCodes.Ldc_I8, (long)Numeric.Convert(value, typeof(long), isChecked: false));
                        break;
                    default:
                        LoadObject(value, value.GetType());
                        break;
                }

                break;
        }
    }

    public void LoadDefault(Type type)
    {
        if (type == typeof(void))
        {
            return;
        }

        if (!type.IsValueType)
        {
            IL.Emit(OpCodes.Ldnull);
            return;
        }

        if ((type.IsPrimitive || type.IsEnum) && Values.Default(type) is { } value)
        {
            LoadConstant(value);
            return;
        }

        LocalBuilder local = IL.DeclareLocal(type);
        IL.Emit(OpCodes.Ldloca, local);
        IL.Emit(OpCodes.Initobj, type);
        IL.Emit(OpCodes.Ldloc, local);
    }

    // ---- 一時的な値 ----

    public LocalBuilder EmitToTemporary(Expr value)
    {
        LocalBuilder local = IL.DeclareLocal(value.Type);
        value.Emit(this);
        IL.Emit(OpCodes.Stloc, local);
        return local;
    }

    public void EmitTemporaryAddress(Expr value) => IL.Emit(OpCodes.Ldloca, EmitToTemporary(value));

    public void EmitAddressOf(Expr value)
    {
        if (value is Location location)
        {
            location.EmitAddress(this);
        }
        else
        {
            EmitTemporaryAddress(value);
        }
    }

    public void LoadHasValue(LocalBuilder nullable)
    {
        IL.Emit(OpCodes.Ldloca, nullable);
        IL.Emit(OpCodes.Call, nullable.LocalType.GetProperty("HasValue")!.GetMethod!);
    }

    public void LoadValueOrDefault(LocalBuilder nullable)
    {
        IL.Emit(OpCodes.Ldloca, nullable);
        IL.Emit(OpCodes.Call, nullable.LocalType.GetMethod("GetValueOrDefault", [])!);
    }

    public void EmitAs(Expr value, Type type)
    {
        value.Emit(this);
        Convert(value.Type, type, isChecked: false);
    }

    // ---- 変数 ----

    public void LoadSlot(int slot)
    {
        if (Code.Boxed[slot])
        {
            LocalBuilder box = GetLocal(slot);
            IL.Emit(OpCodes.Ldloc, box);
            IL.Emit(OpCodes.Ldfld, GetBoxField(box));
        }
        else if (_arguments[slot] >= 0)
        {
            LoadArgument(_arguments[slot]);
            if (IsReferenceArgument(slot))
            {
                IL.Emit(OpCodes.Ldobj, Code.SlotTypes[slot]);
            }
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, GetLocal(slot));
        }
    }

    public void LoadSlotAddress(int slot)
    {
        if (Code.Boxed[slot])
        {
            LocalBuilder box = GetLocal(slot);
            IL.Emit(OpCodes.Ldloc, box);
            IL.Emit(OpCodes.Ldflda, GetBoxField(box));
            return;
        }

        _isModified[slot] = true;
        if (_arguments[slot] < 0)
        {
            IL.Emit(OpCodes.Ldloca, GetLocal(slot));
        }
        else if (IsReferenceArgument(slot))
        {
            LoadArgument(_arguments[slot]);
        }
        else
        {
            IL.Emit(OpCodes.Ldarga, (short)_arguments[slot]);
        }
    }

    public void PrepareStoreSlot(int slot)
    {
        if (Code.Boxed[slot])
        {
            IL.Emit(OpCodes.Ldloc, GetLocal(slot));
        }
        else if (IsReferenceArgument(slot))
        {
            LoadArgument(_arguments[slot]);
        }
    }

    public void StoreSlot(int slot)
    {
        if (Code.Boxed[slot])
        {
            IL.Emit(OpCodes.Stfld, GetBoxField(GetLocal(slot)));
            return;
        }

        _isModified[slot] = true;
        if (_arguments[slot] < 0)
        {
            IL.Emit(OpCodes.Stloc, GetLocal(slot));
        }
        else if (IsReferenceArgument(slot))
        {
            IL.Emit(OpCodes.Stobj, Code.SlotTypes[slot]);
        }
        else
        {
            IL.Emit(OpCodes.Starg, (short)_arguments[slot]);
        }
    }

    /// <summary>ラムダなどに捕捉される変数の、新しい箱を作る。</summary>
    public void CreateSlotBox(int slot)
    {
        LocalBuilder box = GetLocal(slot);
        IL.Emit(OpCodes.Newobj, box.LocalType.GetConstructor([])!);
        IL.Emit(OpCodes.Stloc, box);
        _isModified[slot] = true;
    }

    /// <summary>内側の関数が捕捉する変数を配列に詰める。</summary>
    public void LoadCaptures(FunctionCode inner)
    {
        int[] sources = inner.Info.CapturedFrom;
        IL.Emit(OpCodes.Ldc_I4, sources.Length);
        IL.Emit(OpCodes.Newarr, typeof(object));
        for (int i = 0; i < sources.Length; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            if (Code.Boxed[sources[i]])
            {
                IL.Emit(OpCodes.Ldloc, GetLocal(sources[i]));
            }
            else
            {
                LoadSlot(sources[i]);
                Convert(Code.SlotTypes[sources[i]], typeof(object), isChecked: false);
            }

            IL.Emit(OpCodes.Stelem_Ref);
        }
    }

    public void LoadFrame()
    {
        if (!_hasFrame)
        {
            throw new InvalidOperationException();
        }

        IL.Emit(OpCodes.Ldarg_1);
    }

    private void LoadArgument(int index) => IL.Emit(OpCodes.Ldarg, (short)index);

    private bool IsReferenceArgument(int slot)
        => _arguments[slot] >= 0 && _parameters[_arguments[slot]].IsByRef;

    private LocalBuilder GetLocal(int slot)
        => _locals[slot] ??= IL.DeclareLocal(Code.Boxed[slot] ? typeof(StrongBox<>).MakeGenericType(Code.SlotTypes[slot]) : Code.SlotTypes[slot]);

    private static FieldInfo GetBoxField(LocalBuilder box) => box.LocalType.GetField(nameof(StrongBox<>.Value))!;

    // ---- 変換 ----

    public void Convert(Type from, Type to, bool isChecked)
    {
        if (from == to)
        {
            return;
        }

        if (to == typeof(void))
        {
            IL.Emit(OpCodes.Pop);
            return;
        }

        if (from == typeof(void) || from.IsByRefLike || to.IsByRefLike)
        {
            throw new JitUnsupportedException($"conversion from {from} to {to}");
        }

        if (!from.IsValueType)
        {
            if (to.IsValueType)
            {
                IL.Emit(OpCodes.Unbox_Any, to);
            }
            else if (!to.IsAssignableFrom(from))
            {
                IL.Emit(OpCodes.Castclass, to);
            }

            return;
        }

        if (!to.IsValueType)
        {
            IL.Emit(OpCodes.Box, from);
            return;
        }

        Type? fromUnderlying = Nullable.GetUnderlyingType(from);
        Type? toUnderlying = Nullable.GetUnderlyingType(to);
        if (toUnderlying is not null)
        {
            ConstructorInfo constructor = to.GetConstructor([toUnderlying])!;
            if (fromUnderlying is null)
            {
                Convert(from, toUnderlying, isChecked);
                IL.Emit(OpCodes.Newobj, constructor);
                return;
            }

            LocalBuilder value = IL.DeclareLocal(from);
            Label whenNull = IL.DefineLabel();
            Label end = IL.DefineLabel();
            IL.Emit(OpCodes.Stloc, value);
            LoadHasValue(value);
            IL.Emit(OpCodes.Brfalse, whenNull);
            LoadValueOrDefault(value);
            Convert(fromUnderlying, toUnderlying, isChecked);
            IL.Emit(OpCodes.Newobj, constructor);
            IL.Emit(OpCodes.Br, end);
            IL.MarkLabel(whenNull);
            LoadDefault(to);
            IL.MarkLabel(end);
        }
        else if (fromUnderlying is not null)
        {
            LocalBuilder value = IL.DeclareLocal(from);
            IL.Emit(OpCodes.Stloc, value);
            IL.Emit(OpCodes.Ldloca, value);
            IL.Emit(OpCodes.Call, from.GetProperty("Value")!.GetMethod!);
            Convert(fromUnderlying, to, isChecked);
        }
        else
        {
            ConvertNumeric(Conversions.Underlying(from), Conversions.Underlying(to), isChecked);
        }
    }

    private void ConvertNumeric(Type from, Type to, bool isChecked)
    {
        if (from == to)
        {
            return;
        }

        if (from == typeof(decimal) || to == typeof(decimal))
        {
            MethodInfo conversion = typeof(decimal).GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(
                    x => x.Name is "op_Implicit" or "op_Explicit" && x.ReturnType == to && x.GetParameters()[0].ParameterType == from)
                ?? throw new JitUnsupportedException($"conversion from {from} to {to}");
            IL.Emit(OpCodes.Call, conversion);
            return;
        }

        if (!IsNumeric(from) || !IsNumeric(to))
        {
            throw new JitUnsupportedException($"conversion from {from} to {to}");
        }

        bool isFloat = from == typeof(double) || from == typeof(float);
        bool isUnsigned = from == typeof(byte) || from == typeof(ushort) || from == typeof(char)
            || from == typeof(uint) || from == typeof(ulong) || from == typeof(nuint);
        if (to == typeof(double) || to == typeof(float))
        {
            if (from == typeof(uint) || from == typeof(ulong) || from == typeof(nuint))
            {
                IL.Emit(OpCodes.Conv_R_Un);
            }

            IL.Emit(to == typeof(double) ? OpCodes.Conv_R8 : OpCodes.Conv_R4);
            return;
        }

        if (isChecked)
        {
            IL.Emit(Type.GetTypeCode(to) switch
            {
                TypeCode.SByte => isUnsigned ? OpCodes.Conv_Ovf_I1_Un : OpCodes.Conv_Ovf_I1,
                TypeCode.Byte => isUnsigned ? OpCodes.Conv_Ovf_U1_Un : OpCodes.Conv_Ovf_U1,
                TypeCode.Int16 => isUnsigned ? OpCodes.Conv_Ovf_I2_Un : OpCodes.Conv_Ovf_I2,
                TypeCode.UInt16 or TypeCode.Char => isUnsigned ? OpCodes.Conv_Ovf_U2_Un : OpCodes.Conv_Ovf_U2,
                TypeCode.Int32 => isUnsigned ? OpCodes.Conv_Ovf_I4_Un : OpCodes.Conv_Ovf_I4,
                TypeCode.UInt32 => isUnsigned ? OpCodes.Conv_Ovf_U4_Un : OpCodes.Conv_Ovf_U4,
                TypeCode.Int64 => isUnsigned ? OpCodes.Conv_Ovf_I8_Un : OpCodes.Conv_Ovf_I8,
                TypeCode.UInt64 => isUnsigned ? OpCodes.Conv_Ovf_U8_Un : OpCodes.Conv_Ovf_U8,
                _ when to == typeof(nint) => isUnsigned ? OpCodes.Conv_Ovf_I_Un : OpCodes.Conv_Ovf_I,
                _ => isUnsigned ? OpCodes.Conv_Ovf_U_Un : OpCodes.Conv_Ovf_U,
            });
            return;
        }

        IL.Emit(Type.GetTypeCode(to) switch
        {
            TypeCode.SByte => OpCodes.Conv_I1,
            TypeCode.Byte => OpCodes.Conv_U1,
            TypeCode.Int16 => OpCodes.Conv_I2,
            TypeCode.UInt16 or TypeCode.Char => OpCodes.Conv_U2,
            TypeCode.Int32 => OpCodes.Conv_I4,
            TypeCode.UInt32 => OpCodes.Conv_U4,

            // 幅を広げるときは、変換先ではなく変換元の符号に従って上位ビットを埋める
            TypeCode.Int64 => isUnsigned ? OpCodes.Conv_U8 : OpCodes.Conv_I8,
            TypeCode.UInt64 => isUnsigned || isFloat ? OpCodes.Conv_U8 : OpCodes.Conv_I8,
            _ when to == typeof(nint) => isUnsigned ? OpCodes.Conv_U : OpCodes.Conv_I,
            _ => isUnsigned || isFloat ? OpCodes.Conv_U : OpCodes.Conv_I,
        });
    }

    private static bool IsNumeric(Type type) => type.IsPrimitive && type != typeof(bool);

    // ---- ブロックの終わり ----

    /// <summary>関数の結果を設定する。続けて Jump(Exit) で抜ける。</summary>
    public void EmitResult(Expr value)
    {
        if (_hasFrame)
        {
            LocalBuilder result = EmitToTemporary(value);
            LoadFrame();
            IL.Emit(OpCodes.Ldloc, result);
            Convert(value.Type, typeof(object), isChecked: false);
            IL.Emit(OpCodes.Stfld, s_result);
        }
        else if (_result is null)
        {
            value.EmitEffect(this);
        }
        else
        {
            EmitAs(value, _result.LocalType);
            IL.Emit(OpCodes.Stloc, _result);
        }
    }

    public void EmitEndFilter()
    {
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Br, _handlerEnd);
    }

    public void EmitEndFinally(Region from)
    {
        while (from.Kind is not (RegionKind.Finally or RegionKind.AsyncFinally))
        {
            from = from.Parent!;
        }

        if (from.Kind == RegionKind.Finally)
        {
            IL.Emit(OpCodes.Br, _handlerEnd);
            return;
        }

        Label completed = IL.DefineLabel();
        LoadSlot(from.Slots[0]);
        IL.Emit(OpCodes.Brfalse, completed);
        LoadSlot(from.Slots[0]);
        LoadFrame();
        IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.Release))!);
        IL.MarkLabel(completed);
        foreach (int target in _finallyTargets.First(x => x.Key.Finally == from).Value)
        {
            Label next = IL.DefineLabel();
            LoadSlot(from.Slots[1]);
            IL.Emit(OpCodes.Ldc_I4, target);
            IL.Emit(OpCodes.Bne_Un, next);
            Jump(from.Parent!, target);
            IL.MarkLabel(next);
        }

        IL.Emit(OpCodes.Ldnull);
        IL.Emit(OpCodes.Throw);
    }

    /// <summary>中断する。次は resume のブロックから始まる。</summary>
    public void EmitSuspend(Region from, int resume)
    {
        LoadFrame();
        IL.Emit(OpCodes.Ldc_I4, resume);
        IL.Emit(OpCodes.Stfld, s_block);
        LoadFrame();
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stfld, s_isSuspending);
        IL.Emit(GetProtected(from).Kind == RegionKind.Root ? OpCodes.Br : OpCodes.Leave, _suspend);
    }

    /// <summary>ブロックへ進む。例外処理の領域をまたぐ場合の手順も含めて生成する。</summary>
    public void Jump(Region from, int target)
    {
        for (Region region = from; region.Parent is not null; region = region.Parent)
        {
            if (target >= 0 && region.Contains(Code.Blocks[target].Region))
            {
                break;
            }

            if (region.Kind == RegionKind.Try && region.Finally is { Kind: RegionKind.AsyncFinally } final)
            {
                // finally の中で中断できるように、行き先を覚えてから finally へ進む
                _finallyTargets[region].Add(target);
                IL.Emit(OpCodes.Ldc_I4, target);
                StoreSlot(final.Slots[1]);
                IL.Emit(OpCodes.Ldnull);
                StoreSlot(final.Slots[0]);
                Branch(from, final.First);
                return;
            }
        }

        Branch(from, target);
    }

    private void Branch(Region from, int target)
    {
        Region source = GetProtected(from);
        if (target == Interpreter.Exit)
        {
            IL.Emit(source.Kind == RegionKind.Root && !_isProtected ? OpCodes.Br : OpCodes.Leave, _exit);
            return;
        }

        Region container = GetProtected(Code.Blocks[target].Region);
        if (source.Kind == RegionKind.Filter && !source.Contains(container))
        {
            // フィルターから catch への移動は「条件を満たした」という意味になる
            _filterTarget = target;
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Br, _handlerEnd);
            return;
        }

        while (!container.Contains(source))
        {
            container = GetProtected(container.Parent!);
        }

        IL.Emit(container == source ? OpCodes.Br : OpCodes.Leave, GetLabel(source, target));
    }

    /// <summary>領域の中から、指定したブロックへ進むときの行き先。</summary>
    private Label GetLabel(Region source, int target)
    {
        Label label = _labels[target];
        for (Region container = GetProtected(Code.Blocks[target].Region); !container.Contains(source); container = GetProtected(container.Parent!))
        {
            // try の途中には飛び込めない。先頭のブロックへの移動は、try 自体の先頭への移動にする
            label = _tryLabels[container];
        }

        return label;
    }

    /// <summary>IL の上での例外処理の領域。catch の本体は、中で中断できるように通常のコードとして生成する。</summary>
    private static Region GetProtected(Region region)
    {
        while (region.Kind is RegionKind.Catch or RegionKind.AsyncFinally)
        {
            region = region.Parent!;
        }

        return region;
    }

    // ---- 全体 ----

    private Delegate CompileFunction(Type type, int firstArgument)
    {
        int parameters = Code.FirstParameter + Code.Info.ParameterCount;
        for (int slot = 0; slot < parameters; slot++)
        {
            int argument = firstArgument + slot;
            if (!Code.Boxed[slot])
            {
                _arguments[slot] = argument;
                continue;
            }

            LocalBuilder box = GetLocal(slot);
            LoadArgument(argument);
            if (_parameters[argument].IsByRef)
            {
                throw new JitUnsupportedException("captured ref parameter");
            }

            IL.Emit(OpCodes.Newobj, box.LocalType.GetConstructor([Code.SlotTypes[slot]])!);
            IL.Emit(OpCodes.Stloc, box);
        }

        if (_isClosure && Code.CapturesOnlyThis)
        {
            LocalBuilder local = GetLocal(Code.Info.CapturedTo[0]);
            IL.Emit(OpCodes.Ldarg_1);
            IL.Emit(OpCodes.Castclass, local.LocalType);
            IL.Emit(OpCodes.Stloc, local);
        }
        else if (_isClosure && Code.Info.CapturedTo.Length > 0)
        {
            LocalBuilder captured = IL.DeclareLocal(typeof(object[]));
            IL.Emit(OpCodes.Ldarg_1);
            IL.Emit(OpCodes.Castclass, typeof(object[]));
            IL.Emit(OpCodes.Stloc, captured);
            for (int i = 0; i < Code.Info.CapturedTo.Length; i++)
            {
                LocalBuilder local = GetLocal(Code.Info.CapturedTo[i]);
                IL.Emit(OpCodes.Ldloc, captured);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ldelem_Ref);
                IL.Emit(local.LocalType.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, local.LocalType);
                IL.Emit(OpCodes.Stloc, local);
            }
        }

        _exit = IL.DefineLabel();
        _result = Method.ReturnType == typeof(void) ? null : IL.DeclareLocal(Method.ReturnType);

        // 例外が起きた行を報告できるように、実行中の行番号を変数に持っておく
        _isProtected = true;
        _currentLine = IL.DeclareLocal(typeof(int));
        IL.BeginExceptionBlock();
        EmitBody();
        IL.BeginExceptFilterBlock();
        IL.Emit(OpCodes.Castclass, typeof(Exception));
        LoadObject(Code, typeof(FunctionCode));
        IL.Emit(OpCodes.Ldloc, _currentLine);
        IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.RecordAndPublish), [typeof(Exception), typeof(FunctionCode), typeof(int)])!);
        IL.BeginCatchBlock(null!);
        IL.Emit(OpCodes.Pop);
        IL.EndExceptionBlock();

        IL.MarkLabel(_exit);
        if (_result is not null)
        {
            IL.Emit(OpCodes.Ldloc, _result);
        }

        IL.Emit(OpCodes.Ret);
        return Prepare(Method.CreateDelegate(type, _constants.ToArray()));
    }

    private FrameUnit CompileFrame()
    {
        Label prologue = IL.DefineLabel();
        Label start = IL.DefineLabel();
        _exit = IL.DefineLabel();
        _suspend = IL.DefineLabel();
        _state = IL.DeclareLocal(typeof(int));

        // どの変数を使うかは本体を生成し終えるまで分からないので、読み込みは最後に置いて飛んで戻る
        IL.Emit(OpCodes.Br, prologue);
        IL.MarkLabel(start);
        _isProtected = Code.WritesArguments;
        if (_isProtected)
        {
            // 例外で抜けるときも、out 引数や構造体の this に書き込んだ値を呼び出し元に返す
            IL.BeginExceptionBlock();
            EmitBody();
            IL.BeginFinallyBlock();
            StoreFrame();
            IL.EndExceptionBlock();
        }
        else
        {
            EmitBody();
        }

        IL.MarkLabel(_exit);
        StoreFrame();
        IL.Emit(OpCodes.Ldc_I4, Interpreter.Exit);
        IL.Emit(OpCodes.Ret);

        IL.MarkLabel(_suspend);
        StoreFrame();
        IL.Emit(OpCodes.Ldc_I4, Interpreter.Suspended);
        IL.Emit(OpCodes.Ret);

        IL.MarkLabel(prologue);
        IL.Emit(OpCodes.Ldarg_2);
        IL.Emit(OpCodes.Stloc, _state);
        LoadFrameSlots();
        IL.Emit(OpCodes.Br, start);
        return Prepare(Method.CreateDelegate<FrameUnit>(_constants.ToArray()));
    }

    /// <summary>
    /// 今のうちに CLR に機械語まで変換させる。IL に誤りがあればここで例外になるので、アプリの処理を失敗させずに、解釈実行のまま続けられる。
    /// </summary>
    private static T Prepare<T>(T compiled)
        where T : Delegate
    {
        RuntimeHelpers.PrepareDelegate(compiled);
        return compiled;
    }

    private Func<Frame, object?> CompileExpression(Expr expression, bool writesBack)
    {
        Label prologue = IL.DefineLabel();
        Label start = IL.DefineLabel();
        LocalBuilder result = IL.DeclareLocal(typeof(object));
        IL.Emit(OpCodes.Br, prologue);
        IL.MarkLabel(start);
        if (writesBack)
        {
            IL.BeginExceptionBlock();
        }

        expression.Emit(this);
        if (expression.Type != typeof(void))
        {
            Convert(expression.Type, typeof(object), isChecked: false);
            IL.Emit(OpCodes.Stloc, result);
        }

        if (writesBack)
        {
            IL.BeginFinallyBlock();
            StoreFrame();
            IL.EndExceptionBlock();
        }

        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Ret);
        IL.MarkLabel(prologue);
        LoadFrameSlots();
        IL.Emit(OpCodes.Br, start);
        return Method.CreateDelegate<Func<Frame, object?>>(_constants.ToArray());
    }

    private void LoadFrameSlots()
    {
        for (int slot = 0; slot < _locals.Length; slot++)
        {
            if (_locals[slot] is { } local)
            {
                IL.Emit(OpCodes.Ldarg_1);
                IL.Emit(OpCodes.Ldc_I4, slot);
                IL.Emit(OpCodes.Call, typeof(Frame).GetMethod(nameof(Frame.Get))!.MakeGenericMethod(local.LocalType));
                IL.Emit(OpCodes.Stloc, local);
            }
        }
    }

    private void StoreFrame()
    {
        for (int slot = 0; slot < _locals.Length; slot++)
        {
            if (_isModified[slot] && _locals[slot] is { } local)
            {
                IL.Emit(OpCodes.Ldarg_1);
                IL.Emit(OpCodes.Ldc_I4, slot);
                IL.Emit(OpCodes.Ldloc, local);
                IL.Emit(OpCodes.Call, typeof(Frame).GetMethod(nameof(Frame.Set))!.MakeGenericMethod(local.LocalType));
            }
        }
    }

    private void EmitBody()
    {
        foreach (Region region in Code.Regions)
        {
            _items.Add(region, []);
            if (region.Kind == RegionKind.Try)
            {
                _tryLabels.Add(region, IL.DefineLabel());
                if (region.Finally is { Kind: RegionKind.AsyncFinally })
                {
                    // 破棄されたイテレーターは、どこからでも関数の終わりに向かう
                    _finallyTargets.Add(region, Code.IsIterator ? [Interpreter.Exit] : []);
                }
            }
        }

        // 領域ごとに、直下のブロックと内側の領域を現れる順に並べる
        HashSet<Region> placed = [Code.Regions[0]];
        foreach (Block block in Code.Blocks)
        {
            _items[block.Region].Add(block);
            for (Region region = block.Region; placed.Add(region); region = region.Parent!)
            {
                _items[region.Parent!].Add(region);
            }
        }

        foreach (int entry in _entries)
        {
            _resumeLabels.Add(entry, IL.DefineLabel());
        }

        EmitRegion(Code.Regions[0]);
    }

    private void EmitRegion(Region region)
    {
        EmitDispatch(region);
        EmitItems(region);
    }

    /// <summary>途中のブロックから始める場合に、目的の位置まで飛ぶ。try の中へは、1 段ずつ入っていく。</summary>
    private void EmitDispatch(Region region)
    {
        int[] entries = Array.FindAll(_entries, x => region.Contains(Code.Blocks[x].Region) && GetProtected(Code.Blocks[x].Region) is var target
            && (target == region || region.Contains(target)));
        if (entries.Length == 0)
        {
            return;
        }

        Label start = IL.DefineLabel();
        if (region.Kind != RegionKind.Root)
        {
            IL.Emit(OpCodes.Ldloc, _state!);
            IL.Emit(OpCodes.Ldc_I4_M1);
            IL.Emit(OpCodes.Beq, start);
        }

        foreach (int entry in entries)
        {
            Region target = GetProtected(Code.Blocks[entry].Region);
            Label label = _resumeLabels[entry];
            while (target != region)
            {
                label = _tryLabels[target];
                target = GetProtected(target.Parent!);
            }

            IL.Emit(OpCodes.Ldloc, _state!);
            IL.Emit(OpCodes.Ldc_I4, entry);
            IL.Emit(OpCodes.Beq, label);
        }

        foreach (int entry in entries)
        {
            Region target = Code.Blocks[entry].Region;
            if (GetProtected(target) != region)
            {
                continue;
            }

            IL.MarkLabel(_resumeLabels[entry]);
            IL.Emit(OpCodes.Ldc_I4_M1);
            IL.Emit(OpCodes.Stloc, _state!);
            if (Code.IsIterator)
            {
                Label proceed = IL.DefineLabel();
                LoadFrame();
                IL.Emit(OpCodes.Ldfld, s_isDisposing);
                IL.Emit(OpCodes.Brfalse, proceed);
                LoadFrame();
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Stfld, s_isDisposing);
                Jump(target, Interpreter.Exit);
                IL.MarkLabel(proceed);
            }

            IL.Emit(OpCodes.Br, _labels[entry]);
        }

        IL.MarkLabel(start);
    }

    private void EmitItems(Region region)
    {
        foreach (object item in _items[region])
        {
            if (item is Block block)
            {
                EmitBlock(block);
            }
            else if (item is Region { Kind: RegionKind.Try } body)
            {
                EmitTry(body);
            }
        }
    }

    private void EmitBlock(Block block)
    {
        IL.MarkLabel(_labels[block.Index]);
        _lastLine = -1;
        for (int i = 0; i < block.Statements.Length; i++)
        {
            EmitLine(block.Lines[i]);
            block.Statements[i].EmitEffect(this);
        }

        EmitLine(block.End.Line);
        block.End.Emit(this, block.Region);
    }

    private void EmitLine(int line)
    {
        if (line == 0 || line == _lastLine)
        {
            return;
        }

        _lastLine = line;
        if (_hasFrame)
        {
            LoadFrame();
            IL.Emit(OpCodes.Ldc_I4, line);
            IL.Emit(OpCodes.Stfld, s_line);
        }
        else
        {
            IL.Emit(OpCodes.Ldc_I4, line);
            IL.Emit(OpCodes.Stloc, _currentLine!);
        }
    }

    private void EmitTry(Region body)
    {
        IL.MarkLabel(_tryLabels[body]);
        IL.BeginExceptionBlock();
        EmitRegion(body);
        Label outerEnd = _handlerEnd;

        if (body.Catches.Count > 0)
        {
            foreach (Region handler in body.Catches)
            {
                EmitCatch(handler);
            }

            _handlerEnd = outerEnd;
            IL.EndExceptionBlock();
            foreach (Region handler in body.Catches)
            {
                EmitItems(handler);
            }

            return;
        }

        Region final = body.Finally!;
        if (final.Kind == RegionKind.AsyncFinally)
        {
            IL.BeginCatchBlock(typeof(Exception));
            StoreSlot(final.Slots[0]);
            LoadSlot(final.Slots[0]);
            LoadFrame();
            IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.Hold))!);
            IL.Emit(OpCodes.Leave, GetLabel(GetProtected(final), final.First));
            IL.EndExceptionBlock();
            EmitItems(final);
            return;
        }

        IL.BeginFinallyBlock();
        _handlerEnd = IL.DefineLabel();
        if (_hasFrame)
        {
            LoadFrame();
            IL.Emit(OpCodes.Ldfld, s_isSuspending);
            IL.Emit(OpCodes.Brtrue, _handlerEnd);
        }

        EmitItems(final);
        IL.MarkLabel(_handlerEnd);
        _handlerEnd = outerEnd;
        IL.EndExceptionBlock();
    }

    private void EmitCatch(Region handler)
    {
        if (handler.Filter is not { } filter)
        {
            IL.BeginCatchBlock(handler.ExceptionType!);
            StoreSlot(handler.Slots[0]);
            ApplyTrace(handler);
            IL.Emit(OpCodes.Leave, GetLabel(GetProtected(handler), handler.First));
            return;
        }

        Label matched = IL.DefineLabel();
        _handlerEnd = IL.DefineLabel();
        IL.BeginExceptFilterBlock();
        IL.Emit(OpCodes.Isinst, handler.ExceptionType!);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brtrue, matched);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Br, _handlerEnd);
        IL.MarkLabel(matched);
        IL.Emit(OpCodes.Dup);
        StoreSlot(filter.Slots[0]);
        StoreSlot(handler.Slots[0]);
        EmitItems(filter);
        IL.MarkLabel(_handlerEnd);
        IL.BeginCatchBlock(null!);
        IL.Emit(OpCodes.Pop);
        ApplyTrace(handler);
        IL.Emit(OpCodes.Leave, GetLabel(GetProtected(handler), _filterTarget));
    }

    private void ApplyTrace(Region handler)
    {
        LoadSlot(handler.Slots[0]);
        if (_hasFrame)
        {
            LoadFrame();
            IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.Apply), [typeof(Exception), typeof(Frame)])!);
            return;
        }

        LoadObject(Code, typeof(FunctionCode));
        IL.Emit(OpCodes.Ldloc, _currentLine!);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Call, typeof(SourceTrace).GetMethod(nameof(SourceTrace.Apply), [typeof(Exception), typeof(FunctionCode), typeof(int), typeof(bool)])!);
    }
}
