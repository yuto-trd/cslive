using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cslive.Runtime;

/// <summary>
/// await できる型の扱い方。解釈実行と JIT したコードのどちらからも、同じものを使う。
/// </summary>
[StackTraceHidden]
internal abstract class Awaitable
{
    private static readonly TypeCache<Awaitable> s_patterns = new(Create);

    public abstract object GetAwaiter(object value);

    public abstract bool IsCompleted(object awaiter);

    public abstract object? GetResult(object awaiter);

    public abstract void OnCompleted(object awaiter, Action continuation);

    /// <param name="getAwaiter">拡張メソッドの GetAwaiter。通常のインスタンスメソッドなら null。</param>
    public static Awaitable For(Type type, MethodInfo? getAwaiter)
        => getAwaiter is null ? s_patterns.Get(type) : new PatternAwaitable(getAwaiter);

    private static Awaitable Create(Type type)
    {
        if (type == typeof(Task))
        {
            return new TaskAwaitable();
        }

        if (type == typeof(ValueTask))
        {
            return new ValueTaskAwaitable();
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() is var definition
            && (definition == typeof(Task<>) || definition == typeof(ValueTask<>)))
        {
            Type pattern = definition == typeof(Task<>) ? typeof(TaskAwaitable<>) : typeof(ValueTaskAwaitable<>);
            return (Awaitable)Activator.CreateInstance(pattern.MakeGenericType(type.GetGenericArguments()))!;
        }

        return new PatternAwaitable(type.GetMethod("GetAwaiter", MemberResolver.All & ~BindingFlags.Static, [])
            ?? throw new MissingMethodException(type.FullName, "GetAwaiter"));
    }

    // Task と ValueTask は、それ自身を「待っているもの」として持ち回る。TaskAwaiter を object に入れ直さずに済む

    [StackTraceHidden]
    private sealed class TaskAwaitable : Awaitable
    {
        public override object GetAwaiter(object value) => value;

        public override bool IsCompleted(object awaiter) => ((Task)awaiter).IsCompleted;

        public override object? GetResult(object awaiter)
        {
            ((Task)awaiter).GetAwaiter().GetResult();
            return null;
        }

        public override void OnCompleted(object awaiter, Action continuation) => ((Task)awaiter).GetAwaiter().UnsafeOnCompleted(continuation);
    }

    [StackTraceHidden]
    private sealed class TaskAwaitable<T> : Awaitable
    {
        public override object GetAwaiter(object value) => value;

        public override bool IsCompleted(object awaiter) => ((Task<T>)awaiter).IsCompleted;

        public override object? GetResult(object awaiter) => ((Task<T>)awaiter).GetAwaiter().GetResult();

        public override void OnCompleted(object awaiter, Action continuation) => ((Task<T>)awaiter).GetAwaiter().UnsafeOnCompleted(continuation);
    }

    [StackTraceHidden]
    private sealed class ValueTaskAwaitable : Awaitable
    {
        public override object GetAwaiter(object value) => value;

        public override bool IsCompleted(object awaiter) => ((ValueTask)awaiter).IsCompleted;

        public override object? GetResult(object awaiter)
        {
            ((ValueTask)awaiter).GetAwaiter().GetResult();
            return null;
        }

        public override void OnCompleted(object awaiter, Action continuation) => ((ValueTask)awaiter).GetAwaiter().UnsafeOnCompleted(continuation);
    }

    [StackTraceHidden]
    private sealed class ValueTaskAwaitable<T> : Awaitable
    {
        public override object GetAwaiter(object value) => value;

        public override bool IsCompleted(object awaiter) => ((ValueTask<T>)awaiter).IsCompleted;

        public override object? GetResult(object awaiter) => ((ValueTask<T>)awaiter).GetAwaiter().GetResult();

        public override void OnCompleted(object awaiter, Action continuation) => ((ValueTask<T>)awaiter).GetAwaiter().UnsafeOnCompleted(continuation);
    }

    /// <summary>GetAwaiter / IsCompleted / GetResult を持つ任意の型 (ConfigureAwait の結果や独自の型)。</summary>
    [StackTraceHidden]
    private sealed class PatternAwaitable : Awaitable
    {
        private readonly bool _isExtension;
        private readonly MethodInvoker _getAwaiter;
        private readonly MethodInvoker _isCompleted;
        private readonly MethodInvoker _getResult;

