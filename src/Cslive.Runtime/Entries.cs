using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Cslive.Runtime;

/// <summary>構造体のメソッドの型。自分自身を書き換えられるように、this を参照で渡す。</summary>
public delegate void StructAction<TSelf>(ref TSelf self);

public delegate void StructAction<TSelf, T1>(ref TSelf self, T1 a);

public delegate void StructAction<TSelf, T1, T2>(ref TSelf self, T1 a, T2 b);

public delegate void StructAction<TSelf, T1, T2, T3>(ref TSelf self, T1 a, T2 b, T3 c);

public delegate void StructAction<TSelf, T1, T2, T3, T4>(ref TSelf self, T1 a, T2 b, T3 c, T4 d);

public delegate void StructAction<TSelf, T1, T2, T3, T4, T5>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e);

public delegate void StructAction<TSelf, T1, T2, T3, T4, T5, T6>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f);

public delegate void StructAction<TSelf, T1, T2, T3, T4, T5, T6, T7>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g);

public delegate TResult StructFunc<TSelf, TResult>(ref TSelf self);

public delegate TResult StructFunc<TSelf, T1, TResult>(ref TSelf self, T1 a);

public delegate TResult StructFunc<TSelf, T1, T2, TResult>(ref TSelf self, T1 a, T2 b);

public delegate TResult StructFunc<TSelf, T1, T2, T3, TResult>(ref TSelf self, T1 a, T2 b, T3 c);

public delegate TResult StructFunc<TSelf, T1, T2, T3, T4, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d);

public delegate TResult StructFunc<TSelf, T1, T2, T3, T4, T5, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e);

public delegate TResult StructFunc<TSelf, T1, T2, T3, T4, T5, T6, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f);

public delegate TResult StructFunc<TSelf, T1, T2, T3, T4, T5, T6, T7, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g);

/// <summary>
/// 殻のメソッドから呼ばれる入口。引数の数ごとに用意する (これより多い場合は Call を使う)。
/// JIT が済んでいれば、値を object に入れずに直接呼び出す。殻は、参照型の引数と戻り値をすべて object として渡す。
/// </summary>
public sealed partial class InterpretedMethod
{
    // ---- クラスのメソッドと静的メソッド ----

    public void Execute()
    {
        if (_typed is { } typed)
        {
            As<Action>(typed)();
        }
        else
        {
            Run([]);
        }
    }

    public void Execute<T1>(T1 a)
    {
        if (_typed is { } typed)
        {
            As<Action<T1>>(typed)(a);
        }
        else
        {
            Run([a]);
        }
    }

