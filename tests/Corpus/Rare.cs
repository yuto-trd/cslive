using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using static System.Math;
using Coordinates = (int X, int Y);

namespace Corpus;

[Corpus]
public static class Rare
{
    private interface ICounter
    {
        int Value { get; }

        void Increment();
    }

    private struct StructCounter : ICounter
    {
        public int Value { get; private set; }

        public void Increment() => Value++;
    }

    private sealed class ClassCounter : ICounter
    {
        public int Value { get; private set; }

        public void Increment() => Value += 10;
    }

    private static int CountTwice<T>(T counter) where T : ICounter
    {
        counter.Increment();
        counter.Increment();
        T copy = counter;
        copy.Increment();
        return counter.Value;
    }

    public static void StringLiterals()
    {
        // 組になっていないサロゲートは UTF-8 では表せない
        foreach (string text in (string[])["", "é漢字😀", "\uD800x", "x\uDC00", "\uDC00\uD800", "\0\uFFFF"])
        {
            Console.WriteLine(string.Join(' ', text.Select(x => ((int)x).ToString("X4"))));
        }
    }

    public static void ConstrainedCalls()
    {
        Out.Line(CountTwice(new StructCounter()), CountTwice(new ClassCounter()));
        var s = new StructCounter();
        s.Increment();
        ICounter boxed = s;
        boxed.Increment();
        boxed.Increment();
        ICounter same = boxed;
        same.Increment();
        Out.Line(s.Value, boxed.Value, same.Value);
        StructCounter[] array = new StructCounter[2];
        array[1].Increment();
        array[1].Increment();
        var list = new List<StructCounter> { new() };
        list[0].Increment();
        Out.Line(array[1].Value, list[0].Value);
    }

    private sealed class Countdown(int from)
    {
        public Enumerator GetEnumerator() => new(from);

        public struct Enumerator(int next)
        {
            private int _next = next + 1;

            public readonly int Current => _next;

            public bool MoveNext() => --_next > 0;
        }
    }

    private static IEnumerator<int> GetEnumerator(this int n)
    {
        for (int i = 0; i < n; i++)
        {
            yield return i * i;
        }
    }

    public static void PatternEnumerators()
    {
        foreach (int x in new Countdown(3))
        {
            Console.Write($"{x} ");
        }

        foreach (int x in 4)
        {
            Console.Write($"{x} ");
        }

        foreach (var (key, value) in new SortedDictionary<int, string> { [2] = "b", [1] = "a" })
        {
            Console.Write($"{key}{value} ");
        }

        Console.WriteLine();
    }

    private static readonly List<string> s_log = [];

    private static T Log<T>(string name, T value)
    {
        s_log.Add(name);
        return value;
    }

    private static string TakeLog()
    {
        string text = string.Join(",", s_log);
        s_log.Clear();
        return text;
    }

    private sealed class Tracker
    {
        private readonly int[] _values = new int[5];

        public Tracker? Next { get; set; }

        public int Property
        {
            get => Log("get", _values[0]);
            set => _values[0] = Log("set", value);
        }

        public int this[int index]
        {
            get => Log($"get[{index}]", _values[index]);
            set => _values[index] = Log($"set[{index}]", value);
        }

        public int Field;

        public Tracker Self(string name) => Log(name, this);
    }

