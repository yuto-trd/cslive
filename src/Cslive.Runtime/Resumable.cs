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
    private static readonly ConcurrentDictionary<Type, Awaitable> s_patterns = new();

    public abstract object GetAwaiter(object value);

    public abstract bool IsCompleted(object awaiter);

    public abstract object? GetResult(object awaiter);

    public abstract void OnCompleted(object awaiter, Action continuation);

    /// <param name="getAwaiter">拡張メソッドの GetAwaiter。通常のインスタンスメソッドなら null。</param>
    public static Awaitable For(Type type, MethodInfo? getAwaiter)
        => getAwaiter is null ? s_patterns.GetOrAdd(type, Create) : new PatternAwaitable(getAwaiter);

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
/// 外側は通常の C# の async メソッドで書ける。結果の Task や ExecutionContext の扱いは、コンパイラが生成するものと同じになる。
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
            return RunTask;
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
        try
        {
            return f.Function.Step(f);
        }
        catch (Exception e) when (SourceTrace.Publish(e))
        {
            throw;
        }
    }

    private static async void RunVoid(Frame f)
    {
        while (!Advance(f))
        {
            await new Suspension(f);
        }
    }

    private static async Task RunTask(Frame f)
    {
        while (!Advance(f))
        {
            await new Suspension(f);
        }
    }

    private static async Task<T> RunTask<T>(Frame f)
    {
        while (!Advance(f))
        {
            await new Suspension(f);
        }

        return (T)f.Result!;
    }

    private static async ValueTask RunValueTask(Frame f)
    {
        while (!Advance(f))
        {
            await new Suspension(f);
        }
    }

    private static async ValueTask<T> RunValueTask<T>(Frame f)
    {
        while (!Advance(f))
        {
            await new Suspension(f);
        }

        return (T)f.Result!;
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
        try
        {
            if (frame.Function.Step(frame))
            {
                return false;
            }
        }
        catch (Exception e) when (SourceTrace.Publish(e))
        {
            throw;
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
