using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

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
    private static readonly ConcurrentDictionary<Type, Func<Closure, Delegate>> s_factories = new();

    /// <summary>ローカル関数を呼び出すためのデリゲートの型。</summary>
    public static Type GetDefaultType(FunctionCode code) => GetType(code.ParameterTypes, code.ReturnType);

    /// <summary>JIT した関数の型。捕捉した変数の配列を先頭の引数として受け取る。表せない場合は null。</summary>
    public static Type? GetNativeType(FunctionCode code)
        => code.ParameterTypes.Length > MaxTypedParameters || code.HasReferenceParameters
            ? null
            : GetType([typeof(object?[]), .. code.ParameterTypes], code.ReturnType);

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

    public static Delegate Create(Type type, Closure closure) => s_factories.GetOrAdd(type, CreateFactory)(closure);

    /// <summary>関数を呼び出し、out 引数などの最後の値を配列に書き戻す。</summary>
    public static object? InvokeWithReferences(Closure closure, object?[] arguments)
    {
        object? result = closure.Run(arguments, out Frame frame);
        FunctionCode code = frame.Function;
        for (int i = 0; i < arguments.Length; i++)
        {
            object? value = frame.Slots[code.FirstParameter + i];
            arguments[i] = code.Boxed[code.FirstParameter + i] ? ((IStrongBox)value!).Value : value;
        }

        return result;
    }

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

    private static Func<Closure, Delegate> CreateFactory(Type type)
    {
        MethodInfo invoke = type.GetMethod("Invoke")!;
        Type[] parameters = Array.ConvertAll(invoke.GetParameters(), x => x.ParameterType);
        if (parameters.Length > MaxTypedParameters || Array.Exists(parameters, x => x.IsByRef))
        {
            DynamicMethod adapter = CreateAdapter(invoke, parameters);
            return x => adapter.CreateDelegate(type, x);
        }

        Type thunk = invoke.ReturnType == typeof(void)
            ? parameters.Length == 0 ? s_actions[0] : s_actions[parameters.Length].MakeGenericType(parameters)
            : s_functions[parameters.Length].MakeGenericType([.. parameters, invoke.ReturnType]);
        ConstructorInvoker constructor = ConstructorInvoker.Create(thunk.GetConstructors()[0]);
        MethodInfo method = thunk.GetMethod("Invoke")!;
        return x => method.CreateDelegate(type, constructor.Invoke(x));
    }

    /// <summary>参照渡しや多数の引数を持つデリゲート。引数を配列に詰めて呼び出し、参照渡しの分を書き戻す。</summary>
    private static DynamicMethod CreateAdapter(MethodInfo invoke, Type[] parameters)
    {
        var adapter = new DynamicMethod(Emitter.InternalPrefix + "delegate", invoke.ReturnType, [typeof(Closure), .. parameters], typeof(Delegates).Module, skipVisibility: true);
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

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, arguments);
        il.Emit(OpCodes.Call, typeof(Delegates).GetMethod(nameof(InvokeWithReferences))!);
        il.Emit(OpCodes.Stloc, result);
        for (int i = 0; i < parameters.Length; i++)
        {
            if (parameters[i].IsByRef && !invoke.GetParameters()[i].IsIn)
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

        if (invoke.ReturnType != typeof(void))
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Unbox_Any, invoke.ReturnType);
        }

        il.Emit(OpCodes.Ret);
        return adapter;
    }
}

// 引数の数ごとの橋渡し。JIT が済むまでは値を object に入れて解釈実行に渡し、済んだ後は型付きのまま直接呼び出す

[StackTraceHidden]
internal sealed class FuncThunk<TResult>(Closure closure)
{
    public TResult Invoke()
        => closure.Code.Native.Typed is Func<object?[], TResult> f ? f(closure.Captured) : (TResult)closure.Invoke([])!;
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, TResult>(Closure closure)
{
    public TResult Invoke(T1 a)
        => closure.Code.Native.Typed is Func<object?[], T1, TResult> f ? f(closure.Captured, a) : (TResult)closure.Invoke([a])!;
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b)
        => closure.Code.Native.Typed is Func<object?[], T1, T2, TResult> f ? f(closure.Captured, a, b) : (TResult)closure.Invoke([a, b])!;
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, T3, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b, T3 c)
        => closure.Code.Native.Typed is Func<object?[], T1, T2, T3, TResult> f ? f(closure.Captured, a, b, c) : (TResult)closure.Invoke([a, b, c])!;
}

[StackTraceHidden]
internal sealed class FuncThunk<T1, T2, T3, T4, TResult>(Closure closure)
{
    public TResult Invoke(T1 a, T2 b, T3 c, T4 d)
        => closure.Code.Native.Typed is Func<object?[], T1, T2, T3, T4, TResult> f
            ? f(closure.Captured, a, b, c, d) : (TResult)closure.Invoke([a, b, c, d])!;
}

[StackTraceHidden]
internal sealed class ActionThunk(Closure closure)
{
    public void Invoke()
    {
        if (closure.Code.Native.Typed is Action<object?[]> f)
        {
            f(closure.Captured);
        }
        else
        {
            closure.Invoke([]);
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1>(Closure closure)
{
    public void Invoke(T1 a)
    {
        if (closure.Code.Native.Typed is Action<object?[], T1> f)
        {
            f(closure.Captured, a);
        }
        else
        {
            closure.Invoke([a]);
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2>(Closure closure)
{
    public void Invoke(T1 a, T2 b)
    {
        if (closure.Code.Native.Typed is Action<object?[], T1, T2> f)
        {
            f(closure.Captured, a, b);
        }
        else
        {
            closure.Invoke([a, b]);
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2, T3>(Closure closure)
{
    public void Invoke(T1 a, T2 b, T3 c)
    {
        if (closure.Code.Native.Typed is Action<object?[], T1, T2, T3> f)
        {
            f(closure.Captured, a, b, c);
        }
        else
        {
            closure.Invoke([a, b, c]);
        }
    }
}

[StackTraceHidden]
internal sealed class ActionThunk<T1, T2, T3, T4>(Closure closure)
{
    public void Invoke(T1 a, T2 b, T3 c, T4 d)
    {
        if (closure.Code.Native.Typed is Action<object?[], T1, T2, T3, T4> f)
        {
            f(closure.Captured, a, b, c, d);
        }
        else
        {
            closure.Invoke([a, b, c, d]);
        }
    }
}