    public static void EvaluationOrder()
    {
        var t = new Tracker();
        t.Self("a")[Log("i", 1)] = Log("v", 5);
        Out.Line(TakeLog());
        t.Self("a")[Log("i", 1)] += Log("v", 5);
        Out.Line(TakeLog(), t[1]);
        TakeLog();
        int old = t.Self("a")[Log("i", 1)]++;
        int next = ++t.Self("b").Property;
        Out.Line(TakeLog(), old, next);
        t.Self("a").Field += Log("v", 1) + t.Self("b").Field;
        int x = t.Self("c").Field = Log("w", 9);
        int y = t.Self("d").Property = Log("z", 8);
        Out.Line(TakeLog(), t.Field, x, y);
        int[] array = [1, 2, 3];
        int i = 0;
        array[i] = i++ + (i = 2) + array[i];
        Out.Line(array, i);
        Out.Line(Log("1", 1) + Log("2", 2) * Log("3", 3) - (Log("4", true) ? Log("5", 5) : Log("6", 6)), TakeLog());
        t.Next = null;
        Out.Line(t.Self("a").Next?[Log("i", 1)], t.Next?.Self("来ない").Property, TakeLog());
        t.Next = new Tracker();
        Out.Line(t.Next?[Log("i", 1)], t.Next?.Self("来る").Property, TakeLog());
        (t.Self("p")[Log("q", 0)], t.Self("r").Field) = (Log("s", 1), Log("t", 2));
        Out.Line(TakeLog());
        string text = Log("a", "x") + Log("b", 1) + $"{Log("c", 'y')}{Log("d", 2.5)}";
        Out.Line(text, TakeLog());
        var made = new Tracker { Property = Log("m", 1), Field = Log("n", 2), Next = { } };
        Out.Line(TakeLog(), made.Field);
    }

    public static void NestedClosures()
    {
        List<Action> actions = [];
        int outer = 1;
        for (int i = 0; i < 3; i++)
        {
            int middle = i * 10;
            if (i == 1)
            {
                continue;
            }

            for (int j = 0; j < 2; j++)
            {
                int inner = j;
                actions.Add(() =>
                {
                    int local = inner + middle + outer + i;
                    Action nested = () =>
                    {
                        outer++;
                        middle++;
                        inner += local;
                        Console.Write($"{local}/{inner}/{middle}/{outer} ");
                    };
                    nested();
                    nested();
                });
            }
        }

        actions.ForEach(a => a());
        Console.WriteLine();
        Func<int, int> factorial = null!;
        factorial = n => n <= 1 ? 1 : n * factorial(n - 1);
        Out.Line(factorial(6), Parameter(5)(), Parameter(6)());
        int total = 0;
        try
        {
            int captured = 5;
            Action throwing = () =>
            {
                captured++;
                total += captured;
                throw new InvalidOperationException(captured.ToString());
            };
            throwing();
        }
        catch (InvalidOperationException e) when (e.Message == "6" && ++total > 0)
        {
            Func<string> message = () => e.Message + total;
            Out.Line(message());
        }

        static Func<int> Parameter(int p)
        {
            p++;
            return () => p++ + p;
        }
    }

    private readonly struct Fraction(int numerator, int denominator)
    {
        public int N { get; } = numerator;

        public int D { get; } = denominator;

        public static Fraction operator +(Fraction a, Fraction b) => new((a.N * b.D) + (b.N * a.D), a.D * b.D);

        public static Fraction operator *(Fraction a, int b) => new(a.N * b, a.D);

        public static bool operator true(Fraction a) => a.N != 0;

        public static bool operator false(Fraction a) => a.N == 0;

        public static Fraction operator &(Fraction a, Fraction b) => new(a.N * b.N, a.D * b.D);

        public static Fraction operator |(Fraction a, Fraction b) => a.N != 0 ? a : b;

        public static bool operator !(Fraction a) => a.N == 0;

        public static bool operator <(Fraction a, Fraction b) => a.N * b.D < b.N * a.D;

        public static bool operator >(Fraction a, Fraction b) => b < a;

        public static implicit operator Fraction(int x) => new(x, 1);

        public static explicit operator double(Fraction f) => (double)f.N / f.D;

        public static explicit operator checked byte(Fraction f) => checked((byte)f.N);

        public static explicit operator byte(Fraction f) => unchecked((byte)f.N);

        public override string ToString() => $"{N}/{D}";
    }

    public static void UserDefinedOperators()
    {
        Fraction half = new(1, 2), third = new(1, 3), zero = 0;
        half += third;
        half *= 2;
        half += 1;
        Out.Line(half, half && third, zero && half, zero || third, !zero, half > third, half < 1, (double)third, (float)(double)third);
        if (half)
        {
            Out.Line("真", half ? 1 : 2, zero ? 1 : 2);
        }

        Fraction? some = third, none = null;
        Out.Line(some + half, none + half, some > zero, none > zero, (double?)some, (double?)none, (Fraction?)5, some * 2);
        int? maybe = 7;
        Fraction? converted = maybe;
        maybe = null;
        Fraction? empty = maybe;
        Out.Line(converted, empty, unchecked((byte)new Fraction(300, 1)));
        try
        {
            Out.Line(checked((byte)new Fraction(300, 1)));
        }
        catch (OverflowException)
        {
            Out.Line("桁あふれ");
        }
    }

