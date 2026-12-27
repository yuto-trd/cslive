using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;

namespace Corpus;

[Corpus]
public static class Functions
{
    public static void Lambdas()
    {
        List<Func<int>> functions = [];
        for (int i = 0; i < 3; i++)
        {
            int copy = i;
            functions.Add(() => copy * 10 + i);
        }

        foreach (int x in new[] { 7, 8 })
        {
            functions.Add(() => x);
        }

        int n = 0;
        while (n < 2)
        {
            int m = n++;
            functions.Add(() => m++ + n);
        }

        Out.Line(functions.Select(f => f()), functions.Select(f => f()));
        int counter = 0;
        Action increment = () => counter++;
        increment();
        increment += () => counter += 10;
        increment();
        Func<int, Func<int, int>> add = a => b => a + b + counter;
        Out.Line(counter, add(1)(2));
        Func<int, int, int, int, int, int> five = (a, b, c, d, e) => a + b * c - d + e;
        Func<int> none = static () => 5;
        Out.Line(five(1, 2, 3, 4, 5), none(), ReferenceEquals(GetStatic(), GetStatic()));
        Comparison<string> byLength = (a, b) => a.Length - b.Length;
        List<string> words = ["ccc", "a", "bb"];
        words.Sort(byLength);
        Out.Line(words);
        var typed = (string s, int k) => s + k;
        Out.Line(typed("x", 1));

        static Func<int> GetStatic() => () => 1;
    }

    public static void LocalFunctions()
    {
        int total = 0;
        Add(5);
        Add(6);
        Out.Line(total, Factorial(10), IsEven(7), Outer(3));
        Func<int, long> f = Factorial;
        Out.Line(f(5), Apply(Square, 4));
        for (int i = 0; i < 2; i++)
        {
            int captured = i;
            Console.Write(Local() + " ");
            captured += 5;
            Console.Write(Local() + " ");

            int Local() => captured * 2 + total;
        }

        Console.WriteLine();
        Out.Line(TryHalf(8, out int half), half, TryHalf(7, out half), half);

        void Add(int x) => total += x;

        static long Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

        static bool IsEven(int n) => n == 0 || IsOdd(n - 1);

        static bool IsOdd(int n) => n != 0 && IsEven(n - 1);

        static int Square(int x) => x * x;

        static int Apply(Func<int, int> g, int x) => g(g(x));

        int Outer(int x)
        {
            return Inner(x) + 1;

            int Inner(int y) => y * total;
        }

        static bool TryHalf(int x, out int result)
        {
            result = x / 2;
            return x % 2 == 0;
        }
    }

    private static int Optional(int a, int b = 2, string c = "c", params int[] rest) => a + b * 10 + c.Length * 100 + rest.Sum() * 1000;

    private static string Order(string a, string b, string c) => a + b + c;

    private static string Note(string value)
    {
        Console.Write($"<{value}>");
        return value;
    }

    public static void Arguments()
    {
        Out.Line(Optional(1), Optional(1, 3), Optional(1, c: "長い"), Optional(1, 2, "x", 1, 2, 3), Optional(b: 5, a: 1));
        Out.Line(Order(c: Note("1"), a: Note("2"), b: Note("3")));
        int x = 1;
        ref int alias = ref x;
        alias = 5;
        int y = 2;
        Swap(ref x, ref y);
        int[] array = [10, 20];
        Swap(ref array[0], ref array[1]);
        Out.Line(x, y, array);
        Read(in x);
        Out.Line(int.TryParse("12", out int parsed), parsed, int.TryParse("z", out _), Caller());
        string s = string.Join(",", "a", 1, 2.5);
        Out.Line(s, string.Format("{0}-{1:X2}-{2}", 1, 255, null), string.Concat("a", "b", "c", "d", "e"), Path.Combine("a", "b", "c", "d", "e"));

        static void Swap<T>(ref T a, ref T b) => (a, b) = (b, a);

        static void Read(in int value) => Console.Write($"in:{value} ");

        static string Caller([CallerMemberName] string member = "", [CallerLineNumber] int line = 0) => $"{member} {line > 0}";
    }