    public void Execute<T1, T2>(T1 a, T2 b)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2>>(typed)(a, b);
        }
        else
        {
            Run([a, b]);
        }
    }

    public void Execute<T1, T2, T3>(T1 a, T2 b, T3 c)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3>>(typed)(a, b, c);
        }
        else
        {
            Run([a, b, c]);
        }
    }

    public void Execute<T1, T2, T3, T4>(T1 a, T2 b, T3 c, T4 d)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3, T4>>(typed)(a, b, c, d);
        }
        else
        {
            Run([a, b, c, d]);
        }
    }

    public void Execute<T1, T2, T3, T4, T5>(T1 a, T2 b, T3 c, T4 d, T5 e)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3, T4, T5>>(typed)(a, b, c, d, e);
        }
        else
        {
            Run([a, b, c, d, e]);
        }
    }

    public void Execute<T1, T2, T3, T4, T5, T6>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3, T4, T5, T6>>(typed)(a, b, c, d, e, f);
        }
        else
        {
            Run([a, b, c, d, e, f]);
        }
    }

    public void Execute<T1, T2, T3, T4, T5, T6, T7>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3, T4, T5, T6, T7>>(typed)(a, b, c, d, e, f, g);
        }
        else
        {
            Run([a, b, c, d, e, f, g]);
        }
    }

    public void Execute<T1, T2, T3, T4, T5, T6, T7, T8>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g, T8 h)
    {
        if (_typed is { } typed)
        {
            As<Action<T1, T2, T3, T4, T5, T6, T7, T8>>(typed)(a, b, c, d, e, f, g, h);
        }
        else
        {
            Run([a, b, c, d, e, f, g, h]);
        }
    }

    public TResult Invoke<TResult>() => _typed is { } typed ? As<Func<TResult>>(typed)() : (TResult)Run([])!;

    public TResult Invoke<T1, TResult>(T1 a) => _typed is { } typed ? As<Func<T1, TResult>>(typed)(a) : (TResult)Run([a])!;

    public TResult Invoke<T1, T2, TResult>(T1 a, T2 b) => _typed is { } typed ? As<Func<T1, T2, TResult>>(typed)(a, b) : (TResult)Run([a, b])!;

    public TResult Invoke<T1, T2, T3, TResult>(T1 a, T2 b, T3 c) => _typed is { } typed ? As<Func<T1, T2, T3, TResult>>(typed)(a, b, c) : (TResult)Run([a, b, c])!;

    public TResult Invoke<T1, T2, T3, T4, TResult>(T1 a, T2 b, T3 c, T4 d) => _typed is { } typed ? As<Func<T1, T2, T3, T4, TResult>>(typed)(a, b, c, d) : (TResult)Run([a, b, c, d])!;

    public TResult Invoke<T1, T2, T3, T4, T5, TResult>(T1 a, T2 b, T3 c, T4 d, T5 e) => _typed is { } typed ? As<Func<T1, T2, T3, T4, T5, TResult>>(typed)(a, b, c, d, e) : (TResult)Run([a, b, c, d, e])!;

    public TResult Invoke<T1, T2, T3, T4, T5, T6, TResult>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f) => _typed is { } typed ? As<Func<T1, T2, T3, T4, T5, T6, TResult>>(typed)(a, b, c, d, e, f) : (TResult)Run([a, b, c, d, e, f])!;

    public TResult Invoke<T1, T2, T3, T4, T5, T6, T7, TResult>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g) => _typed is { } typed ? As<Func<T1, T2, T3, T4, T5, T6, T7, TResult>>(typed)(a, b, c, d, e, f, g) : (TResult)Run([a, b, c, d, e, f, g])!;

    public TResult Invoke<T1, T2, T3, T4, T5, T6, T7, T8, TResult>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g, T8 h) => _typed is { } typed ? As<Func<T1, T2, T3, T4, T5, T6, T7, T8, TResult>>(typed)(a, b, c, d, e, f, g, h) : (TResult)Run([a, b, c, d, e, f, g, h])!;

    // ---- 構造体のメソッド ----

    public void ExecuteOn<TSelf>(ref TSelf self)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf>>(typed)(ref self);
        }
        else
        {
            RunOn(ref self, [self]);
        }
    }

    public void ExecuteOn<TSelf, T1>(ref TSelf self, T1 a)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1>>(typed)(ref self, a);
        }
        else
        {
            RunOn(ref self, [self, a]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2>(ref TSelf self, T1 a, T2 b)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2>>(typed)(ref self, a, b);
        }
        else
        {
            RunOn(ref self, [self, a, b]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2, T3>(ref TSelf self, T1 a, T2 b, T3 c)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2, T3>>(typed)(ref self, a, b, c);
        }
        else
        {
            RunOn(ref self, [self, a, b, c]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2, T3, T4>(ref TSelf self, T1 a, T2 b, T3 c, T4 d)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2, T3, T4>>(typed)(ref self, a, b, c, d);
        }
        else
        {
            RunOn(ref self, [self, a, b, c, d]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2, T3, T4, T5>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2, T3, T4, T5>>(typed)(ref self, a, b, c, d, e);
        }
        else
        {
            RunOn(ref self, [self, a, b, c, d, e]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2, T3, T4, T5, T6>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2, T3, T4, T5, T6>>(typed)(ref self, a, b, c, d, e, f);
        }
        else
        {
            RunOn(ref self, [self, a, b, c, d, e, f]);
        }
    }

    public void ExecuteOn<TSelf, T1, T2, T3, T4, T5, T6, T7>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g)
    {
        if (_typed is { } typed)
        {
            As<StructAction<TSelf, T1, T2, T3, T4, T5, T6, T7>>(typed)(ref self, a, b, c, d, e, f, g);
        }
        else
        {
            RunOn(ref self, [self, a, b, c, d, e, f, g]);
        }
    }

    public TResult InvokeOn<TSelf, TResult>(ref TSelf self)
        => _typed is { } typed ? As<StructFunc<TSelf, TResult>>(typed)(ref self) : (TResult)RunOn(ref self, [self])!;

    public TResult InvokeOn<TSelf, T1, TResult>(ref TSelf self, T1 a)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, TResult>>(typed)(ref self, a) : (TResult)RunOn(ref self, [self, a])!;

    public TResult InvokeOn<TSelf, T1, T2, TResult>(ref TSelf self, T1 a, T2 b)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, TResult>>(typed)(ref self, a, b) : (TResult)RunOn(ref self, [self, a, b])!;

    public TResult InvokeOn<TSelf, T1, T2, T3, TResult>(ref TSelf self, T1 a, T2 b, T3 c)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, T3, TResult>>(typed)(ref self, a, b, c) : (TResult)RunOn(ref self, [self, a, b, c])!;

    public TResult InvokeOn<TSelf, T1, T2, T3, T4, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, T3, T4, TResult>>(typed)(ref self, a, b, c, d) : (TResult)RunOn(ref self, [self, a, b, c, d])!;

    public TResult InvokeOn<TSelf, T1, T2, T3, T4, T5, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, T3, T4, T5, TResult>>(typed)(ref self, a, b, c, d, e) : (TResult)RunOn(ref self, [self, a, b, c, d, e])!;

    public TResult InvokeOn<TSelf, T1, T2, T3, T4, T5, T6, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, T3, T4, T5, T6, TResult>>(typed)(ref self, a, b, c, d, e, f) : (TResult)RunOn(ref self, [self, a, b, c, d, e, f])!;

    public TResult InvokeOn<TSelf, T1, T2, T3, T4, T5, T6, T7, TResult>(ref TSelf self, T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g)
        => _typed is { } typed ? As<StructFunc<TSelf, T1, T2, T3, T4, T5, T6, T7, TResult>>(typed)(ref self, a, b, c, d, e, f, g) : (TResult)RunOn(ref self, [self, a, b, c, d, e, f, g])!;

    /// <summary>JIT した結果を、本来の型のデリゲートとして扱う。型は殻とエンジンで同じ規則から決めているので、リリース版では確かめない。</summary>
    private static T As<T>(Delegate typed) where T : Delegate
#if DEBUG
        => (T)typed;
#else
        => Unsafe.As<T>(typed);
#endif
}