    private class Base
    {
        public virtual Base Clone() => new();

        public virtual string this[int i] => $"base{i}";

        public string Name => GetType().Name;

        protected virtual int Protected { get; set; } = 1;

        public int Read() => Protected;
    }

    private sealed class Derived : Base
    {
        public override Derived Clone() => new();

        public override string this[int i] => "derived" + base[i];

        protected override int Protected
        {
            get => base.Protected + 100;
            set => base.Protected = value * 2;
        }

        public void Set(int value) => Protected = value;

        public Func<int, string> Indexer() => i => base[i];

        public Func<Base> BaseClone() => base.Clone;
    }

    public static void BaseAccess()
    {
        var d = new Derived();
        d.Set(5);
        Out.Line(d[3], d.Clone().Name, d.Read(), d.Indexer()(4), d.BaseClone()().Name);
    }

    private static class Failing
    {
        public static readonly int Value = Compute();

        private static int Compute() => throw new InvalidOperationException("静的初期化の失敗");
    }

    private static class Ordered
    {
        public static readonly string First = Log("first", "1");
        public static readonly string Second = Log("second", First + "2");
        public static int Third = Second.Length;

        static Ordered() => Log("cctor", 0);
    }

    public static void StaticInitialization()
    {
        try
        {
            Out.Line(Failing.Value);
        }
        catch (TypeInitializationException e)
        {
            Out.Line(e.InnerException!.Message);
        }

        Out.Line(Ordered.Third, Ordered.Second, s_log.Count is 0 or 3);
        TakeLog();
    }

    [AttributeUsage(AttributeTargets.All)]
    private sealed class NoteAttribute(string text) : Attribute
    {
        public string Text => text;

        public int Level { get; set; }
    }

    [Note("型", Level = 3)]
    private sealed class Annotated
    {
        [Note("メソッド")]
        public int Method([Note("引数")] int value = 5, params string[] rest) => value + rest.Length;

        [Note("プロパティ")]
        public string? Property { get; set; }
    }

    public static void Reflection()
    {
        Type type = typeof(Annotated);
        MethodInfo method = type.GetMethod("Method")!;
        ParameterInfo parameter = method.GetParameters()[0];
        Out.Line(
            type.GetCustomAttribute<NoteAttribute>()!.Level, method.GetCustomAttribute<NoteAttribute>()!.Text,
            parameter.GetCustomAttribute<NoteAttribute>()!.Text, parameter.DefaultValue, parameter.Name,
            method.Invoke(new Annotated(), [1, new[] { "a" }]), type.GetProperties().Select(x => x.Name), type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public).Length);
        var instance = Activator.CreateInstance<Annotated>();
        type.GetProperty("Property")!.SetValue(instance, "値");
        Func<int, string[], int> bound = method.CreateDelegate<Func<int, string[], int>>(instance);
        Out.Line(instance.Property, bound(3, []));
        try
        {
            typeof(Rare).GetMethod(nameof(Throwing), BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        }
        catch (TargetInvocationException e)
        {
            Out.Line(e.InnerException!.Message);
        }
    }

    private static void Throwing() => throw new NotSupportedException("リフレクション経由");

    public static void NativeFallbacks()
    {
        dynamic d = "動的";
        d += 1;
        Span<int> span = stackalloc int[3];
        span[1] = 5;
        ref int r = ref span[2];
        r = 7;
        int sum = 0;
        foreach (int x in span)
        {
            sum += x;
        }

        Out.Line((string)d, sum, ((object)d).GetType().Name);
        int[] numbers = [3, 1, 2];
        ref int largest = ref FindLargest(numbers);
        largest = 100;
        Out.Line(numbers, Average(1, 2, 3), Twice(4));

        static ref int FindLargest(int[] values)
        {
            int index = 0;
            for (int i = 1; i < values.Length; i++)
            {
                if (values[i] > values[index])
                {
                    index = i;
                }
            }

            return ref values[index];
        }

        static double Average(params ReadOnlySpan<int> values)
        {
            double total = 0;
            foreach (int value in values)
            {
                total += value;
            }

            return total / values.Length;
        }

        static T Twice<T>(T value) where T : System.Numerics.IAdditionOperators<T, T, T> => value + value;
    }

