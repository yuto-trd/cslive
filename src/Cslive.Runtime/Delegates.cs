using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>解釈実行する関数を、任意の型のデリゲートに見せる。</summary>
[StackTraceHidden]
internal static class Delegates
{
    /// <summary>JIT した関数を型付きのまま直接呼び出せる、引数の数の上限。</summary>
    public const int MaxTypedParameters = 4;

    private static readonly Type[] s_functions = [typeof(FuncThunk<>), typeof(FuncThunk<,>), typeof(FuncThunk<,,>), typeof(FuncThunk<,,,>), typeof(FuncThunk<,,,,>)];
    private static readonly Type[] s_actions = [typeof(ActionThunk), typeof(ActionThunk<>), typeof(ActionThunk<,>), typeof(ActionThunk<,,>), typeof(ActionThunk<,,,>)];
    private static readonly Type[] s_funcTypes =
    [
        typeof(Func<>), typeof(Func<,>), typeof(Func<,,>), typeof(Func<,,,>), typeof(Func<,,,,>), typeof(Func<,,,,,>), typeof(Func<,,,,,,>),
        typeof(Func<,,,,,,,>), typeof(Func<,,,,,,,,>), typeof(Func<,,,,,,,,,>), typeof(Func<,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,>),
        typeof(Func<,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,,,>),
    ];
    private static readonly Type[] s_actionTypes =
    [
        typeof(Action), typeof(Action<>), typeof(Action<,>), typeof(Action<,,>), typeof(Action<,,,>), typeof(Action<,,,,>), typeof(Action<,,,,,>),
        typeof(Action<,,,,,,>), typeof(Action<,,,,,,,>), typeof(Action<,,,,,,,,>), typeof(Action<,,,,,,,,,>), typeof(Action<,,,,,,,,,,>),
        typeof(Action<,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,,,>), typeof(Action<,,,,,,,,,,,,,,,>),
    ];

    private static readonly Type[] s_structActions =
    [
        typeof(StructAction<>), typeof(StructAction<,>), typeof(StructAction<,,>), typeof(StructAction<,,,>),
        typeof(StructAction<,,,,>), typeof(StructAction<,,,,,>), typeof(StructAction<,,,,,,>), typeof(StructAction<,,,,,,,>),
    ];
    private static readonly Type[] s_structFunctions =
    [
        typeof(StructFunc<,>), typeof(StructFunc<,,>), typeof(StructFunc<,,,>), typeof(StructFunc<,,,,>),
        typeof(StructFunc<,,,,,>), typeof(StructFunc<,,,,,,>), typeof(StructFunc<,,,,,,,>), typeof(StructFunc<,,,,,,,,>),
    ];

    // デリゲートの型ごとに、どの橋渡しを使うか。型の情報を調べるのは最初の 1 回だけにする
    private static readonly TypeCache<Func<Closure, Delegate>> s_factories = new(CreateFactory);

    // 実行中の編集のために、デリゲートが使われている間だけ残しておく目印
    private static readonly ConditionalWeakTable<Delegate, object> s_uses = [];

    /// <summary>ローカル関数を呼び出すためのデリゲートの型。</summary>
    public static Type GetDefaultType(FunctionCode code) => GetType(code.ParameterTypes, code.ReturnType);

    /// <summary>JIT した関数の型。捕捉したもの (<see cref="Closure.Environment"/>) を先頭の引数として受け取る。表せない場合は null。</summary>
    public static Type? GetNativeType(FunctionCode code)
        => code.ParameterTypes.Length > MaxTypedParameters || code.HasReferenceParameters
            ? null
            : GetType([typeof(object), .. code.ParameterTypes], code.ReturnType);

    /// <summary>
    /// メソッドを JIT した結果の型。殻のメソッドから呼ばれるときの型と、同じ規則で決める必要がある (ShellBuilder を参照)。
    /// 参照型はすべて object として渡し、値型と型引数はそのままの型で渡す。
    /// </summary>
    /// <returns>表せない場合は null。</returns>
    public static Type? GetEntryType(FunctionCode code)
    {
        Type[] parameters = new Type[code.FirstParameter + code.Info.ParameterCount];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = GetPassedType(code.Info.SlotTypes[i], code.SlotTypes[i]);
        }

        Type result = GetPassedType(code.Info.ReturnType, code.ReturnType);
        if (!code.IsMutatingStruct)
        {
            return parameters.Length < s_actionTypes.Length ? GetType(parameters, result) : null;
        }

