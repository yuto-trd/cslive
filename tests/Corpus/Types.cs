using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Corpus;

[Corpus]
public static class Types
{
    private struct Point
    {
        public int X;
        public int Y;

        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }

        public readonly int Sum => X + Y;

        public int Area { readonly get => X * Y; set => X = value / Y; }

        public void Move(int dx)
        {
            X += dx;
            Y -= dx;
        }

        public readonly Point With(int x) => this with { X = x };

        public override readonly string ToString() => $"({X}, {Y})";

        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);

        public static Point operator -(Point a) => new(-a.X, -a.Y);

        public static bool operator ==(Point a, Point b) => a.X == b.X && a.Y == b.Y;

        public static bool operator !=(Point a, Point b) => !(a == b);

        public static Point operator ++(Point a) => new(a.X + 1, a.Y + 1);

        public static implicit operator Point(int x) => new(x, x);

        public static explicit operator int(Point p) => p.Sum;

        public override readonly bool Equals([NotNullWhen(true)] object? obj) => obj is Point p && p == this;

        public override readonly int GetHashCode() => HashCode.Combine(X, Y);
    }

    private struct Segment
    {
        public Point Start;
        public Point End;

        public Point Middle { get; set; }
    }

    private sealed class Holder
    {
        public Point Value;
        public readonly Point Fixed = new(1, 2);
        public Segment Segment;

        public Point Property { get; set; } = new(5, 6);

        public Point[] Points { get; } = [new(1, 1), new(2, 2)];
    }

    public static void Structs()
    {
        var a = new Point(1, 2);
        Point b = a;
        b.X = 10;
        b.Move(3);
        Out.Line(a, b, a.Sum, b.Sum, a == b, a != b, a.Equals(new Point(1, 2)), default(Point), new Point());
        var holder = new Holder();
        holder.Value.X = 5;
        holder.Value.Move(1);
        holder.Fixed.Move(100);
        holder.Segment.Start.X = 7;
        holder.Segment.End.Move(2);
        holder.Segment.Start.X += 3;
        holder.Segment.Start.Y++;
        holder.Points[0].X = 9;
        holder.Points[1].Move(4);
        holder.Property.Move(50);
        Out.Line(holder.Value, holder.Fixed, holder.Segment.Start, holder.Segment.End, holder.Points, holder.Property);
        object boxed = a;
        a.X = 99;
        Out.Line(boxed, a, ((Point)boxed).X);
        var list = new List<Point> { a, b };
        Point first = list[0];
        first.Move(1);
        list[1] = first;
        Out.Line(list);
        a.Area = 50;
        Out.Line(a, a.Area, a + b, -a, (int)a, a.With(3));
        Point c = 4;
        c++;
        Point d = c++;
        c += 2;
        Out.Line(c, d);
        Segment s1 = holder.Segment, s2 = s1;
        s2.Start.X = -1;
        s2.Middle = new Point(3, 3);
        Out.Line(s1.Start, s2.Start, s1.Middle, s2.Middle);
        Point? maybe = a;
        Point? none = null;
        Out.Line(maybe == a, none == a, maybe?.Sum, none?.Sum, maybe + b, none + b, (int?)maybe);
        Point[,] grid = new Point[2, 2];
        grid[1, 0].X = 5;
        grid[1, 0].Move(1);
        Out.Line(grid[1, 0], grid[0, 1]);
        Mutate(a);
        Out.Line(a);

        static void Mutate(Point p) => p.X = -1000;
    }

    private abstract class Shape
    {
        protected Shape(string name)
        {
            Name = name;
            Console.Write($"[{Describe()}] ");
        }

        public string Name { get; }

        public abstract double Area { get; }

        public virtual string Describe() => $"{Name}:{Area:F2}";
    }

    private class Circle(double r) : Shape("円")
    {
        public override double Area => Math.PI * r * r;

        public override string Describe() => base.Describe() + "!";
    }

    private sealed class Ring : Circle
    {
        private readonly double _hole;

        public Ring(double r, double hole)
            : base(r)
        {
            _hole = hole;
        }

        public override double Area => base.Area - (Math.PI * _hole * _hole);

        public new string Name => "輪";

        public override string Describe() => $"<{base.Describe()}>";
    }

    public static void Inheritance()
    {
        Shape[] shapes = [new Circle(1), new Ring(2, 1)];
        foreach (Shape shape in shapes)
        {
            Console.Write($"{shape.Describe()} {shape.Name} ");
        }

        Console.WriteLine(((Ring)shapes[1]).Name);
        Func<string> describe = shapes[1].Describe;
        Out.Line(describe(), shapes[0] is Circle, shapes[0] is Ring, (shapes[0] as Ring)?.Name, shapes[1].GetType().Name);
    }

    private interface IGreeter
    {
        string Name { get; }

        string Greet() => $"こんにちは、{Name}さん";

        static string Shared => "共通";
    }

    private sealed class Default : IGreeter
    {
        public string Name => "既定";
    }

    private sealed class Custom : IGreeter, IComparable<Custom>
    {
        string IGreeter.Name => "明示";

        string IGreeter.Greet() => "独自: " + ((IGreeter)this).Name;

        public int CompareTo(Custom? other) => 0;
    }

    public static void Interfaces()
    {
        IGreeter[] greeters = [new Default(), new Custom()];
        foreach (IGreeter greeter in greeters)
        {
            Out.Line(greeter.Greet(), greeter.Name, IGreeter.Shared);
        }
    }

    private class Counter
    {
        private static int s_created;
        private int _value;

        static Counter() => Console.Write("静的初期化 ");

        public Counter()
            : this(10)
        {
            _value++;
        }

        public Counter(int value)
        {
            _value = value;
            s_created++;
        }

        public event Action<int>? Changed;

        public static int Created => s_created;

        public int Value
        {
            get => _value;
            set
            {
                if (_value != value)
                {
                    _value = value;
                    Changed?.Invoke(value);
                }
            }
        }

        public int this[int offset]
        {
            get => _value + offset;
            set => _value = value - offset;
        }

        public string this[string a, int b = 5] => $"{a}{b}{_value}";

        public int ReadOnly { get; } = 3;

        public int Init { get; init; }

        public required string Required { get; set; }
    }

    public static void Members()
    {
        var counter = new Counter { Value = 5, Init = 8, Required = "必須" };
        int events = 0;
        Action<int> handler = x => events += x;
        counter.Changed += handler;
        counter.Changed += x => Console.Write($"変更{x} ");
        counter.Value = 7;
        counter.Value += 3;
        counter.Value++;
        counter.Changed -= handler;
        counter.Value *= 2;
        int old = counter.Value++;
        int now = ++counter.Value;
        Out.Line(counter.Value, old, now, events, counter[3], counter["a"], counter["b", 1], counter.ReadOnly, counter.Init, counter.Required);
        counter[2] = 100;
        counter[2] += 5;
        counter[2]++;
        Out.Line(counter.Value, new Counter { Required = "" }.Value, Counter.Created > 0);
    }

    private record Person(string Name, int Age)
    {
        public string Label => $"{Name}({Age})";

        public Person Older() => this with { Age = Age + 1 };
    }

    private sealed record Employee(string Name, int Age, string Company) : Person(Name, Age)
    {
        public string? Note { get; init; }
    }

    private readonly record struct Size(int Width, int Height)
    {
        public int Area => Width * Height;
    }

    public static void Records()
    {
        var a = new Person("太郎", 20);
        Person b = a.Older();
        var (name, age) = b;
        Out.Line(a, b, a == b, a == new Person("太郎", 20), a.Label, name, age, a.GetHashCode() == new Person("太郎", 20).GetHashCode());
        Person e = new Employee("花子", 30, "会社") { Note = "メモ" };
        Out.Line(e, e with { Name = "次郎" }, e.Older() is Employee { Note: "メモ" }, e.Equals(a));
        var s = new Size(3, 4);
        Size t = s with { Width = 5 };
        (int w, int h) = t;
        Out.Line(s, t, s.Area, t.Area, s == t, w + h);
    }

    private sealed class Service(string name, int count)
    {
        private readonly int _doubled = count * 2;

        public string Describe() => $"{name} {_doubled}";

        public int Next() => ++count;

        public Func<string> Closure() => () => name + count;
    }

    public static void PrimaryConstructors()
    {
        var service = new Service("サービス", 5);
        Out.Line(service.Describe(), service.Next(), service.Next(), service.Closure()());
    }

    private static class Generic<T>
    {
        public static int Count;
        public static readonly string TypeName = typeof(T).Name;

        public static int Increment() => ++Count;
    }

    private class Box<T>(T value) where T : IComparable<T>
    {
        public T Value { get; set; } = value;

        public bool IsLessThan(T other) => Value.CompareTo(other) < 0;

        public TResult Map<TResult>(Func<T, TResult> selector) => selector(Value);

        public Box<TOther> Convert<TOther>(Func<T, TOther> convert) where TOther : IComparable<TOther> => new(convert(Value));

        public class Nested<U>
        {
            public string Names<V>() => $"{typeof(T).Name} {typeof(U).Name} {typeof(V).Name}";
        }
    }

    private static T Max<T>(params T[] values) where T : IComparable<T>
    {
        T max = values[0];
        foreach (T value in values)
        {
            if (value.CompareTo(max) > 0)
            {
                max = value;
            }
        }

        return max;
    }

    private static T Sum<T>(IEnumerable<T> values) where T : System.Numerics.INumber<T>
    {
        T sum = T.Zero;
        foreach (T value in values)
        {
            sum += value;
        }

        return sum * (T.One + T.One);
    }

    private static T Create<T>() where T : new() => new();

    private sealed class Counters
    {
        public int First;
        public int Second;
    }

    /// <summary>条件によって違う変数への参照を渡す。</summary>
    public static void ConditionalReferences()
    {
        var counters = new Counters();
        int[] items = [0, 0];
        (int left, int right) = (0, 0);
        for (int i = 0; i < 5; i++)
        {
            bool isEven = i % 2 == 0;
            int count = Interlocked.Increment(ref isEven ? ref counters.First : ref counters.Second);
            Interlocked.Add(ref isEven ? ref items[0] : ref items[1], count);
            (isEven ? ref left : ref right) += i;
            (isEven ? ref counters.First : ref items[1])++;
        }

        Out.Line(counters.First, counters.Second, items, left, right);
        int.TryParse("7", out (left > right ? ref left : ref right));
        Out.Line(left, right, Volatile.Read(ref left > right ? ref left : ref right));
    }

    private static readonly Total[] s_totals = [new(1), new(2)];

    private static ref Total GetTotal(int index) => ref s_totals[index];

    /// <summary>返された参照を通して、構造体を書き換える。</summary>
    public static void ReturnedReferences()
    {
        bool isLarge = s_totals.Length > 1;
        GetTotal(0).Add(10);
        GetTotal(1).Add(isLarge ? 20 : 30);
        GetTotal(0).Value += 100;
        GetTotal(1).Value = isLarge ? GetTotal(1).Value * 2 : 0;
        Out.Line(s_totals, GetTotal(0).Value, GetTotal(1).ToString());

        List<Total> list = [new(5), new(6)];
        CollectionsMarshal.AsSpan(list)[0].Add(1);
        CollectionsMarshal.AsSpan(list)[1].Value = 60;
        CollectionsMarshal.GetValueRefOrAddDefault(s_counts, "a", out _) += isLarge ? 2 : 3;
        CollectionsMarshal.GetValueRefOrAddDefault(s_counts, "a", out _)++;
        Out.Line(list, s_counts["a"]);
        s_counts.Clear();
        (s_totals[0], s_totals[1]) = (new(1), new(2));
    }

    private static readonly Dictionary<string, int> s_counts = [];

    private struct Total(int value)
    {
        public int Value = value;

        public int Add(int amount) => Value += amount;

        public readonly override string ToString() => $"total {Value}";
    }

    /// <summary>`in` で受け取った変数を書き換える。結果は呼び出し元の変数に残る。</summary>
    private static void Accumulate(in Total total, int amount) => Unsafe.AsRef(in total).Add(amount);

    /// <summary>条件式で選んだ構造体のメソッドを呼び出す。`ref` がなければ写しに対する呼び出しになる。</summary>
    public static void ConditionalReceivers()
    {
        (Total first, Total second) = (new Total(1), new Total(100));
        foreach (bool flag in (bool[])[true, false])
        {
            Out.Line((flag ? first : second).Add(1), (flag ? first : second).ToString(), (flag ? first : second).Value, first.Value, second.Value);
        }

        foreach (bool flag in (bool[])[true, false])
        {
            Out.Line((flag ? ref first : ref second).Add(1), first.Value, second.Value);
        }

        Total[] totals = [new(10), new(20)];
        foreach (bool flag in (bool[])[true, false])
        {
            Out.Line((flag ? totals[1] : totals[0]).Value, (flag ? totals[1] : totals[0]).Add(1), totals);
        }
    }

    /// <summary>参照を受け取って、隣の要素まで読むメソッド。写しへの参照を渡すと、無関係なメモリを読んでしまう。</summary>
    public static void ReadOnlyReferences()
    {
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        Out.Line(Unsafe.ReadUnaligned<ushort>(ref bytes[0]), Unsafe.ReadUnaligned<int>(in bytes[2]), MemoryMarshal.CreateReadOnlySpan(ref bytes[1], 3).ToArray());
        Out.Line(AddNext(in bytes[4]), Unsafe.ReadUnaligned<byte>(ref bytes[7]), Volatile.Read(ref bytes[3]));

        ulong packed = 0x0807060504030201;
        Span<byte> span = bytes;
        Out.Line(Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ulong, byte>(ref packed)), Unsafe.ReadUnaligned<ushort>(ref span[6]), ReadFrom(packed));

        var total = new Total(1);
        Accumulate(total, 5);
        Accumulate(in total, 6);
        Accumulate(total, bytes.Length > 3 ? 7 : 8);
        Accumulate(new Total(1), bytes.Length > 3 ? 7 : 8);
        Out.Line(total);

        static uint ReadFrom(ulong value) => Unsafe.ReadUnaligned<uint>(in Unsafe.As<ulong, byte>(ref value));

        static int AddNext(in byte first) => first + Unsafe.Add(ref Unsafe.AsRef(in first), 1);
    }

    private interface INamed
    {
        static abstract string GetName(int count);
    }

    private interface ISelfNamed : INamed
    {
        static string INamed.GetName(int count) => $"self {count}";
    }

    private static string GetName<T>(int count) where T : INamed => T.GetName(count) + T.GetName(count + 1);

    /// <summary>静的抽象メンバーを、インターフェイス自身が実装している。</summary>
    public static void StaticMembersOfInterfaces() => Out.Line(GetName<ISelfNamed>(1));

    private readonly ref struct Parser(ReadOnlySpan<char> text)
    {
        private readonly ReadOnlySpan<char> _text = text;

        public static int Count(string text, char value) => new Parser(text).Count(value);

        private int Count(char value) => _text.Count(value);
    }

    /// <summary>ref 構造体の静的メソッド。</summary>
    public static void StaticMembersOfRefStructs() => Out.Line(Parser.Count("a,b,c", ','), new[] { "x", "y,y" }.Sum(x => Parser.Count(x, 'y')));

    /// <summary>型引数の制約だけが違うオーバーロードを呼び分ける。</summary>
    public static void ConstrainedOverloads()
    {
        int? number = 1;
        Out.Line(Constrained.Get(number), Constrained.Get("text"), Constrained.Get(2), Constrained.Get(DateTimeKind.Utc as DateTimeKind?));
        Out.Line(Constrained.Wrap(new Constrained.Box<int>(3)), Constrained.Wrap(4));
    }

    private static class Constrained
    {
        public struct Box<T>(T value) where T : struct
        {
            public T Value = value;
        }

        public static string Get<T>(T value) => $"any {value}";

        public static string Get<T>(T? value) where T : struct => $"nullable {value}";

        public static string Wrap<T>(T value) => $"any {value}";

        public static string Wrap<T>(Box<T> value) where T : struct => $"box {value.Value}";
    }

    private static bool IsDefault<T>(T value) => EqualityComparer<T>.Default.Equals(value, default);

    private static string Describe<T>(T value) => value switch
    {
        null => "null",
        int i => $"int {i}",
        string s => $"string {s}",
        _ => typeof(T).Name,
    };

    public static void Generics()
    {
        Generic<int>.Increment();
        Generic<int>.Increment();
        Generic<string>.Increment();
        Out.Line(Generic<int>.Count > Generic<string>.Count, Generic<int>.TypeName, Generic<List<int>>.TypeName);
        var box = new Box<int>(5);
        Out.Line(box.IsLessThan(6), box.Map(x => x * 1.5), box.Convert(x => x.ToString()).Value, new Box<int>.Nested<string>().Names<double>());
        Out.Line(Max(3, 9, 2), Max("b", "a"), Max(1.5, 2.5), Sum([1, 2, 3]), Sum([1.5, 2.5]), Sum([1m]));
        Out.Line(Create<int>(), Create<List<int>>().Count, IsDefault(0), IsDefault("x"), IsDefault<string>(null!), default(DateTime) == Create<DateTime>());
        Out.Line(Describe(5), Describe("a"), Describe<object?>(null), Describe(1.5), Describe<int?>(null), Describe<int?>(3));
        Out.Line(typeof(Dictionary<,>).Name, typeof(int[]).Name, typeof(Box<>.Nested<>).Name, typeof(void).Name, nameof(Box<int>.Value));
    }

    private interface IParser<TSelf> where TSelf : IParser<TSelf>
    {
        static abstract TSelf Parse(string text);

        static virtual string Kind => "既定";
    }

    private readonly struct Celsius(double value) : IParser<Celsius>
    {
        public double Value { get; } = value;

        public static Celsius Parse(string text) => new(double.Parse(text));

        public static string Kind => "摂氏";
    }

    private sealed class Word : IParser<Word>
    {
        public string Text { get; init; } = "";

        public static Word Parse(string text) => new() { Text = text.ToUpperInvariant() };
    }

    private static (T, string) ParseWith<T>(string text) where T : IParser<T> => (T.Parse(text), T.Kind);

    public static void StaticAbstract()
    {
        (Celsius c, string kind) = ParseWith<Celsius>("36.5");
        (Word w, string kind2) = ParseWith<Word>("abc");
        Out.Line(c.Value, kind, w.Text, kind2, int.Parse("12"), ParseNumber<long>("99"));

        static T ParseNumber<T>(string s) where T : ISpanParsable<T> => T.Parse(s, null);
    }

    public static void Tuples()
    {
        (int Id, string Name) t = (1, "一");
        (int, string) u = t;
        t.Id++;
        (long, object) v = u;
        Out.Line(t, u, v, t.Name, u.Item2, t == u, t != (1, "一"), (1, 2) == (1, 2L));
        (int a, int b) = (1, 2);
        (a, b) = (b, a);
        Out.Line(a, b);
        int[] array = [1, 2, 3];
        (array[0], array[2]) = (array[2], array[0]);
        Out.Line(array);
        var big = (1, 2, 3, 4, 5, 6, 7, 8, 9);
        Out.Line(big, big.Item8, big.Item9, big.Item1);
        var (x, (y, z)) = (1, ("二", 3.0));
        (_, int d, _) = (1, 2, 3);
        Out.Line(x, y, z, d);
        (int, int)? maybe = (3, 4);
        Out.Line(maybe?.Item2, maybe.Value.Item1);
        List<(string Key, int Value)> pairs = [("a", 1), ("b", 2)];
        foreach ((string key, int value) in pairs)
        {
            Console.Write($"{key}{value} ");
        }

        Console.WriteLine(pairs.Sum(p => p.Value));
        (double q, long r) = (1, 2);
        Out.Line(q, r);
    }

    public static void Arrays()
    {
        int[] a = new int[3];
        int[] b = [1, 2, 3];
        int[][] jagged = [[1], [2, 3], []];
        int[,] grid = new int[2, 3];
        grid[1, 2] = 5;
        grid[0, 0]++;
        grid[1, 2] *= 3;
        long[,,] cube = new long[2, 2, 2];
        cube[1, 1, 1] = 9;
        string[,] names = { { "a", "b" }, { "c", "d" } };
        Out.Line(a, b, jagged.Length, jagged[1][1], grid[1, 2], grid.Length, grid.GetLength(1), grid.Rank, cube[1, 1, 1], names[1, 0]);
        Out.Line(b[^1], b[1..], b[..^1], b[^2..], b[..].Length);
        Index i = ^2;
        Range r = 1..;
        Out.Line(b[i], b[r], i, r, "文字列です"[1..3], "文字列です"[^1]);
        b[^1] = 30;
        b[^1] += 5;
        long index = 1;
        b[index] = 20;
        Out.Line(b);
        List<int> list = [1, 2, 3];
        list[^1] = 9;
        list[^1]++;
        Out.Line(list[^1], list, list[0..2].Count);
        foreach (int bad in new[] { -1, 3 })
        {
            try
            {
                Out.Line(b[bad]);
            }
            catch (IndexOutOfRangeException e)
            {
                Out.Line(e.Message);
            }
        }

        try
        {
            Out.Line(new int[Negative()]);
        }
        catch (OverflowException e)
        {
            Out.Line(e.GetType().Name);
        }

        static int Negative() => -1;
    }

    public static void Collections()
    {
        int[] middle = [2, 3];
        int[] array = [1, .. middle, 4];
        List<int> list = [.. array, 5];
        IEnumerable<int> sequence = [1, 2];
        IReadOnlyList<string> readOnly = ["a", "b"];
        IList<int> mutable = [1];
        mutable.Add(2);
        HashSet<int> set = [1, 1, 2];
        ReadOnlySpan<int> span = [7, 8, 9];
        Out.Line(array, list, sequence, readOnly, readOnly.Count, mutable, set.Count, span.Length);
        var map = new Dictionary<string, List<int>>
        {
            ["a"] = [1, 2],
            ["b"] = [],
        };
        map["b"] = new List<int> { 3, 4 };
        var nested = new { Name = "匿名", Items = new[] { new { X = 1 }, new { X = 2 } } };
        Out.Line(map["a"].Count, map["b"], nested.Name, nested.Items[1].X, nested.Items[0].Equals(new { X = 1 }));

        // シリアライザーなどは、リフレクションで値を探す
        Type anonymous = nested.GetType();
        Out.Line(anonymous.GetFields().Length, anonymous.GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Select(x => $"{x.Name} {x.IsInitOnly}"));
        var empty = new { };
        Out.Line(empty, empty.Equals(new { }), empty.GetType().Namespace is null, empty.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false), empty.GetType().Name.Contains("AnonymousType"));
        Out.Line(anonymous.GetProperties().Select(x => $"{x.Name} {x.CanWrite}"), anonymous.IsDefined(typeof(CompilerGeneratedAttribute), false), anonymous.Name.Contains("AnonymousType"));
        var node = new Node { Value = 1, Child = { Value = 2, Tags = { "t1", "t2" } }, Map = { [1] = "one", [2] = "two" } };
        Out.Line(node.Child.Value, node.Child.Tags, node.Map.Count, node.Map[2]);
    }

    private sealed class Node
    {
        private Node? _child;

        public int Value { get; set; }

        public Node Child => _child ??= new Node();

        public List<string> Tags { get; } = [];

        public Dictionary<int, string> Map { get; } = [];
    }

    /// <summary>object から継承したメソッドの上書きでも、自分自身を変更できる。</summary>
    public static void OverridesChangingStruct()
    {
        var text = new CachedText("foo", 1, 2);
        string first = text.ToString(), second = text.ToString();
        Out.Line(first, second, ReferenceEquals(first, second), text.Reads, text.GetHashCode(), text.GetHashCode(), text.Equals(null), text.Reads);
        var array = new[] { new CachedText("bar", 0, 1) };
        Out.Line(array[0].ToString(), array[0].ToString(), array[0].Reads);
        object boxed = text;
        Out.Line(boxed.ToString(), $"{text}", text.Reads);
        Out.Line("a" + text, "a" + text + "b" + text, string.Format("{0}", text), text.Reads);
        Out.Line(Describe(text), Describe(new CachedText("x", 0, 1)), text.Reads);

        static string Describe<T>(T value)
            where T : struct
        {
            string result = value.ToString() + value.GetHashCode();
            return $"{result} {value.GetHashCode()} {value}";
        }
    }

    private struct CachedText(string text, int offset, int length)
    {
        private string _text = text;
        private int _offset = offset;

        public int Reads { get; private set; }

        public override string ToString()
        {
            Reads++;
            if (_offset != 0 || length != _text.Length)
            {
                _text = _text.Substring(_offset, length);
                _offset = 0;
            }

            return _text;
        }

        public override int GetHashCode() => ++Reads;

        public override bool Equals(object? other) => Reads++ < 0;
    }

    /// <summary>初期値なしで宣言した構造体に、フィールドを 1 つずつ代入する。</summary>
    public static void PartialAssignment()
    {
        Line2 segment;
        segment.From.X = 1;
        segment.From.Y = 2;
        segment.To.X = 3;
        segment.To.Y = segment.From.X + segment.To.X;
        segment.From.X += 10;
        (int Left, string Right) pair;
        pair.Left = 5;
        pair.Right = "右";
        List<Func<int>> functions = [];
        for (int i = 0; i < 3; i++)
        {
            Cell cell;
            cell.X = i;
            cell.Y = i * 2;
            functions.Add(() => cell.X++ + cell.Y);
        }

        Create(out Cell created);
        Empty empty;
        object boxed = empty;
        Out.Line(segment.From, segment.To, pair, functions.Select(x => x()), functions.Select(x => x()), created, boxed.ToString(), Sum(3), SumAsync(3).Result);

        static void Create(out Cell cell)
        {
            cell.X = 7;
            cell.Y = 8;
        }

        static int Sum(int count)
        {
            int total = 0;
            while (count-- > 0)
            {
                Cell cell;
                cell.X = count;
                cell.Y = total;
                total = cell.X + cell.Y;
            }

            return total;
        }

        static async Task<int> SumAsync(int count)
        {
            Cell cell;
            cell.X = 0;
            while (count-- > 0)
            {
                await Task.Yield();
                cell.X += count;
            }

            cell.Y = 1;
            return cell.X + cell.Y;
        }
    }

    private struct Cell
    {
        public int X;
        public int Y;

        public override readonly string ToString() => $"({X}, {Y})";
    }

    private struct Line2
    {
        public Cell From;
        public Cell To;
    }

    private struct Empty
    {
        public override readonly string ToString() => "空";
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PackedInfo
    {
        public int Width;
        public long Frames;
        public int Height;
        public double Rate;
        public PackedInner Inner;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PackedInner
    {
        public byte Tag;
        public short Short;
        public DayOfWeek Day;
        public nint Handle;
        public char Mark;
        public bool Flag;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ExplicitInfo
    {
        [FieldOffset(0)] public int First;
        [FieldOffset(4)] public ulong Id;
        [FieldOffset(4)] public uint Low;
        [FieldOffset(13)] public float Ratio;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private sealed class PackedClass
    {
        public short Head;
        public long Value;
        public PackedInfo Info;
    }

    /// <summary>境界に揃っていないフィールド。置かれるアドレスで結果が変わらないように、場所をずらしながら繰り返す。</summary>
    public static void PackedFields()
    {
        var kept = new List<object>();
        long total = 0;
        double rates = 0;
        for (int i = 0; i < 40; i++)
        {
            var info = new PackedInfo { Width = i, Frames = 1L << 40, Rate = 0.5 };
            info.Frames += i;
            info.Frames++;
            info.Rate *= 3;
            info.Inner.Short = (short)(i - 300);
            info.Inner.Day = DayOfWeek.Friday;
            info.Inner.Handle = i;
            info.Inner.Mark = 'あ';
            info.Inner.Flag = true;

            var id = new ExplicitInfo { Id = ulong.MaxValue - (ulong)i };
            id.Ratio = id.Low / 2f;
            var box = new PackedClass { Value = long.MinValue, Info = info };
            box.Value += info.Frames;
            box.Info.Frames -= box.Info.Inner.Short;

            // 確保する大きさを変えて、次に置かれる場所をずらす
            kept.Add(new byte[i % 3 * 8]);
            kept.Add(info);
            kept.Add(box);
            total += info.Frames + box.Info.Frames + box.Value % 1000 + (long)(id.Id % 1000) + info.Inner.Handle;
            rates += info.Rate + id.Ratio;
            if (i % 13 == 0)
            {
                Out.Line(info.Frames, info.Rate, info.Inner.Short, info.Inner.Day, info.Inner.Mark, info.Inner.Flag, id.Id, id.Low, id.Ratio, box.Value, box.Info.Frames);
            }
        }

        Out.Line(kept.Count, total, rates);
    }

    /// <summary>プロパティの値は写しなので、一度だけ読み出し、メソッドを呼び出しても元の値は変わらない。</summary>
    public static void PropertyValues()
    {
        PropertySource source = new DerivedSource();
        Out.Line(source.Computed ?? 0, source.Reads, source.Computed?.ToString(), source.Reads, source[1] ?? 0, source.Reads);
        Out.Line(source.ReadOnly ?? 0, source.ReadOnly?.ToString("X"), PropertySource.Shared ?? 5, source.Missing ?? -1, source.Missing?.ToString());
        Out.Line(source.Items ?? [], source.Items?.Length, (source.Items ?? []).Contains("b"), source.Name ?? "none");
        Out.Line(source.Overridden ?? 0, source.ReadOverridden(), source.Time?.TotalSeconds, source.Pair?.Left ?? 0);
        source.Assigned ??= source.ReadOnly ?? 1;
        source.Assigned += source.Missing ?? 10;
        source[3] ??= 4;
        Out.Line(source.Assigned, source.Reads);

        // 引数の中に分岐があると、呼び出す対象は先に評価される
        bool condition = source.Reads > 0;
        Out.Line(source.Property.Add(condition ? 1 : 2), source.Property.Add(condition ? 3 : 4), source.Property.Total);
        Out.Line(source.Field.Add(condition ? 1 : 2), source.Field.Add(condition ? 3 : 4), source.Field.Total);
        Accumulator[] array = [default, default];
        List<Accumulator> list = [default];
        Accumulator local = default;
        Out.Line(array[^1].Add(condition ? 1 : 2), array[1].Total, list[^1].Add(condition ? 1 : 2), list[0].Total, local.Add(condition ? 5 : 6), local.Total);
    }

    private struct Accumulator
    {
        public int Total;

        public int Add(int value) => Total += value;
    }

    private class PropertySource
    {
        public Accumulator Field;

        public int Reads { get; private set; }

        public int? Computed => ++Reads;

        public int? ReadOnly { get; } = 42;

        public static int? Shared => null;

        public int? Missing => null;

        public string? Name => null;

        public string[]? Items => ["a", "b"];

        public TimeSpan? Time => TimeSpan.FromSeconds(5);

        public (int Left, int Right)? Pair => (7, 8);

        public virtual int? Overridden { get; } = 1;

        public int? Assigned { get; set; }

        public Accumulator Property { get; set; }

        public int? this[int index]
        {
            get => ++Reads + index;
            set => Reads = 0;
        }

        public int ReadOverridden() => Overridden ?? 0;
    }

    private sealed class DerivedSource : PropertySource
    {
        public override int? Overridden => 3;
    }
}