    private static volatile bool s_flag;

    private sealed class Point3(int x, int y, int z) : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator()
        {
            yield return x;
            yield return y;
            yield return z;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public static void Miscellaneous()
    {
        Coordinates c = (1, 2);
        c.X += 5;
        Out.Line(c, c.X, Max(3, 4), Round(PI, 3), Abs(-5));
        s_flag = true;
        Out.Line(s_flag, new Point3(1, 2, 3).Sum(), new Point3(4, 5, 6).ToList());
        List<int> list = new(5) { 1, 2 };
        Dictionary<string, int> map = new() { ["a"] = 1 };
        int? n = list.Count > 5 ? 1 : null;
        object o = list.Count > 1 ? "文字列" : 5;
        Out.Line(list.Capacity, map.TryGetValue("a", out int found) ? found : -1, map.TryGetValue("z", out found), found, n, o);
        Out.Line(default(int), default(string), default((int, string)), new int(), sizeof(int), nameof(list.Count), typeof(Coordinates) == typeof(ValueTuple<int, int>));
        string? nothing = null;
        Out.Line(nothing + "a" + nothing, $"{nothing}", (nothing ?? "").Length, string.IsNullOrEmpty(nothing), nothing == null, null == nothing);
        checked
        {
            int big = int.MaxValue - 1;
            big++;
            Out.Line(big, unchecked(big + 1));
        }

        double nan = double.NaN, huge = 1e20, tiny = -1e30, negative = -5.5, large = 300.5, five = 5e9;
        float infinity = float.PositiveInfinity;
        Out.Line((int)nan, (int)huge, (long)tiny, (uint)negative, (int)infinity, (byte)large, unchecked((int)five), (ulong)huge, (char)65.7, (decimal)negative);
        Out.Line(0.1 + 0.2, 0.1f + 0.2f, 1.0 / 3, 1f / 3, 100.0, 1e100, 1e-7, 123456789.123, 5 / 2, 5 / 2.0, -7 / 2, -7 % 3, 7 % -3);
        var weak = new WeakReference<object>(o);
        Out.Line(weak.TryGetTarget(out object? target), ReferenceEquals(target, o));
        Out.Line(((Func<int, int>)(x => x + 1))(5), new Func<string>(() => "作成")(), ((IEnumerable<int>)[1, 2]).Count());
    }

    private static string Describe(object value, [CallerArgumentExpression(nameof(value))] string expression = "") => $"{expression} = {value}";

    public static void CallerInformation() => Out.Line(Describe(1 + 2), Describe(Max(1, 2)));

    private readonly struct Interval : IEquatable<Interval>
    {
        private readonly int _start;
        private readonly int _length = 1;

        public Interval(int start) => _start = start;

        public Interval(int start, int end)
            : this(start)
        {
            if (end < start)
            {
                (start, end) = (end, start);
                _start = start;
            }

            _length = end - start;
        }

        public Interval(Interval other, out int length)
        {
            this = other;
            length = _length;
        }

        public string Name
        {
            get => $"{_start}+{_length}";
            init => _start = value.Length;
        }

        public int End => _start + _length;

        public Interval Move(int distance)
        {
            Interval copy = this;
            return new Interval(copy._start + distance, copy.End + distance);
        }

        public bool Equals(Interval other) => _start == other._start && _length == other._length;

        public override bool Equals(object? obj) => obj is Interval other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_start, _length);

        public static bool operator ==(Interval left, Interval right) => left.Equals(right);

        public static bool operator !=(Interval left, Interval right) => !(left == right);
    }

    private struct Accumulator
    {
        private int _sum = 100;

        public Accumulator(params int[] values)
        {
            foreach (int value in values)
            {
                Add(value);
            }
        }

        public int Count { get; private set; }