        int count = parameters.Length - 1;
        return count >= s_structActions.Length ? null
            : result == typeof(void) ? s_structActions[count].MakeGenericType(parameters)
            : s_structFunctions[count].MakeGenericType([.. parameters, result]);
    }

    private static Type GetPassedType(string name, Type type)
        => type.IsValueType || (name[0] == '!' && char.IsAsciiDigit(name[^1])) ? type : typeof(object);

    public static Delegate Create(Type type, Closure closure) => GetFactory(type)(closure);

    /// <summary>指定した型のデリゲートを作る処理。何度も作るなら、覚えておくと速い。</summary>
    public static Func<Closure, Delegate> GetFactory(Type type) => s_factories.Get(type);

    /// <summary>
    /// アプリに渡すデリゲートを作る処理。Method はラムダごとに違うものになり、this だけを捕捉するラムダの Target は this になる。
    /// C# のコンパイラが作るものと同じなので、これらを使って登録済みかどうかを調べたり、Target を弱参照で持ったりするライブラリでも正しく動く。
    /// Method の引数も元のラムダと同じに見えるので、引数の名前や型で値を割り当てるライブラリでも使える。
    /// </summary>
    public static Func<Closure, Delegate> CreateExposedFactory(Type type, FunctionCode code)
    {
        string[] names = code.Info.ParameterNames;
        if (GetThunk(type) is not { } thunk)
        {
            DynamicMethod adapter = CreateAdapter(type.GetMethod("Invoke")!, names);
            LambdaParameters.Apply(adapter, names);
            return x => adapter.CreateDelegate(type, x);
        }

        if (!code.IsInstanceMethod)
        {
            ConstructorInvoker constructor = ConstructorInvoker.Create(thunk.GetConstructors()[0]);
            MethodInfo method = GetLambda(thunk, "InvokeAs").MakeGenericMethod(code.Marker);
            LambdaParameters.Apply(method, names);
            return x => method.CreateDelegate(type, constructor.Invoke(x));
        }

        typeof(LambdaCode<>).MakeGenericType(code.Marker).GetField(nameof(LambdaCode<>.Value))!.SetValue(null, code);
        MethodInfo closed = GetLambda(thunk, "InvokeOn").MakeGenericMethod(code.Marker);
        LambdaParameters.Apply(closed, names);
        return x =>
        {
            object self = x.FindInstance([])!;
            if (!code.CapturesOnlyThis)
            {
                code.InstanceClosures.GetValue(self, _ => x);
            }

            Delegate created = closed.CreateDelegate(type, self);
            if (LiveUpdate.IsEnabled)
            {
                s_uses.Add(created, code.Uses.Add());
            }

            return created;
        };
    }

    /// <summary>関数を呼び出し、out 引数などの最後の値を配列に書き戻す。例外で終わった場合も同じ。</summary>
    public static object? InvokeWithReferences(Closure closure, object?[] arguments)
    {
        Frame? frame = null;
        try
        {
            return closure.Run(arguments, out frame);
        }
        finally
        {
            for (int i = 0; i < arguments.Length && frame is not null; i++)
            {
                int slot = frame.Function.FirstParameter + i;
                arguments[i] = frame.Function.Boxed[slot] ? ((IStrongBox)frame.Slots[slot]!).Value : frame.Slots[slot];
            }
        }
    }

    /// <summary>out 引数を持つローカル関数を、本来の引数の型のまま呼び出すためのメソッド。</summary>
    /// <param name="kinds">引数ごとの、参照の渡し方。値で渡すものは null。</param>
    public static DynamicMethod GetCaller(FunctionCode code, RefKind?[] kinds)
        => CreateAdapter(
            code.ReturnType,
            [.. code.ParameterTypes.Select((x, i) => kinds[i] is null ? x : x.MakeByRefType())],
            Array.ConvertAll(kinds, x => x is RefKind.Ref or RefKind.Out));

    private static Type GetType(Type[] parameters, Type returnType)
    {
        if (parameters.Length >= s_actionTypes.Length)
        {
            throw new JitUnsupportedException("function with too many parameters");
        }

        return returnType == typeof(void)
            ? parameters.Length == 0 ? s_actionTypes[0] : s_actionTypes[parameters.Length].MakeGenericType(parameters)
            : s_funcTypes[parameters.Length].MakeGenericType([.. parameters, returnType]);
    }

    /// <summary>デリゲートの型に対応する橋渡しのクラス。ない場合は null。</summary>
    private static Type? GetThunk(Type type)
    {
        MethodInfo invoke = type.GetMethod("Invoke")!;
        Type[] parameters = Array.ConvertAll(invoke.GetParameters(), x => x.ParameterType);
        return parameters.Length > MaxTypedParameters || Array.Exists(parameters, x => x.IsByRef) ? null
            : invoke.ReturnType != typeof(void) ? s_functions[parameters.Length].MakeGenericType([.. parameters, invoke.ReturnType])
            : parameters.Length == 0 ? s_actions[0]
            : s_actions[parameters.Length].MakeGenericType(parameters);
    }

    /// <summary>橋渡しのメソッドの中のローカル関数。</summary>
    private static MethodInfo GetLambda(Type thunk, string name)
        => Array.Find(thunk.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly), x => x.Name.StartsWith($"<{name}>", StringComparison.Ordinal))!;

    private static Func<Closure, Delegate> CreateFactory(Type type)
    {
        if (GetThunk(type) is not { } thunk)
        {
            DynamicMethod adapter = CreateAdapter(type.GetMethod("Invoke")!, names: []);
            return x => adapter.CreateDelegate(type, x);
        }

        ConstructorInvoker constructor = ConstructorInvoker.Create(thunk.GetConstructors()[0]);
        MethodInfo method = thunk.GetMethod("Invoke")!;
        return x => method.CreateDelegate(type, constructor.Invoke(x));
    }

    /// <param name="invoke">デリゲートの Invoke メソッド。</param>
    /// <param name="names">リフレクションから見える引数の名前。調べられることがないなら空でよい。</param>
    private static DynamicMethod CreateAdapter(MethodInfo invoke, string[] names)
    {
        ParameterInfo[] parameters = invoke.GetParameters();
        DynamicMethod adapter = CreateAdapter(
            invoke.ReturnType, Array.ConvertAll(parameters, x => x.ParameterType), Array.ConvertAll(parameters, x => x.ParameterType.IsByRef && !x.IsIn));
        for (int i = 0; i < names.Length; i++)
        {
            // 0 は戻り値、1 はクロージャーを表す
            adapter.DefineParameter(i + 2, parameters[i].Attributes, names[i]);
        }

        return adapter;
    }

    /// <summary>参照渡しや多数の引数を持つ関数の入口。引数を配列に詰めて呼び出し、参照渡しの分を書き戻す。</summary>
    /// <param name="isOutput">呼び出した後に書き戻す引数かどうか。</param>
    private static DynamicMethod CreateAdapter(Type returnType, Type[] parameters, bool[] isOutput)
    {
        var adapter = new DynamicMethod(Emitter.InternalPrefix + "delegate", returnType, [typeof(Closure), .. parameters], typeof(Delegates).Module, skipVisibility: true);
        ILGenerator il = adapter.GetILGenerator();
        LocalBuilder arguments = il.DeclareLocal(typeof(object?[]));
        LocalBuilder result = il.DeclareLocal(typeof(object));
        il.Emit(OpCodes.Ldc_I4, parameters.Length);
        il.Emit(OpCodes.Newarr, typeof(object));
        il.Emit(OpCodes.Stloc, arguments);
        for (int i = 0; i < parameters.Length; i++)
        {
            Type element = parameters[i].IsByRef ? parameters[i].GetElementType()! : parameters[i];
            il.Emit(OpCodes.Ldloc, arguments);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldarg, (short)(i + 1));
            if (parameters[i].IsByRef)
            {
                il.Emit(OpCodes.Ldobj, element);
            }

            il.Emit(OpCodes.Box, element);
            il.Emit(OpCodes.Stelem_Ref);
        }

        // 例外で終わった場合も、それまでに書き込まれた値を呼び出し元に見せる
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, arguments);
        il.Emit(OpCodes.Call, typeof(Delegates).GetMethod(nameof(InvokeWithReferences))!);
        il.Emit(OpCodes.Stloc, result);
        il.BeginFinallyBlock();
        for (int i = 0; i < parameters.Length; i++)
        {
            if (isOutput[i])
            {
                Type element = parameters[i].GetElementType()!;
                il.Emit(OpCodes.Ldarg, (short)(i + 1));
                il.Emit(OpCodes.Ldloc, arguments);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Unbox_Any, element);
                il.Emit(OpCodes.Stobj, element);
            }
        }

        il.EndExceptionBlock();
        if (returnType != typeof(void))
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Unbox_Any, returnType);
        }

        il.Emit(OpCodes.Ret);
        return adapter;
    }
}

