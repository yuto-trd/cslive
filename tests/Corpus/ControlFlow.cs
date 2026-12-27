namespace Corpus;

[Corpus]
public static class ControlFlow
{
    public static void Loops()
    {
        int sum = 0;
        for (int i = 0; i < 10; i++)
        {
            if (i == 3)
            {
                continue;
            }

            if (i == 8)
            {
                break;
            }

            sum += i;
        }

        int n = 0;
        while (n < 100)
        {
            n += 7;
        }

        do
        {
            n -= 10;
        }
        while (n > 50);

        for (int i = 0, j = 10; i < j; i++, j--)
        {
            sum += i * j;
        }

        for (; ; )
        {
            if (++sum % 11 == 0)
            {
                break;
            }
        }

        Out.Line(sum, n);
        int count = 0;
        for (int i = 0; i < 30; i++)
        {
            for (int j = i; j < 30; j++)
            {
                if ((i + j) % 5 == 0)
                {
                    continue;
                }

                if (j - i > 20)
                {
                    goto next;
                }

                count++;
            }

        next:
            count += 1000;
        }

        Out.Line(count);
    }

    public static void ForEach()
    {
        int[] numbers = [3, 1, 4, 1, 5];
        int total = 0;
        foreach (int number in numbers)
        {
            total = (total * 10) + number;
        }

        foreach (object o in new object[] { 1, "a", null!, 2.5 })
        {
            Console.Write($"{o ?? "null"} ");
        }

        foreach (long x in numbers)
        {
            total += (int)x;
        }

        foreach (int v in (IEnumerable<int>)numbers)
        {
            total -= v;
        }

        foreach (char c in "日本語")
        {
            Console.Write((int)c + " ");
        }

        var list = new List<string> { "a", "b", "c" };
        foreach (string s in list)
        {
            Console.Write(s);
        }

        var map = new Dictionary<string, int> { ["x"] = 1, ["y"] = 2 };
        foreach ((string key, int value) in map)
        {
            Console.Write($" {key}={value}");
        }

        foreach (KeyValuePair<string, int> pair in map)
        {
            Console.Write($" {pair.Key}:{pair.Value}");
        }

        int[,] grid = { { 1, 2 }, { 3, 4 } };
        foreach (int cell in grid)
        {
            Console.Write($" {cell}");
        }

        foreach (string item in new System.Collections.ArrayList { "p", "q" })
        {
            Console.Write(item);
        }

        Console.WriteLine();
        Out.Line(total);
        try
        {
            foreach (string s in list)
            {
                list.Add(s);
            }
        }
        catch (InvalidOperationException e)
        {
            Out.Line(e.Message);
        }

        try
        {
            foreach (int x in (int[])null!)
            {
            }
        }
        catch (NullReferenceException)
        {
            Out.Line("null の配列");
        }
    }

    public static void Switches()
    {
        for (int i = -1; i < 7; i++)
        {
            switch (i)
            {
                case 0:
                    Console.Write("零 ");
                    break;
                case 1:
                case 2:
                    Console.Write("一か二 ");
                    break;
                case 3:
                    Console.Write("三から");
                    goto case 1;
                case 4:
                    goto default;
                case 5 when i % 2 == 1:
                    Console.Write("奇数の五 ");
                    break;
                default:
                    Console.Write($"他({i}) ");
                    break;
            }
        }

        foreach (string? s in new[] { "a", "b", null, "長い文字列" })
        {
            switch (s)
            {
                case "a":
                    Console.Write("A ");
                    continue;
                case null:
                    Console.Write("null ");
                    continue;
                case { Length: > 3 }:
                    Console.Write("長い ");
                    continue;
            }

            Console.Write($"[{s}] ");
        }

        Console.WriteLine();
        foreach (object? o in new object?[] { 1, 2L, "x", 'c', null, 3.5, new[] { 1 }, DayOfWeek.Monday })
        {
            switch (o)
            {
                case int n when n > 0:
                    Console.Write($"int {n}; ");
                    break;
                case long or double:
                    Console.Write($"数 {o}; ");
                    break;
                case string { Length: 1 } t:
                    Console.Write($"1 文字 {t}; ");
                    break;
                case DayOfWeek.Monday:
                    Console.Write("月曜; ");
                    break;
                case null:
                    Console.Write("null; ");
                    break;
                default:
                    Console.Write(o.GetType().Name + "; ");
                    break;
            }
        }

        Console.WriteLine();
    }

