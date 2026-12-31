using System.Runtime.CompilerServices;

namespace Corpus;

[Corpus]
public static class Async
{
    private static async Task<int> Delayed(int value, int milliseconds = 1)
    {
        await Task.Delay(milliseconds);
        return value;
    }

    public static async Task Basics()
    {
        int a = await Delayed(1);
        int b = await Delayed(2) + await Delayed(3);
        Out.Line(a, b, await Delayed(4) * 2, $"{await Delayed(5)}-{await Delayed(6)}");
        int total = 10;
        total += await Delayed(5);
        int[] array = [1, 2, 3];
        array[await Delayed(1)] = await Delayed(20);
        array[0] += await Delayed(100);
        Out.Line(total, array, Add(await Delayed(1), 2, await Delayed(3)));
        var box = new Box();
        box.Value += await Delayed(7);
        box.Property = await Delayed(8);
        box.Property += await Delayed(1);
        Out.Line(box.Value, box.Property, await ValueTasks(3), await Task.FromResult("即時"));
        await Task.Yield();
        await Delayed(1).ConfigureAwait(false);
        Out.Line((await Delayed(9)).ToString().Length, (await Delayed(1)) == 1 ? await Delayed(2) : await Delayed(3), await Delayed(0) > 0 && await Delayed(1) > 0);

        static int Add(int x, int y, int z) => (x * 100) + (y * 10) + z;
    }

    private sealed class Box
    {
        public int Value = 1;

        public int Property { get; set; }
    }

    private static async ValueTask<int> ValueTasks(int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += await new ValueTask<int>(i);
            await ValueTask.CompletedTask;
        }