/// <summary>ラムダを見分けるための型 (<see cref="FunctionCode.Marker"/>) から、そのラムダの中身を求める。</summary>
[StackTraceHidden]
internal static class LambdaCode<TMarker>
{
    public static FunctionCode Value = null!;
}

// 引数の数ごとの橋渡し。JIT が済むまでは値を object に入れて解釈実行に渡し、済んだ後は型付きのまま直接呼び出す。
//   Invoke: エンジンの中だけで使うもの
//   InvokeAs: アプリに渡すもの。ラムダごとに違う TMarker を付けて、別のメソッドに見せる
//   InvokeOn: 同じくアプリに渡すもので、this だけを捕捉するラムダに使う。this を最初の引数として閉じ込めるので、Target も this になる
// アプリに渡すのは、2 つの中のローカル関数。名前が <InvokeAs>g__Lambda|0_0 のような形になり、名前の < でラムダを見分けるライブラリでも正しく動く

[StackTraceHidden]
internal sealed class FuncThunk<TResult>(Closure closure)
{
    public TResult Invoke()
        => closure.Code.Native.Typed is Func<object, TResult> f ? f(closure.Environment) : (TResult)closure.Invoke([])!;

    public TResult InvokeAs<TMarker>()
    {
        return Lambda();

        TResult Lambda() => Invoke();
    }