    public static void InterlockedAndRefs()
    {
        var shared = new Shared();
        Parallel.For(0, 1000, _ =>
        {
            Interlocked.Increment(ref shared.Count);
            Interlocked.Add(ref shared.Total, 2);
        });
        int local = 0;
        Parallel.For(0, 1000, _ => Interlocked.Increment(ref local));
        int[] cells = new int[2];
        Parallel.For(0, 1000, i => Interlocked.Increment(ref cells[i % 2]));
        Out.Line(shared.Count, shared.Total, local, cells, Interlocked.CompareExchange(ref shared.Count, 5, 1000), shared.Count, Volatile.Read(ref shared.Count));
        string? text = null;
        Interlocked.CompareExchange(ref text, "設定", null);
        Array.Resize(ref cells, 5);
        Out.Line(text, cells.Length);
    }

    private sealed class Shared
    {
        public int Count;
        public long Total;
    }

    public static void Strings()
    {
        int n = 42;
        double d = 3.14159;
        string s = "文字";
        object? empty = null;
        Out.Line($"{n}", $"{n:D5}|{n,6}|{n,-6}|{d:F2}|{d,8:F1}|{s}|{empty}|{{}}", $"{(n > 5 ? "大" : "小")}", $"{s + n}{'c'}{true}");
        Out.Line("a" + n + d + s + empty + 'c', s + s, n + "a", 'a' + "b", 1 + 2 + "x" + 1 + 2);
        const string Constant = "定数";
        Out.Line($"{Constant}です", Constant + "と" + Constant, """
            生の
              文字列
            """, @"a\b", $$"""{{n}} {n}""");
        FormattableString format = $"値 {n} と {d:F1}";
        Out.Line(format.Format, format.ArgumentCount, format.ToString(CultureInfo.InvariantCulture), FormattableString.Invariant($"{d:F3}"));
        var builder = new StringBuilder();
        builder.Append(1).Append('a').Append("b").Append($"{n}-{d:F1}").AppendLine().AppendFormat("{0}", s);
        builder[0] = '9';
        Out.Line(builder.ToString(), builder.Length, builder[^1]);
        Out.Line("abc".Contains('b'), "a,b,c".Split(','), "a-b_c".Split('-', '_'), " x ".Trim(), "abc".IndexOf("c"), "Abc".ToLowerInvariant(), "abc"[1], "x".PadLeft(3, '*'));
        Out.Line(string.IsNullOrEmpty(s), string.Join('-', [1, 2, 3]), "abc" == "ab" + "c", "a".CompareTo("b"), "abc".Equals("ABC", StringComparison.OrdinalIgnoreCase));
        Out.Line("hello world".AsSpan(6).ToString(), int.Parse("12345".AsSpan(1, 3)), "a b".Replace(" ", ""), new string('z', 3), string.Create(CultureInfo.InvariantCulture, $"{d:F1}"));
        char c = 'あ';
        Out.Line(char.IsLetter(c), (int)c, char.ToUpperInvariant('q'), c.ToString() + c);
    }