    public static void Exceptions()
    {
        Out.Line(Nested(0), Nested(1), Nested(2), Nested(3), Nested(4));
        Out.Line(ReturnFromFinally(true), ReturnFromFinally(false));
        for (int i = 0; i < 4; i++)
        {
            try
            {
                if (i == 1)
                {
                    continue;
                }

                if (i == 3)
                {
                    break;
                }

                Console.Write($"本体{i} ");
            }
            finally
            {
                Console.Write($"後始末{i} ");
            }
        }

        Console.WriteLine();
        try
        {
            try
            {
                throw new ArgumentException("内側");
            }
            catch (ArgumentException e)
            {
                throw new InvalidOperationException("外側", e);
            }
            finally
            {
                Console.Write("finally ");
            }
        }
        catch (Exception e) when (e.InnerException is ArgumentException { Message: var message })
        {
            Out.Line(e.Message, message);
        }

        try
        {
            try
            {
                throw new FormatException("投げ直し");
            }
            catch
            {
                Console.Write("一度目 ");
                throw;
            }
        }
        catch (FormatException e)
        {
            Out.Line(e.Message);
        }

        static string Nested(int kind)
        {
            string log = "";
            try
            {
                try
                {
                    log += "a";
                    if (kind == 1)
                    {
                        throw new InvalidOperationException("1");
                    }

                    if (kind == 2)
                    {
                        throw new ArgumentNullException("2");
                    }

                    if (kind == 3)
                    {
                        return log + "早期";
                    }

                    if (kind == 4)
                    {
                        object o = null!;
                        log += o.ToString();
                    }
                }
                catch (InvalidOperationException e) when (Check(ref log, e.Message == "x"))
                {
                    log += "来ない";
                }
                catch (InvalidOperationException)
                {
                    log += "b";
                }
                finally
                {
                    log += "c";
                }

                log += "d";
            }
            catch (ArgumentException e)
            {
                log += "e" + e.GetType().Name;
            }
            catch (NullReferenceException)
            {
                log += "N";
            }

            return log;
        }

        static bool Check(ref string log, bool result)
        {
            log += "f";
            return result;
        }

        static int ReturnFromFinally(bool flag)
        {
            int x = 1;
            try
            {
                if (flag)
                {
                    return x;
                }

                x = 2;
            }
            finally
            {
                x = 3;
            }

            return x;
        }
    }

    public static void FilterOrder()
    {
        try
        {
            try
            {
                throw new InvalidOperationException("x");
            }
            finally
            {
                Console.Write("内側の finally ");
            }
        }
        catch (Exception e) when (Log("フィルター ") && e.Message == "x")
        {
            Console.WriteLine("catch");
        }

        try
        {
            throw new InvalidOperationException("y");
        }
        catch (Exception) when (Throws())
        {
            Console.WriteLine("来ない");
        }
        catch (Exception e)
        {
            Out.Line(e.Message);
        }

        static bool Log(string text)
        {
            Console.Write(text);
            return true;
        }

        static bool Throws() => throw new Exception("フィルターの中の例外");
    }

    private sealed class Resource(string name) : IDisposable
    {
        public void Dispose() => Console.Write($"~{name} ");
    }

    private struct StructResource(int id) : IDisposable
    {
        public int Id = id;

        public void Dispose() => Console.Write($"~s{Id} ");
    }

    public static void Usings()
    {
        using (var a = new Resource("a"))
        using (new Resource("b"))
        {
            Console.Write("中 ");
        }

        using var c = new Resource("c");
        using Resource? n = null;
        using var s = new StructResource(3);
        try
        {
            using var d = new Resource("d");
            throw new Exception();
        }
        catch
        {
            Console.Write("catch ");
        }

        foreach (int i in Range(3))
        {
            using var e = new Resource($"e{i}");
            if (i == 1)
            {
                break;
            }
        }

        Console.WriteLine("終わり");
    }

    private static IEnumerable<int> Range(int n)
    {
        try
        {
            for (int i = 0; i < n; i++)
            {
                yield return i;
            }
        }
        finally
        {
            Console.Write("列挙の後始末 ");
        }
    }