    public static TResult InvokeOn<TMarker>(object self)
    {
        return Lambda(self);

        static TResult Lambda(object self)
            => LambdaCode<TMarker>.Value.Native.Typed is Func<object, TResult> f ? f(LambdaCode<TMarker>.Value.GetEnvironment(self)) : (TResult)Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [])!;
    }
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, TResult>(Closure closure)
{
    public TResult Invoke(T1 a)
        => closure.Code.Native.Typed is Func<object, T1, TResult> f ? f(closure.Environment, a) : (TResult)closure.Invoke([a])!;

    public TResult InvokeAs<TMarker>(T1 a)
    {
        return Lambda(a);

        TResult Lambda(T1 a) => Invoke(a);
    }

    public static TResult InvokeOn<TMarker>(object self, T1 a)
    {
        return Lambda(self, a);

        static TResult Lambda(object self, T1 a)
            => LambdaCode<TMarker>.Value.Native.Typed is Func<object, T1, TResult> f ? f(LambdaCode<TMarker>.Value.GetEnvironment(self), a) : (TResult)Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a])!;
    }
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b)
        => closure.Code.Native.Typed is Func<object, T1, T2, TResult> f ? f(closure.Environment, a, b) : (TResult)closure.Invoke([a, b])!;

    public TResult InvokeAs<TMarker>(T1 a, T2 b)
    {
        return Lambda(a, b);

        TResult Lambda(T1 a, T2 b) => Invoke(a, b);
    }

    public static TResult InvokeOn<TMarker>(object self, T1 a, T2 b)
    {
        return Lambda(self, a, b);

        static TResult Lambda(object self, T1 a, T2 b)
            => LambdaCode<TMarker>.Value.Native.Typed is Func<object, T1, T2, TResult> f ? f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b) : (TResult)Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b])!;
    }
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, T3, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b, T3 c)
        => closure.Code.Native.Typed is Func<object, T1, T2, T3, TResult> f ? f(closure.Environment, a, b, c) : (TResult)closure.Invoke([a, b, c])!;

    public TResult InvokeAs<TMarker>(T1 a, T2 b, T3 c)
    {
        return Lambda(a, b, c);

        TResult Lambda(T1 a, T2 b, T3 c) => Invoke(a, b, c);
    }

    public static TResult InvokeOn<TMarker>(object self, T1 a, T2 b, T3 c)
    {
        return Lambda(self, a, b, c);

        static TResult Lambda(object self, T1 a, T2 b, T3 c)
            => LambdaCode<TMarker>.Value.Native.Typed is Func<object, T1, T2, T3, TResult> f ? f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b, c) : (TResult)Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b, c])!;
    }
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, T3, T4, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b, T3 c, T4 d)
        => closure.Code.Native.Typed is Func<object, T1, T2, T3, T4, TResult> f ? f(closure.Environment, a, b, c, d) : (TResult)closure.Invoke([a, b, c, d])!;

    public TResult InvokeAs<TMarker>(T1 a, T2 b, T3 c, T4 d)
    {
        return Lambda(a, b, c, d);

        TResult Lambda(T1 a, T2 b, T3 c, T4 d) => Invoke(a, b, c, d);
    }

    public static TResult InvokeOn<TMarker>(object self, T1 a, T2 b, T3 c, T4 d)
    {
        return Lambda(self, a, b, c, d);

        static TResult Lambda(object self, T1 a, T2 b, T3 c, T4 d)
            => LambdaCode<TMarker>.Value.Native.Typed is Func<object, T1, T2, T3, T4, TResult> f ? f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b, c, d) : (TResult)Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b, c, d])!;
    }
}