    public static void Linq()
    {
        int[] numbers = [5, 3, 8, 1, 9, 2];
        IEnumerable<int> query = from x in numbers where x > 2 let y = x * 2 orderby y descending select y + 1;
        Out.Line(query, numbers.Where(x => x % 2 == 1).Select(x => x * x).ToArray(), numbers.OrderBy(x => x).First(), numbers.Aggregate((a, b) => a * 2 + b));
        var people = new[] { new { Name = "a", Age = 3 }, new { Name = "b", Age = 5 }, new { Name = "c", Age = 3 } };
        foreach (var group in people.GroupBy(p => p.Age).OrderBy(g => g.Key))
        {
            Console.Write($"{group.Key}:{string.Join("", group.Select(p => p.Name))} ");
        }

        var joined = from p in people join q in people on p.Age equals q.Age where p.Name != q.Name select new { p.Name, Other = q.Name };
        Out.Line(joined, people.ToDictionary(p => p.Name, p => p.Age)["b"], people.MaxBy(p => p.Age)!.Name, people.Any(p => p.Age > 4), people.Sum(p => p.Age));
        var cross = from a in Enumerable.Range(1, 3) from b in Enumerable.Range(a, 2) select (a, b);
        Out.Line(cross, Enumerable.Range(0, 5).Zip("abc").Select(t => $"{t.First}{t.Second}"), numbers.Chunk(4).Select(x => x.Length), numbers.Skip(1).Take(2));
    }

    public static void Iterators()
    {
        Out.Line(Fibonacci().TakeWhile(x => x < 100), Countdown(3), new Tree(1, new Tree(2), new Tree(3, new Tree(4))).Walk());
        using IEnumerator<int> e = Countdown(2).GetEnumerator();
        e.MoveNext();
        Out.Line(e.Current, e.MoveNext(), e.Current, e.MoveNext(), e.MoveNext());
        IEnumerable<int> lazy = Lazy();
        Console.Write("まだ ");
        Out.Line(lazy.Take(1), lazy.Count());
        Out.Line(Enumerate(["a", "b"]), Empty().Any());
        int sum = 0;
        foreach (int x in Fibonacci())
        {
            if (x > 100000)
            {
                break;
            }

            sum += x;
        }

        Out.Line(sum);

        static IEnumerable<int> Fibonacci()
        {
            (int a, int b) = (0, 1);
            while (true)
            {
                yield return a;
                (a, b) = (b, a + b);
            }
        }

        static IEnumerable<int> Countdown(int n)
        {
            try
            {
                while (n > 0)
                {
                    yield return n--;
                }

                yield return 100;
            }
            finally
            {
                Console.Write("後始末 ");
            }
        }

        static IEnumerable<int> Lazy()
        {
            Console.Write("開始 ");
            yield return 1;
            Console.Write("途中 ");
            yield return 2;
        }

        static System.Collections.IEnumerable Enumerate(string[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                yield return i;
                yield return items[i];
            }
        }

        static IEnumerable<int> Empty()
        {
            yield break;
        }
    }

    private sealed class Tree(int value, params Tree[] children)
    {
        public IEnumerable<int> Walk()
        {
            yield return value;
            foreach (Tree child in children)
            {
                foreach (int x in child.Walk())
                {
                    yield return x;
                }
            }
        }
    }

    public static void Delegates()
    {
        Func<string, int> parse = int.Parse;
        Func<object, string> toText = Convert.ToString!;
        Action<string> write = Console.Write;
        write("書く ");
        Func<int, bool> contains = new List<int> { 1, 2 }.Contains;
        Func<IEnumerable<int>, int> sum = Enumerable.Sum;
        Out.Line(parse("5"), toText(1.5), contains(2), contains(3), sum([1, 2, 3]));
        Func<int> a = () => 1, b = () => 2;
        Func<int> both = a + b;
        Out.Line(both(), both.GetInvocationList().Length, (both - b)!(), (a - a) is null, a == b, both == a + b);
        Custom custom = Handle;
        string text = "元";
        Out.Line(custom(3, out string message, in text), message);
        Predicate<int> even = x => x % 2 == 0;
        Out.Line(Array.FindAll([1, 2, 3, 4], even), even.Method.ReturnType.Name, even.Invoke(4));
        int? length = null;
        Func<string>? missing = null;
        Out.Line(missing?.Invoke(), length?.ToString());

        static int Handle(int x, out string message, in string text)
        {
            message = $"{text}{x}";
            return x * 2;
        }
    }