    public static void Locks()
    {
        object gate = new();
        int count = 0;
        Parallel.For(0, 200, _ =>
        {
            lock (gate)
            {
                count++;
            }
        });
        lock (gate)
        {
            Out.Line(count, Monitor.IsEntered(gate));
        }

        Out.Line(Monitor.IsEntered(gate));

        // 同じ場所のロックを何度も取る
        for (int i = 0; i < 3; i++)
        {
            try
            {
                lock (gate)
                {
                    count++;
                    if (i == 1)
                    {
                        continue;
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    count += 10;
                }
            }
        }

        LockAcrossAwaits(gate).Wait();
        Out.Line(count, Monitor.IsEntered(gate));

        async Task LockAcrossAwaits(object target)
        {
            while (true)
            {
                lock (target)
                {
                    if (++count > 240)
                    {
                        break;
                    }
                }

                await Task.Yield();
            }
        }
    }

#if NET9_0_OR_GREATER
    public static void LockObjects()
    {
        var gate = new Lock();
        int count = 0;
        Parallel.For(0, 200, _ =>
        {
            lock (gate)
            {
                count++;
            }
        });
        lock (gate)
        {
            lock (gate)
            {
                Out.Line(count, gate.IsHeldByCurrentThread);
            }
        }

        Out.Line(gate.IsHeldByCurrentThread);
    }
#endif

    public static void Gotos()
    {
        int i = 0;
    again:
        i++;
        if (i < 5)
        {
            goto again;
        }

        Out.Line(i);
        while (true)
        {
            while (true)
            {
                if (i++ > 10)
                {
                    goto done;
                }
            }
        }

    done:
        Out.Line(i);
    }

    /// <summary>catch や finally の本体が、いきなり別の try で始まる。</summary>
    public static void HandlersStartingWithTry()
    {
        for (int i = 0; i < 6; i++)
        {
            Out.Line(i, Nest(i, x => x % 2 == 0 ? x : throw new InvalidOperationException($"m{x}")));
        }

        static string Nest(int n, Func<int, int> f)
        {
            string log = "";
            try
            {
                log += f(n);
            }
            catch (InvalidOperationException e) when (f(n + 1) > 3)
            {
                try
                {
                    log += $" c{f(n - 1)} {e.Message}";
                    f(n);
                }
                catch (Exception inner)
                {
                    try
                    {
                        log += $" i{inner.Message}";
                    }
                    finally
                    {
                        log += " f1";
                    }
                }
            }
            catch
            {
                foreach (char c in "ab")
                {
                    try
                    {
                        if (c == 'b')
                        {
                            break;
                        }

                        log += $" o{c}";
                    }
                    finally
                    {
                        log += " f2";
                    }
                }
            }
            finally
            {
                try
                {
                    try
                    {
                        log += " t";
                        f(n);
                    }
                    finally
                    {
                        log += " f3";
                    }
                }
                catch (Exception)
                {
                    log += " z";
                }
            }

            return log;
        }
    }

    /// <summary>ループの途中で JIT に切り替わっても、`try` を抜けるたびに `finally` が 1 度ずつ実行される。</summary>
    public static async Task LoopsWithFinally()
    {
        int count = 0, total = 0;
        for (int i = 0; i < 8; i++)
        {
            try
            {
                total += i;
                if (i == 5)
                {
                    continue;
                }

                try
                {
                    total += 100 / (i % 4);
                }
                catch (DivideByZeroException)
                {
                    total += 1000;
                }
            }
            finally
            {
                count++;
                Console.Write($"{i}:{total} ");
            }
        }

        Out.Line(count);
        int left = 8;
        while (left-- > 0)
        {
            using var item = new Counted(() => count++);
            foreach (int x in new[] { 1, 2 })
            {
                try
                {
                    total -= x;
                }
                finally
                {
                    count += 10;
                }
            }
        }

        Out.Line(count, total);
        for (int i = 0; i < 8; i++)
        {
            try
            {
                await Task.Yield();
                total += i;
            }
            finally
            {
                await Task.Yield();
                count += 100;
            }
        }

        Out.Line(count, total, string.Join(',', Numbers(8, () => count++)), count);

        static IEnumerable<int> Numbers(int limit, Action onFinally)
        {
            for (int i = 0; i < limit; i++)
            {
                try
                {
                    yield return i;
                }
                finally
                {
                    onFinally();
                }
            }
        }
    }

    private sealed class Counted(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public static void DeepRecursion()
    {
        Out.Line(Depth(10000), Mutual(5001, true));

        static int Depth(int n) => n == 0 ? 0 : 1 + Depth(n - 1);

        static bool Mutual(int n, bool even) => n == 0 ? even : Other(n - 1, !even);

        static bool Other(int n, bool even) => n == 0 ? even : Mutual(n - 1, !even);
    }
}