        public PatternAwaitable(MethodInfo getAwaiter)
        {
            Type awaiter = getAwaiter.ReturnType;
            _isExtension = getAwaiter.IsStatic;
            _getAwaiter = MethodInvoker.Create(getAwaiter);
            _isCompleted = MethodInvoker.Create(awaiter.GetProperty("IsCompleted", MemberResolver.All)!.GetMethod!);
            _getResult = MethodInvoker.Create(awaiter.GetMethod("GetResult", MemberResolver.All, [])!);
        }

        public override object GetAwaiter(object value) => (_isExtension ? _getAwaiter.Invoke(null, value) : _getAwaiter.Invoke(value))!;

        public override bool IsCompleted(object awaiter) => (bool)_isCompleted.Invoke(awaiter)!;

        public override object? GetResult(object awaiter) => _getResult.Invoke(awaiter);

        public override void OnCompleted(object awaiter, Action continuation)
        {
            if (awaiter is ICriticalNotifyCompletion critical)
            {
                critical.UnsafeOnCompleted(continuation);
            }
            else
            {
                ((INotifyCompletion)awaiter).OnCompleted(continuation);
            }
        }
    }
}

/// <summary>
/// async メソッドとイテレーターの入れ物。中断のたびにフレームから抜けて戻ってくるので、
/// 外側はコンパイラが生成するものと同じ形の状態機械になる。結果の Task や ExecutionContext の扱いも同じになる。
/// </summary>
[StackTraceHidden]
internal static class Resumable
{
    public static object? Start(FunctionCode code, Frame frame) => (code.Starter ??= CreateStarter(code))(frame);

    private static Func<Frame, object?> CreateStarter(FunctionCode code)
    {
        Type type = code.ReturnType;
        if (type == typeof(void))
        {
            return static f =>
            {
                RunVoid(f);
                return null;
            };
        }

        if (type == typeof(Task))
        {
            return static f => RunTask(f);
        }

        if (type == typeof(ValueTask))
        {
            return static f => RunValueTask(f);
        }

        if (type == typeof(IEnumerable) || type == typeof(IEnumerator))
        {
            return static f => new Iterator<object?>(f);
        }

        Type definition = type.GetGenericTypeDefinition();
        string name = definition == typeof(Task<>) ? nameof(StartTask)
            : definition == typeof(ValueTask<>) ? nameof(StartValueTask)
            : definition == typeof(IEnumerable<>) || definition == typeof(IEnumerator<>) ? nameof(StartIterator)
            : definition == typeof(IAsyncEnumerable<>) || definition == typeof(IAsyncEnumerator<>) ? nameof(StartAsyncIterator)
            : throw new NotSupportedException($"async method or iterator that returns {type}");
        return typeof(Resumable).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(type.GetGenericArguments())
            .CreateDelegate<Func<Frame, object?>>();
    }

    private static object? StartTask<T>(Frame f) => RunTask<T>(f);

    private static object? StartValueTask<T>(Frame f) => RunValueTask<T>(f);

    private static object? StartIterator<T>(Frame f) => new Iterator<T>(f);

    private static object? StartAsyncIterator<T>(Frame f) => new AsyncIterator<T>(f);

    /// <summary>完了か中断まで進める。例外は、結果の Task に保存される前に、利用者のソースの位置で表示されるようにする。</summary>
    public static bool Advance(Frame f)
    {
        bool isLeft = false;
        try
        {
            bool isCompleted = f.Function.Step(f);
            isLeft = true;
            return isCompleted;
        }
        catch (Exception e) when (SourceTrace.Publish(e))
        {
            throw;
        }
        finally
        {
            if (!isLeft)
            {
                SourceTrace.Complete();
            }
        }
    }

    private static void RunVoid(Frame f)
    {
        var runner = new VoidRunner { Builder = AsyncVoidMethodBuilder.Create(), Frame = f };
        runner.Builder.Start(ref runner);
    }

    private static Task RunTask(Frame f) => RunTask<object?>(f);

    private static Task<T> RunTask<T>(Frame f)
    {
        var runner = new TaskRunner<T> { Builder = AsyncTaskMethodBuilder<T>.Create(), Frame = f };
        runner.Builder.Start(ref runner);
        return runner.Builder.Task;
    }

    private static ValueTask RunValueTask(Frame f) => new(RunTask<object?>(f));

    private static ValueTask<T> RunValueTask<T>(Frame f) => new(RunTask<T>(f));

    // async メソッドとして書くと、コンパイラが作る型には StackTraceHidden を付けられず、例外の表示にエンジン内部の行が混ざる

    [StackTraceHidden]
    private struct TaskRunner<T> : IAsyncStateMachine
    {
        public AsyncTaskMethodBuilder<T> Builder;
        public Frame Frame;