[StackTraceHidden]
internal sealed class ActionThunk(Closure closure)
{
    public void Invoke()
    {
        if (closure.Code.Native.Typed is Action<object> f)
        {
            f(closure.Environment);
        }
        else
        {
            closure.Invoke([]);
        }
    }

    public void InvokeAs<TMarker>()
    {
        Lambda();

        void Lambda() => Invoke();
    }

    public static void InvokeOn<TMarker>(object self)
    {
        Lambda(self);

        static void Lambda(object self)
        {
            if (LambdaCode<TMarker>.Value.Native.Typed is Action<object> f)
            {
                f(LambdaCode<TMarker>.Value.GetEnvironment(self));
            }
            else
            {
                Closure.InvokeOn(LambdaCode<TMarker>.Value, self, []);
            }
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1>(Closure closure)
{
    public void Invoke(T1 a)
    {
        if (closure.Code.Native.Typed is Action<object, T1> f)
        {
            f(closure.Environment, a);
        }
        else
        {
            closure.Invoke([a]);
        }
    }

    public void InvokeAs<TMarker>(T1 a)
    {
        Lambda(a);

        void Lambda(T1 a) => Invoke(a);
    }

    public static void InvokeOn<TMarker>(object self, T1 a)
    {
        Lambda(self, a);

        static void Lambda(object self, T1 a)
        {
            if (LambdaCode<TMarker>.Value.Native.Typed is Action<object, T1> f)
            {
                f(LambdaCode<TMarker>.Value.GetEnvironment(self), a);
            }
            else
            {
                Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a]);
            }
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2>(Closure closure)
{
    public void Invoke(T1 a, T2 b)
    {
        if (closure.Code.Native.Typed is Action<object, T1, T2> f)
        {
            f(closure.Environment, a, b);
        }
        else
        {
            closure.Invoke([a, b]);
        }
    }

    public void InvokeAs<TMarker>(T1 a, T2 b)
    {
        Lambda(a, b);

        void Lambda(T1 a, T2 b) => Invoke(a, b);
    }

    public static void InvokeOn<TMarker>(object self, T1 a, T2 b)
    {
        Lambda(self, a, b);

        static void Lambda(object self, T1 a, T2 b)
        {
            if (LambdaCode<TMarker>.Value.Native.Typed is Action<object, T1, T2> f)
            {
                f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b);
            }
            else
            {
                Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b]);
            }
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2, T3>(Closure closure)
{
    public void Invoke(T1 a, T2 b, T3 c)
    {
        if (closure.Code.Native.Typed is Action<object, T1, T2, T3> f)
        {
            f(closure.Environment, a, b, c);
        }
        else
        {
            closure.Invoke([a, b, c]);
        }
    }

    public void InvokeAs<TMarker>(T1 a, T2 b, T3 c)
    {
        Lambda(a, b, c);

        void Lambda(T1 a, T2 b, T3 c) => Invoke(a, b, c);
    }

    public static void InvokeOn<TMarker>(object self, T1 a, T2 b, T3 c)
    {
        Lambda(self, a, b, c);

        static void Lambda(object self, T1 a, T2 b, T3 c)
        {
            if (LambdaCode<TMarker>.Value.Native.Typed is Action<object, T1, T2, T3> f)
            {
                f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b, c);
            }
            else
            {
                Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b, c]);
            }
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2, T3, T4>(Closure closure)
{
    public void Invoke(T1 a, T2 b, T3 c, T4 d)
    {
        if (closure.Code.Native.Typed is Action<object, T1, T2, T3, T4> f)
        {
            f(closure.Environment, a, b, c, d);
        }
        else
        {
            closure.Invoke([a, b, c, d]);
        }
    }

    public void InvokeAs<TMarker>(T1 a, T2 b, T3 c, T4 d)
    {
        Lambda(a, b, c, d);

        void Lambda(T1 a, T2 b, T3 c, T4 d) => Invoke(a, b, c, d);
    }

    public static void InvokeOn<TMarker>(object self, T1 a, T2 b, T3 c, T4 d)
    {
        Lambda(self, a, b, c, d);

        static void Lambda(object self, T1 a, T2 b, T3 c, T4 d)
        {
            if (LambdaCode<TMarker>.Value.Native.Typed is Action<object, T1, T2, T3, T4> f)
            {
                f(LambdaCode<TMarker>.Value.GetEnvironment(self), a, b, c, d);
            }
            else
            {
                Closure.InvokeOn(LambdaCode<TMarker>.Value, self, [a, b, c, d]);
            }
        }
    }
}