    private delegate int Custom(int x, out string message, in string text);

    private static int[] s_array = [];
    private static string s_text = "";

    /// <summary>参照渡しの引数の後ろに、複数の文に展開される引数があっても、元の場所に書き込む。</summary>
    public static void ReferencesBeforeStatements()
    {
        List<int> items = [1, 2, 3];
        Volatile.Write(ref s_array, [.. items]);
        int[] previous = Interlocked.Exchange(ref s_array, [.. items, 4]);
        Out.Line(previous, s_array);

        string[] texts = ["a", "b", "c"];
        int index = 0;
        Replace(ref texts[index++], [.. items.Select(x => x + index)]);
        Replace(value: [index, .. items], target: ref texts[index]);
        Replace(ref s_text, items.Count > 2 ? new[] { 7 } : new[] { 8 });
        string local = "";
        Replace(ref local, [.. items]);
        Out.Line(texts, index, s_text, local);

        ReplaceLater(items).Wait();
        Out.Line(s_text, s_array, Read(in s_text, [.. items]));

        static void Replace<T>(ref string target, T[] value) => target = $"{target}:{string.Join(',', value)}";

        static int Read(in string target, int[] value) => target.Length + value.Length;

        static async Task ReplaceLater(List<int> source)
        {
            Replace(ref s_text, await Task.FromResult(new[] { 9 }));
            Interlocked.Exchange(ref s_array, [.. source, await Task.FromResult(5)]);
        }
    }