        return sum;
    }

    public static async Task ExceptionsInAsync()
    {
        try
        {
            await Fail("失敗");
        }
        catch (InvalidOperationException e)
        {
            await Task.Delay(1);
            Out.Line(e.Message);
        }
        finally
        {
            await Task.Delay(1);
            Console.Write("非同期の finally ");
        }

        Out.Line(await TryFinally(0), await TryFinally(1), await TryFinally(2), await TryFinally(3));
        Task canceled = Cancel();
        try
        {
            await canceled;
        }
        catch (OperationCanceledException)
        {
            Out.Line(canceled.IsCanceled, canceled.IsFaulted);
        }

        try
        {
            await Task.WhenAll(Fail("a"), Delayed(1));
        }
        catch (Exception e) when (e.Message.Length == 1)
        {
            Out.Line(e.Message);
        }

        Task failed = Fail("すぐ");
        try
        {
            await failed;
        }
        catch (Exception e)
        {
            try
            {
                await Rethrow(e);
            }
            catch (Exception f)
            {
                Out.Line(ReferenceEquals(e, f));
            }
        }

        static async Task Rethrow(Exception e)
        {
            try
            {
                await Task.Delay(1);
                throw e;
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(1);
                throw;
            }
        }

        static async Task Fail(string message)
        {
            await Task.Delay(1);
            throw new InvalidOperationException(message);
        }

        static async Task Cancel()
        {
            await Task.Delay(1);
            throw new OperationCanceledException();
        }

        static async Task<string> TryFinally(int kind)
        {
            string log = "";
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    log += i;
                    if (kind == 1 && i == 1)
                    {
                        return log + "戻る";
                    }

                    if (kind == 2 && i == 1)
                    {
                        break;
                    }

                    if (kind == 3 && i == 0)
                    {
                        continue;
                    }

                    log += "本";
                }
                finally
                {
                    await Task.Delay(1);
                    log += "後";
                    Console.Write(log + " ");
                }

                log += "外";
            }

            return log;
        }
    }

    private static async IAsyncEnumerable<int> Produce(int n)
    {
        try
        {
            for (int i = 0; i < n; i++)
            {
                await Task.Delay(1);
                yield return i;
            }
        }
        finally
        {
            await Task.Delay(1);
            Console.Write("非同期列挙の後始末 ");
        }
    }

    private sealed class AsyncResource(string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Task.Delay(1);
            Console.Write($"~{name} ");
        }
    }

    public static async Task Streams()
    {
        int sum = 0;
        await foreach (int x in Produce(5))
        {
            sum += x;
            if (x == 3)
            {
                break;
            }
        }

        await foreach (int x in Produce(2).ConfigureAwait(false))
        {
            sum += x * 100;
        }

        await using (new AsyncResource("a"))
        {
            Console.Write("使用中 ");
        }

        await using var b = new AsyncResource("b");
        Out.Line(sum);
    }

    public static async Task Closures()
    {
        int captured = 0;
        Func<int, Task<int>> work = async x =>
        {
            await Task.Yield();
            Interlocked.Add(ref captured, x);
            return x * 2;
        };
        int[] results = await Task.WhenAll(Enumerable.Range(1, 5).Select(work));
        Func<Task> nothing = async () => await Task.Delay(1);
        await nothing();
        await Task.Run(async () =>
        {
            await Task.Delay(1);
            captured += 100;
        });
        Out.Line(captured, results);
        var completion = new TaskCompletionSource<string>();
        Task<string> waiting = Wait();
        completion.SetResult("完了");
        Out.Line(await waiting);

        async Task<string> Wait() => (await completion.Task) + "!";
    }

    private static readonly AsyncLocal<int> s_local = new();

    public static async Task ExecutionContextFlow()
    {
        s_local.Value = 1;
        await Change();
        Out.Line(s_local.Value);
        if (s_local.Value == 1)
        {
            s_local.Value = 5;
        }

        await Task.Delay(1);
        Out.Line(s_local.Value);

        static async Task Change()
        {
            s_local.Value = 2;
            await Task.Delay(1);
            Console.Write($"{s_local.Value} ");
        }
    }

    /// <summary>catch や、await を含む finally の本体が、いきなり別の try で始まる。</summary>
    public static async Task HandlersStartingWithTry()
    {
        for (int i = 0; i < 6; i++)
        {
            string log = "";
            try
            {
                log = await Nest(i, x => log += x);
            }
            catch (Exception e)
            {
                log += $" !{e.Message}";
            }

            Out.Line(i, log);
        }

        static async Task<string> Nest(int n, Action<string> write)
        {
            try
            {
                write("1");
                if (n % 3 == 0)
                {
                    throw new InvalidOperationException("a");
                }

                return $"r{n}";
            }
            catch (InvalidOperationException e)
            {
                try
                {
                    await Task.Yield();
                    write(e.Message);
                    if (n == 3)
                    {
                        throw new ArgumentException("b");
                    }
                }
                finally
                {
                    write("2");
                }
            }
            finally
            {
                try
                {
                    await Task.Yield();
                    if (n == 4)
                    {
                        throw new TimeoutException("c");
                    }

                    write("3");
                }
                finally
                {
                    try
                    {
                        write("4");
                    }
                    finally
                    {
                        await Task.Yield();
                        write("5");
                    }
                }
            }

            return "end";
        }
    }

    public static async Task Loops()
    {
        long sum = 0;
        for (int i = 0; i < 3000; i++)
        {
            sum += i % 100 == 0 ? await Delayed(i, 0) : i;
        }

        int primes = 0;
        for (int i = 2; i < 3000; i++)
        {
            bool isPrime = true;
            for (int j = 2; j * j <= i; j++)
            {
                if (i % j == 0)
                {
                    isPrime = false;
                    break;
                }
            }

            if (isPrime)
            {
                primes++;
            }

            if (i % 1000 == 0)
            {
                await Task.Yield();
            }
        }

        Out.Line(sum, primes);
    }

    public static async Task CustomAwaitable()
    {
        await 5;
        string s = await "拡張";
        Out.Line(s);
    }

    private static TaskAwaiter GetAwaiter(this int milliseconds) => Task.Delay(milliseconds).GetAwaiter();

    private static TaskAwaiter<string> GetAwaiter(this string text) => Task.FromResult(text + "メソッド").GetAwaiter();

    [AsyncMethodBuilder(typeof(WrappedBuilder<>))]
    private readonly struct Wrapped<T>(Task<T> task)
    {
        public TaskAwaiter<T> GetAwaiter() => task.GetAwaiter();
    }

    private struct WrappedBuilder<T>
    {
        private AsyncTaskMethodBuilder<T> _inner;

        public static WrappedBuilder<T> Create() => new() { _inner = AsyncTaskMethodBuilder<T>.Create() };

        public Wrapped<T> Task => new(_inner.Task);

        public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => _inner.Start(ref stateMachine);

        public void SetStateMachine(IAsyncStateMachine stateMachine) => _inner.SetStateMachine(stateMachine);

        public void SetResult(T result) => _inner.SetResult(result);

        public void SetException(Exception exception) => _inner.SetException(exception);

        public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
            => _inner.AwaitOnCompleted(ref awaiter, ref stateMachine);

        public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
            where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
            => _inner.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
    }

    /// <summary>列挙を始めるときに渡されたトークンを、ローカル関数の非同期イテレーターで受け取る。</summary>
    public static async Task EnumeratorTokens()
    {
        using var source = new CancellationTokenSource();
        List<int> values = [];
        try
        {
            await foreach (int value in Count().WithCancellation(source.Token))
            {
                values.Add(value);
                if (value == 2)
                {
                    source.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            values.Add(-1);
        }

        Out.Line(values);

        static async IAsyncEnumerable<int> Count([EnumeratorCancellation] CancellationToken token = default)
        {
            for (int i = 0; i < 5; i++)
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                yield return i;
            }
        }
    }

    /// <summary>中断するときに、もう使わない変数だけを手放すこと。使うものまで手放すと、再開した後の結果が変わる。</summary>
    public static async Task VariablesAcrossSuspension()
    {
        string log = "";
        for (int i = 0; i < 3; i++)
        {
            string before = $"前{i}";
            List<string> items = [before, await Text("a")];
            try
            {
                items.Add(await Text("b"));
                if (i == 1)
                {
                    continue;
                }

                items.Add(i == 2 ? throw new InvalidOperationException(before) : await Text("c"));
            }
            catch (InvalidOperationException e)
            {
                // 捕まえた例外は、catch の先頭に戻ってくる間も使う
                while (log.Length < 40)
                {
                    log += e.Message + await Text("d");
                }

                items.Add(e.Message);
            }
            finally
            {
                string inner = await Text("e");
                log += string.Join(',', items) + inner;
                await Task.Yield();
                log += inner + before;
            }

            log += before + items.Count;
        }

        object? value = await Text("値");
        string? text = null;
        text ??= await Text("初");
        text += await Text("終");
        Func<string> read = () => text;
        await Task.Yield();
        text = value is string { Length: > 0 } matched && await Text(matched) is { } other ? matched + other + read() : "なし";
        Out.Line(log, read(), await Nested(text));

        static async Task<string> Text(string text)
        {
            await Task.Yield();
            return text;
        }

        async Task<string> Nested(string outer)
        {
            await using var scope = new Scope(outer);
            await Task.Yield();
            (string first, string second) = (await Text("x"), scope.Name);
            return first + second + log.Length + await Text(second);
        }
    }

    private sealed class Scope(string name) : IAsyncDisposable
    {
        public string Name => name;

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Out.Line("片付け", name);
        }
    }

    /// <summary>待っている間に、もう使わないオブジェクトが回収されること。</summary>
    public static async Task CollectionWhileSuspended()
    {
        Out.Line(await FromInitializer(), await FromScope(), await FromLoop(), FromIterator());

        static async Task<bool> FromInitializer()
        {
            WeakReference weak = Track(new Holder { Value = new object() });
            return await IsCollected(weak);
        }

        static async Task<bool> FromScope()
        {
            WeakReference weak;
            {
                object value = new();
                await Task.Yield();
                weak = new WeakReference(value);
            }

            return await IsCollected(weak);
        }

        static async Task<bool> FromLoop()
        {
            bool result = true;
            for (int i = 0; i < 2; i++)
            {
                WeakReference weak = Track(new Holder { Value = new object() });
                result &= await IsCollected(weak);
            }

            return result;
        }

        static bool FromIterator()
        {
            using IEnumerator<WeakReference> items = Items().GetEnumerator();
            items.MoveNext();
            for (int i = 0; i < 10 && items.Current.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return !items.Current.IsAlive;
        }

        static IEnumerable<WeakReference> Items()
        {
            yield return Track(new Holder { Value = new object() });
            yield return new WeakReference(null);
        }

        static async Task<bool> IsCollected(WeakReference weak)
        {
            for (int i = 0; i < 10 && weak.IsAlive; i++)
            {
                await Task.Delay(1);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return !weak.IsAlive;
        }

        static WeakReference Track(Holder holder) => new(holder.Value);
    }

    private sealed class Holder
    {
        public object? Value { get; init; }
    }

    public static async Task CustomTaskTypes()
    {
        Out.Line(await Compute(3), await Compute(0));
        try
        {
            await Compute(-1);
        }
        catch (ArgumentException e)
        {
            Out.Line(e.Message);
        }

        static async Wrapped<string> Compute(int value)
        {
            if (value > 0)
            {
                await Task.Delay(1);
            }

            return value < 0 ? throw new ArgumentException("負の数") : $"値 {value}";
        }
    }
}