        public Accumulator Add(int value)
        {
            _sum += value;
            Count++;
            return this;
        }

        public readonly (int, int) Get() => (_sum, Count);

        public void Reset() => this = new Accumulator(1);
    }

    private readonly record struct Money(decimal Amount, string Currency)
    {
        public Money(int yen)
            : this(yen, "JPY")
        {
        }

        public Money(string text)
            : this(decimal.Parse(text[..^3]), text[^3..])
        {
            if (Amount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(text));
            }
        }
    }

    public static void StructConstructors()
    {
        var interval = new Interval(5, 2);
        var copy = new Interval(interval, out int length);
        Out.Line(interval.Name, copy.Name, length, copy.Move(3).Name, new Interval(7).Name, new Interval { Name = "四文字だ" }.Name, new Interval(1, 9) { Name = "ab" }.Name);
        Out.Line(copy == interval, copy != interval.Move(1), copy.Equals((object)interval), new HashSet<Interval> { copy, interval, interval.Move(0) }.Count, default(Interval).Name);
        var accumulator = new Accumulator(1, 2, 3);
        accumulator.Add(4).Add(5);
        Out.Line(accumulator.Get(), new Accumulator().Get(), default(Accumulator).Add(1).Get());
        accumulator.Reset();
        Accumulator[] array = [accumulator, new(5)];
        array[1].Add(6);
        array[0].Reset();
        Out.Line(accumulator.Get(), array.Select(x => x.Get()));
        Out.Line(new Money(100), new Money("12.5USD"), new Money(5) with { Currency = "EUR" }, new Money("1JPY") == new Money(1));
        try
        {
            Out.Line(new Money("-5USD"));
        }
        catch (ArgumentOutOfRangeException e)
        {
            Out.Line(e.ParamName);
        }
    }

    [InterpolatedStringHandler]
    private readonly struct MessageHandler
    {
        private readonly StringBuilder? _builder;

        public MessageHandler(int literalLength, int formattedCount, bool enabled, out bool shouldAppend)
        {
            _builder = enabled ? new StringBuilder().Append($"{literalLength}/{formattedCount}:") : null;
            shouldAppend = enabled;
        }

        public bool AppendLiteral(string value)
        {
            _builder!.Append(value);
            return _builder.Length < 24;
        }

        public bool AppendFormatted<T>(T value, int alignment = 0, string? format = null) => AppendLiteral($"<{value}|{alignment}|{format}>");

        public override string ToString() => _builder?.ToString() ?? "(無効)";
    }

    private static string Write(bool enabled, [InterpolatedStringHandlerArgument(nameof(enabled))] MessageHandler message) => message.ToString();

    public static void StringHandlers()
    {
        Out.Line(Write(true, $"値 {Log("a", 1),5:X}"), Write(true, $"{Log("b", 12345678)}と{Log("c", 87654321)}と{Log("届かない", 3)}"));
        Out.Line(Write(false, $"{Log("評価されない", 1)}"), TakeLog());
        int x = 5;
        Debug.Assert(x > 0, $"{Log("評価されない", x)}");
        Debug.WriteIf(x < 0, $"{Log("評価されない", x)}");
        Out.Line(TakeLog(), new StringBuilder().Append($"{x:D3}{Log("d", 'e'),3}").AppendLine().Length, TakeLog());
    }

    private static class Outer<T>
    {
        public sealed class @class<TInner>
        {
            public static string 名前 => $"{typeof(T).Name} {typeof(TInner).Name}";
        }
    }

    public static void TypeNames()
    {
        Type[] types =
        [
            typeof(List<>), typeof(Dictionary<,>), typeof(Dictionary<,>.Enumerator), typeof(Outer<>.@class<>), typeof(Outer<int>.@class<string[]>),
            typeof(int[][,]), typeof((int, string)?), typeof(void), typeof(FileLocal), typeof(FileLocal.Nested<int>),
        ];
        Out.Line(types.Select(x => x.Name), Outer<int>.@class<long>.名前, typeof(List<>).MakeGenericType(typeof(int)) == typeof(List<int>), new FileLocal.Nested<int>(5));
    }

    private static (int Position, string Name)? Find(string[] names, string name)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i] == name)
            {
                return (i, names[i]);
            }
        }

        return name.Length == 0 ? (-1, null!) : null;
    }

    public static void NullableTuples()
    {
        string[] names = ["x", "y"];
        Out.Line(Find(names, "y"), Find(names, "z"), Find(names, "")?.Position, Find(names, "x") is { Position: 0 }, Find(names, "x") is (0, "x"));
        (int, int) pair = (1, 2);
        (long, double)? widened = pair;
        (object A, long B)? mixed = ("あ", 5);
        (int, int)? nullable = pair;
        (int X, int Y)? renamed = nullable;
        Out.Line(widened, mixed, renamed?.X, renamed!.Value.Y, nullable == (1, 2), ((int, int))renamed);
    }

    private sealed class Bag : IEnumerable<int>
    {
        private readonly List<int> _items = [];

        public void Add(int value) => _items.Add(value * 10);

        public IEnumerator<int> GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [CollectionBuilder(typeof(Rare), nameof(CreateSequence))]
    private sealed class Sequence<T>(T[] items) : IEnumerable<T>
    {
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static Sequence<T> CreateSequence<T>(ReadOnlySpan<T> items) => new(items.ToArray());

    public static void CollectionTargets()
    {
        int[] numbers = [3, 1, 2, 3];
        List<string> words = ["b", "a"];
        HashSet<int> set = [.. numbers, 9, .. Enumerable.Range(1, 2)];
        SortedSet<string> sorted = [.. words, "c"];
        ImmutableArray<int> immutable = [.. numbers, 7];
        ImmutableList<string> list = ["x", .. words];
#if NET9_0_OR_GREATER
        FrozenSet<int> frozen = [.. set.Where(x => x > 2)];
#else
        var frozen = set.Where(x => x > 2).ToFrozenSet();
#endif
        Out.Line(set.Order(), sorted, immutable, immutable.Length, list, frozen.Order());
        Bag bag = [1, .. numbers];
        Sequence<string> sequence = ["s", .. words];
        ImmutableArray<int> empty = [];
        Out.Line(bag, sequence, empty.IsDefault, empty.Length);
        long[] widened = [.. numbers, 5];
        object[] boxed = [.. numbers, "文字列", .. widened];
        List<double> doubles = [.. numbers, .. widened.Select(x => (float)x)];
        IEnumerable<object> covariant = [.. words, 1];
        char[] characters = [.. "文字", '!'];
        Out.Line(widened, boxed, doubles, covariant, characters);
        Collection<int> collection = [.. numbers];
        ObservableCollection<int> observable = [.. set];
        IReadOnlyList<int> readOnly = numbers.Length > 2 ? [.. numbers[..2]] : [];
        Out.Line(collection, observable.Count, readOnly);
    }

    private readonly struct Optional<T>(T value)
    {
        public bool HasValue { get; } = true;

        public override int GetHashCode() => HasValue ? value?.GetHashCode() ?? 0 : 0;

        public override string ToString() => HasValue ? value?.ToString() ?? "(null)" : "(empty)";

        public T? Or(T? other) => HasValue ? value : other;
    }

    private sealed class Handlers(string prefix, int[] counts)
    {
        public string Handle(object _, int value) => prefix + value;

        public void Count(int _) => counts[0]++;

        public int Total => counts[0];
    }

    public static void PrimaryConstructorParameters()
    {
        Out.Line(new Optional<string>("値"), new Optional<string?>(null), default(Optional<int>), new Optional<int>(5).GetHashCode(), new Optional<int>(5).Or(1), default(Optional<int>).Or(1));
        var handlers = new Handlers("h", [0]);
        Action<int> count = handlers.Count;
        count(1);
        count(2);
        Out.Line(handlers.Handle("無視", 3), handlers.Total);
    }

    public static void ExtensionBlocks()
    {
        int[] numbers = [3, 1, 2];
        int x = 5;
        Out.Line(numbers.Total, numbers.Largest(2), numbers.Zip<int, string>("あ"), int.FromText("41") + 1, x.Doubled(x = 7), x.Next.Next);
    }

    public static void JsonCollections()
    {
        JsonArray array = ["a", 1, true, null, .. new[] { 3, 1 }.Select(n => (JsonNode)n)];
        Out.Line(array.ToJsonString());
    }

    public static void OmittedArguments()
    {
        JsonObject empty = [];
        JsonArray array = [.. new JsonNode?[] { 1, null, "x" }];
        Out.Line(empty.ToJsonString(), array.ToJsonString());
    }

    public static void FormatProviders()
    {
        double x = 1234.5;
        Out.Line(string.Create(CultureInfo.InvariantCulture, $"{x:N2}|{-x,12}|{"文字",4}|{Log("e", 'c')}"), TakeLog());
        Out.Line(string.Create(CultureInfo.GetCultureInfo("de-DE"), $"{x:N2}"), FormattableString.Invariant($"{x:N1}"), x.ToString("N1", CultureInfo.GetCultureInfo("de-DE")));
    }

    private struct Disposer : IDisposable
    {
        public string Name;

        public readonly void Dispose() => s_log.Add("dispose " + Name);
    }

    private static IEnumerable<int> Guarded(string name, int count)
    {
        using var disposer = new Disposer { Name = name };
        try
        {
            for (int i = 0; i < count; i++)
            {
                yield return i;
            }
        }
        finally
        {
            s_log.Add("finally " + name);
        }
    }

    public static void IteratorDisposal()
    {
        foreach (int x in Guarded("外", 5))
        {
            foreach (int y in Guarded("内" + x, 3))
            {
                if (y == 1)
                {
                    break;
                }
            }

            if (x == 1)
            {
                break;
            }
        }

        Out.Line(TakeLog());
        IEnumerator<int> e = Guarded("途中", 5).GetEnumerator();
        e.MoveNext();
        e.Dispose();
        Out.Line(TakeLog(), e.MoveNext());
        Guarded("未開始", 5).GetEnumerator().Dispose();
        Out.Line(TakeLog(), Guarded("全部", 2).Sum(), TakeLog());
        IEnumerable<int> twice = Guarded("二度", 1);
        Out.Line(twice.Concat(twice).Count(), TakeLog());
    }

    public static void ExceptionFlow()
    {
        Out.Line(Run(0), Run(1), Run(2), Run(3), TakeLog());
        try
        {
            try
            {
                throw new Exception("最初");
            }
            finally
            {
                throw new Exception("finally の中");
            }
        }
        catch (Exception e)
        {
            Out.Line(e.Message);
        }

        string result = "";
        foreach (object? value in new object?[] { "5", null, "x", 3 })
        {
            try
            {
                result += int.Parse((string)value!) + ";";
            }
            catch (Exception e) when (e is FormatException or ArgumentNullException)
            {
                result += e.GetType().Name + ";";
            }
            catch (InvalidCastException)
            {
                result += "型違い;";
            }
        }

        Out.Line(result, Or(null), Or("あり"));

        static string Or(string? value)
        {
            try
            {
                return value ?? throw new ArgumentNullException(nameof(value));
            }
            catch (ArgumentNullException e)
            {
                return e.ParamName!;
            }
        }

        static int Run(int kind)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    try
                    {
                        if (kind == i)
                        {
                            return i * 10;
                        }

                        if (kind == 3 && i == 2)
                        {
                            throw new InvalidOperationException();
                        }
                    }
                    finally
                    {
                        s_log.Add($"内{kind}{i}");
                    }
                }
                catch (InvalidOperationException)
                {
                    return -1;
                }
                finally
                {
                    s_log.Add($"外{kind}{i}");
                }
            }
        }
    }
}

public static class CorpusExtensions
{
    extension(IEnumerable<int> source)
    {
        public int Total => source.Sum();

        public int[] Largest(int count) => [.. source.OrderDescending().Take(count)];
    }

    extension<T>(T[] source)
    {
        public (T, TOther)[] Zip<TOther>(TOther other) => [.. source.Select(x => (x, other))];
    }

    extension(int value)
    {
        public int Next => value + 1;

        public string Doubled(int other) => $"{value * 2} {other}";

        public static int FromText(string text) => int.Parse(text);
    }
}

file sealed class FileLocal
{
    public sealed record Nested<T>(T Value);
}