    /// <summary>参照で受け取った変数を書き換えてから失敗しても、書き換えた結果は残る。</summary>
    public static void WritesBeforeFailure()
    {
        int viaRef = 1, viaOut = 1, untouched = 1, viaDelegate = 1, viaConstructor = 1, viaLocalFunction = 1, late = 1;
        string viaFinally = "前";
        Update update = (ref int x) => { x += 4; throw new InvalidOperationException(); };
        Attempt(() => { });
        try
        {
            AddThenFail(ref viaRef, 1);
        }
        catch (InvalidOperationException)
        {
            viaRef *= 10;
        }

        try
        {
            SetThenFail(out viaOut, fails: true);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            FailAtOnce(out untouched);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            update(ref viaDelegate);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            _ = new Failing(ref viaConstructor);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            SetLocally(out viaLocalFunction);
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            try
            {
                Replace(ref viaFinally);
            }
            finally
            {
                viaFinally += "後";
            }
        }
        catch (InvalidOperationException)
        {
        }

        for (int i = 0; i < 3; i++)
        {
            try
            {
                AddThenFail(ref late, i);
            }
            catch (InvalidOperationException) when (i > 0)
            {
                late += 100;
            }
            catch (InvalidOperationException)
            {
            }
        }

        Out.Line(viaRef, viaOut, untouched, viaDelegate, viaConstructor, viaLocalFunction, viaFinally, late);

        var counter = new Counter();
        for (int i = 0; i < 3; i++)
        {
            try
            {
                counter.Step(fails: i != 1);
            }
            catch (InvalidOperationException)
            {
                counter.Failures++;
            }
        }

        Counter[] counters = [new Counter()];
        Attempt(() => counters[0].Step(fails: true));
        Attempt(() => SetThenFail(out s_number, fails: true));
        Attempt(() => counters[0].StepBy(1, 2, 3, 4, 5, 6, 7, 8, fails: true));
        Out.Line(counter.Count, counter.Failures, counters[0].Count, counters[0].StepBy(1, 1, 1, 1, 1, 1, 1, 1, fails: false), s_number, SetThenFail(out int normal, fails: false), normal);

        static void SetLocally(out int x)
        {
            x = 6;
            Attempt(() => { });
            throw new InvalidOperationException();
        }

        static void Attempt(Action action)
        {
            try
            {
                action();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private delegate void Update(ref int x);

    private static int s_number;

    private static void AddThenFail(ref int x, int amount)
    {
        x += amount;
        throw new InvalidOperationException();
    }

    private static bool SetThenFail(out int x, bool fails)
    {
        x = 5;
        return fails ? throw new InvalidOperationException() : true;
    }

    private static void FailAtOnce(out int x) => throw new InvalidOperationException();

    private static void Replace(ref string text)
    {
        text = "中";
        throw new InvalidOperationException();
    }

    private sealed class Failing
    {
        public Failing(ref int x)
        {
            x = 7;
            throw new InvalidOperationException();
        }
    }

    private struct Counter
    {
        public int Count;
        public int Failures;

        public void Step(bool fails)
        {
            Count++;
            if (fails)
            {
                throw new InvalidOperationException();
            }
        }

        public int StepBy(int a, int b, int c, int d, int e, int f, int g, int h, bool fails)
        {
            Count += a + b + c + d + e + f + g + h;
            return fails ? throw new InvalidOperationException() : Count;
        }
    }

    /// <summary>コレクション式は、配列版と Span 版のオーバーロードがあっても、コンパイラが選んだほうを呼ぶ。</summary>
    public static void SpanOverloads()
    {
        var overloads = new Overloads<string>();
        Out.Line(overloads.Add(["a", "b"]), overloads.Add(new[] { "a" }), overloads.Params("a", "b"), overloads.Params(["a", "b"]), string.Join(',', "a", "b", "c"));
    }

    /// <summary>object に入れられない Span を、ラムダやローカル関数が返す。</summary>
    public static async Task SpanResults()
    {
        byte[] bytes = [1, 2, 3, 4];
        await Task.Yield();
        byte[] middle = GetMiddle(bytes).ToArray();
        Func<byte[], bool> isMiddle = x => GetMiddle(x).SequenceEqual(middle);
        SpanFunction last = x => x.AsSpan(x.Length - 1);
        Out.Line(middle.Length, middle[0], isMiddle(bytes), isMiddle([5, 6, 7, 8]), last(bytes)[0], GetMiddle(bytes)[1]);

        static Span<byte> GetMiddle(byte[] x) => x.AsSpan().Slice(1, 2);
    }

    private delegate Span<byte> SpanFunction(byte[] bytes);

    /// <summary>空の配列や一覧は共有のものになり、何度評価しても同じオブジェクトになる。</summary>
    public static void EmptyCollections()
    {
        Out.Line(
            ReferenceEquals(GetArray(), GetArray()), ReferenceEquals(GetList(), GetList()), ReferenceEquals(GetSequence(), Array.Empty<string>()),
            ReferenceEquals(GetArguments<int>(), GetArguments<int>()), ReferenceEquals(new int[0], Array.Empty<int>()), GetList().Count);

        static int[] GetArray() => [];
        static IReadOnlyList<int> GetList() => [];
        static IEnumerable<string> GetSequence() => [];
    }

    private static T[] GetArguments<T>(params T[] items) => items;

    private class Overloads<T>
    {
        public virtual string Add(ReadOnlySpan<T> items) => $"span {items.Length}";

        public virtual string Add(T[] items) => $"array {items.Length}";

        public string Params(params ReadOnlySpan<T> items) => $"span {items.Length}";

        public string Params(params T[] items) => $"array {items.Length}";
    }

    public static void ExpressionTrees()
    {
        int offset = 3;
        Expression<Func<int, int>> expression = x => x * 2 + offset;
        Out.Line(expression.Compile()(5), expression.Body.NodeType.ToString());
    }

    [Conditional("NEVER_DEFINED")]
    private static void Skipped(object value) => Console.WriteLine("来ない");

    [Conditional("DEBUG")]
    private static void Debugging(string value) => Console.Write(value);

    public static void Conditionals()
    {
        int calls = 0;
        Skipped(calls++);
        Debugging("デバッグ ");
        Out.Line(calls);
    }
}