        public void MoveNext()
        {
            T result;
            try
            {
                if (!Advance(Frame))
                {
                    var suspension = new Suspension(Frame);
                    Builder.AwaitUnsafeOnCompleted(ref suspension, ref this);
                    return;
                }

                result = Frame.Result is { } value ? (T)value : default!;
            }
            catch (Exception e)
            {
                // ここで捕まえるまでの間に記録された、エンジン自身の呼び出しを取り除く
                SourceTrace.Publish(e);
                Builder.SetException(e);
                return;
            }

            Builder.SetResult(result);
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => Builder.SetStateMachine(stateMachine);
    }

    [StackTraceHidden]
    private struct VoidRunner : IAsyncStateMachine
    {
        public AsyncVoidMethodBuilder Builder;
        public Frame Frame;

        public void MoveNext()
        {
            try
            {
                if (!Advance(Frame))
                {
                    var suspension = new Suspension(Frame);
                    Builder.AwaitUnsafeOnCompleted(ref suspension, ref this);
                    return;
                }
            }
            catch (Exception e)
            {
                // ここで捕まえるまでの間に記録された、エンジン自身の呼び出しを取り除く
                SourceTrace.Publish(e);
                Builder.SetException(e);
                return;
            }

            Builder.SetResult();
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => Builder.SetStateMachine(stateMachine);
    }
}

/// <summary>フレームが待っている処理が終わるまで待つ。結果の取り出しは、再開したフレーム側が行う。</summary>
internal readonly struct Suspension(Frame frame) : ICriticalNotifyCompletion
{
    public bool IsCompleted => false;

    public Suspension GetAwaiter() => this;

    public void GetResult()
    {
    }

    public void OnCompleted(Action continuation) => frame.Awaitable!.OnCompleted(frame.Awaiter!, continuation);

    public void UnsafeOnCompleted(Action continuation) => OnCompleted(continuation);
}

/// <summary>yield return を使うメソッドの戻り値。</summary>
[StackTraceHidden]
internal sealed class Iterator<T>(Frame frame) : IEnumerable<T>, IEnumerator<T>
{
    private bool _isStarted;
    private bool _isDone;

    public T Current { get; private set; } = default!;

    object? IEnumerator.Current => Current;

    public IEnumerator<T> GetEnumerator() => new Iterator<T>(CopyFrame(frame));

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool MoveNext()
    {
        if (_isDone)
        {
            return false;
        }

        // 途中で例外が起きた場合は、それ以降は空になる
        _isStarted = true;
        _isDone = true;
        if (Resumable.Advance(frame))
        {
            return false;
        }

        _isDone = false;
        Current = (T)frame.Current!;
        return true;
    }

    public void Reset() => throw new NotSupportedException();

    public void Dispose()
    {
        if (_isStarted && !_isDone)
        {
            _isDone = true;
            frame.IsDisposing = true;
            frame.Function.Step(frame);
        }

        _isDone = true;
    }

    /// <summary>引数だけが設定された、まだ実行していないフレームを複製する。</summary>
    internal static Frame CopyFrame(Frame source)
    {
        FunctionCode code = source.Function;
        var slots = (object?[])source.Slots.Clone();
        for (int slot = code.FirstParameter; slot < code.FirstParameter + code.Info.ParameterCount; slot++)
        {
            if (code.Boxed[slot])
            {
                slots[slot] = code.CreateBox(slot, ((IStrongBox)slots[slot]!).Value);
            }
        }

        return new Frame(code, slots);
    }
}

[StackTraceHidden]
internal sealed class AsyncIterator<T>(Frame frame) : IAsyncEnumerable<T>, IAsyncEnumerator<T>
{
    private bool _isStarted;
    private bool _isDone;

    public T Current { get; private set; } = default!;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new AsyncIterator<T>(Iterator<T>.CopyFrame(frame));

    public async ValueTask<bool> MoveNextAsync()
    {
        if (_isDone)
        {
            return false;
        }

        _isStarted = true;
        _isDone = true;
        while (!Resumable.Advance(frame))
        {
            if (frame.Awaiter is null)
            {
                _isDone = false;
                Current = (T)frame.Current!;
                return true;
            }

            await new Suspension(frame);
        }

        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_isStarted && !_isDone)
        {
            _isDone = true;
            frame.IsDisposing = true;
            while (!Resumable.Advance(frame))
            {
                await new Suspension(frame);
            }
        }

        _isDone = true;
    }
}
