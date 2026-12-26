namespace Corpus;

[Corpus]
public static class Operators
{
    private enum Small : byte { A = 1, B = 2, C = 4, All = 255 }

    [Flags]
    private enum Wide : long { None = 0, X = 1L << 40, Y = 1L << 41 }

    public static void Integers()
    {
        int a = 17, b = 5;
        Out.Line(a + b, a - b, a * b, a / b, a % b, -a, ~a, a & b, a | b, a ^ b, a << 3, a >> 1, -a >> 1, -a >>> 28);
        Out.Line(a == b, a != b, a < b, a <= b, a > b, a >= b);
        long c = 1L << 40;
        Out.Line(c + a, c * b, c / 3, c % 1000, -c, ~c, c >> 5, c << 3, -c >>> 60, a < c);
        uint d = 4000000000;
        Out.Line(d + 5u, d / 7, d % 7, d >> 4, d << 1, ~d, d > 3, d < 5u, (long)d - 5, -d);
        ulong e = ulong.MaxValue - 3;
        Out.Line(e / 10, e % 10, e >> 60, e > 5ul, e - 1);
        Out.Line(1 << 33, 1L << 65, 5 >> 33, a << b, a >> -1);
        nint n = 12;
        nuint u = 7;
        Out.Line((long)(n * 3), (ulong)(u + 1), (long)(n >> 1), (long)(n << 2), (long)-n, n > 5, (long)(n / 5), (long)(n % 5));
    }

    public static void SmallTypes()
    {
        byte a = 200, b = 100;
        sbyte s = -5;
        short t = 30000;
        ushort u = 60000;
        char c = 'x';
        Out.Line(a + b, (byte)(a + b), a * b, s >> 1, t + t, (short)(t + t), u + 1, (ushort)(u + 10000), c + 1, (char)(c + 1), c > 'a', ~a, (byte)~a);
        a++;
        b--;
        s -= 10;
        t += 5000;
        u *= 2;
        c++;
        a <<= 1;
        b >>= 1;
        a |= 3;
        b ^= 0xFF;
        Out.Line(a, b, s, t, u, c);
        byte max = 255;
        max++;
        sbyte min = -128;
        min--;
        Out.Line(max, min, a == 147, 'a' + 'b', "x" + 'y' + 1);
    }

    public static void Floats()
    {
        double x = 7.5, y = 2;
        float f = 0.1f, g = 0.2f;
        Out.Line(x + y, x - y, x * y, x / y, x % y, -x, x > y, x <= y, f + g, f * g, f / g, (double)f, (float)x, f + 0.1);
        double nan = double.NaN;
        Out.Line(nan == nan, nan != nan, nan < 1, nan > 1, nan <= 1, nan >= 1, 1 / 0.0, -1 / 0.0, 0.0 == -0.0);
        Out.Line((int)3.99, (int)-3.99, (long)1e18, (int)f, (uint)5.5, (byte)200.7, (float)1e40, (int)'A', (double)long.MaxValue, (double)ulong.MaxValue, (float)uint.MaxValue);
        x += 1;
        x *= f;
        f++;
        Out.Line(x, f, x-- - --x, (decimal)1.1, (double)1.1m, (int)2.5m);
    }

    public static void Decimals()
    {
        decimal a = 1.10m, b = 3;
        Out.Line(a + b, a - b, a * b, a / b, a % b, -a, +a, a < b, a == 1.1m, a != b, a >= b, 1.0m, 1.00m, 0.0m);
        a += 1;
        a *= 2.5m;
        a++;
        b--;
        Out.Line(a, b, (int)a, (long)a, (double)a, (decimal)5, (decimal)5L, (decimal)'a', (decimal)1.5f, (ulong)a, (byte)b);
    }

    public static void CheckedArithmetic()
    {
        int max = int.MaxValue, min = int.MinValue;
        Out.Line(unchecked(max + 1), unchecked(min - 1), unchecked(max * 2), unchecked(-min));
        Try(() => checked(max + 1));
        Try(() => checked(min - 1));
        Try(() => checked(max * 2));
        Try(() => checked(-min));
        Try(() => checked((byte)max));
        double huge = 1e20;
        Try(() => checked((int)((uint)max + (uint)max + 2u)));
        Try(() => checked((int)huge));
        Try(() => (int)checked((ulong)(long)min));
        Try(() => max / (max - max));
        Try(() => max % (max - max));
        Try(() => min / -1);
        Try(() => (int)(1m / (max - max)));
        checked
        {
            byte b = 255;
            Try(() => b++);
            Try(() => b += 1);
            uint u = 0;
            Try(() => (int)--u);
            long l = long.MaxValue;
            Try(() => (int)(l * 2));
        }

        static void Try(Func<int> action)
        {
            try
            {
                Out.Line(action());
            }
            catch (ArithmeticException e)
            {
                Out.Line(e.GetType().Name, e.Message);
            }
        }
    }

    public static void Enums()
    {
        Small s = Small.A | Small.C;
        Out.Line(s, s & Small.C, s ^ Small.A, ~s, s == Small.All, s != Small.A, s < Small.All, (int)s, (Small)2, s + 1, Small.C - Small.A, s - 1);
        s |= Small.B;
        s &= ~Small.A;
        s++;
        Out.Line(s, s.HasFlag(Small.C), s.ToString(), (byte)s, s.CompareTo(Small.B));
        s--;
        s += 2;
        Out.Line(s, $"{s}", $"{s:D}", $"{s,10}");
        Wide w = Wide.X | Wide.Y;
        Out.Line(w, w & Wide.X, (long)w, ~w, w == Wide.None, w > Wide.X);
        Enum boxed = w;
        object o = s;
        Out.Line(boxed, o, (Wide)boxed, (Small)o, o is Small, o is Wide, Enum.GetNames<Small>(), Enum.Parse<Small>("B"));
        DayOfWeek day = DayOfWeek.Friday;
        Out.Line(day + 1, (DayOfWeek)((int)(day + 3) % 7), day == DayOfWeek.Friday ? "金" : "他");
    }

    public static void Nullables()
    {
        int? a = 5, b = null;
        Out.Line(a + b, a + 1, b + 1, a * 2, a == b, a != b, a == 5, b == null, a > b, a <= 5, a < 10, b < 10, -a, ~a, -b);
        Out.Line(a.HasValue, b.HasValue, a.Value, a.GetValueOrDefault(), b.GetValueOrDefault(), b.GetValueOrDefault(9), a ?? 1, b ?? 1);
        Out.Line(a.ToString(), b.ToString(), a.GetHashCode(), b.GetHashCode(), a.Equals(5), b.Equals(null), b.Equals(1), a is int, b is int);
        bool? t = true, f = false, n = null;
        Out.Line(t & f, t & n, f & n, n & t, n & f, n & n, t | f, t | n, f | n, n | t, n | f, n | n, !t, !n, t ^ f, t ^ n);
        a++;
        b++;
        a += 10;
        b += 10;
        b ??= 100;
        Out.Line(a, b, (long?)a, (int)a, (double?)b, (byte?)null, (int?)5L);
        try
        {
            int? empty = null;
            Out.Line((int)empty);
        }
        catch (InvalidOperationException e)
        {
            Out.Line(e.Message);
        }

        DateTime? x = new DateTime(2020, 1, 2), y = null;
        Out.Line(x == y, x != y, x > y, x == new DateTime(2020, 1, 2), y == null, x - y, x - new DateTime(2020, 1, 1), x?.Year, y?.Year);
        decimal? m = 1.5m;
        m *= 2;
        m++;
        Out.Line(m, m > 3, (decimal?)null + 1);
        Small? small = Small.A;
        small |= Small.B;
        Out.Line(small, small == Small.A, (int?)small, small & null, ~small);
        object? boxed = a;
        object? empty2 = (int?)null;
        Out.Line(boxed is int, empty2 is null, (int?)boxed, boxed as int?, "x" as object as int?);
    }

    public static void Assignments()
    {
        int x = 5;
        int y = x++ + ++x;
        Out.Line(x, y, x += 3, x -= 1, x *= 2, x /= 3, x %= 4, x <<= 3, x >>= 1, x |= 9, x &= 12, x ^= 5, x >>>= 1);
        int z;
        int w = z = x = 7;
        Out.Line(x, z, w);
        int[] array = [1, 2, 3, 4];
        int i = 0;
        array[i++] = array[i] + 10;
        array[i] += i++;
        array[i++]++;
        --array[i];
        Out.Line(array, i, array[^1], array[^2]);
        i = 0;
        array[i] = i = 2;
        Out.Line(array, i);
        string s = "a";
        s += 1;
        s += 'b';
        s += null;
        s += 1.5;
        s += true;
        Out.Line(s, s == "a1b1.5True", s != null, (object)s == null);
        bool flag = true;
        flag &= false;
        flag |= true;
        flag ^= true;
        Out.Line(flag);
    }

    private static int s_calls;

    private static bool Trace(string name, bool result)
    {
        s_calls++;
        Console.Write(name + " ");
        return result;
    }

    public static void ShortCircuit()
    {
        s_calls = 0;
        if (Trace("a", false) && Trace("b", true) || Trace("c", true) && !Trace("d", false))
        {
            Console.WriteLine("入った");
        }

        bool r = Trace("e", true) || Trace("f", true);
        bool q = Trace("g", false) & Trace("h", true) | Trace("i", true);
        Console.WriteLine();
        Out.Line(r, q, s_calls, Trace("j", true) ? Trace("k", false) ? 1 : 2 : 3);
        string? text = null;
        Out.Line(text?.Length, text?.Trim().Length ?? -1, text ?? "既定", (text ?? "abc").Length);
        text = " abc ";
        Out.Line(text?.Length, text?.Trim().Length ?? -1, text ?? "既定");
        text ??= Fail();
        Out.Line(text);

        static string Fail() => throw new InvalidOperationException("評価されないはず");
    }

    public static void Conversions()
    {
        object o = 5;
        Out.Line((int)o, o is long, o as string, o is int i ? i + 1 : 0);
        Try(() => (long)o);
        Try(() => (string)o);
        Try(() => (int)(object)null!);
        object s = "text";
        IComparable c = (IComparable)s;
        IEnumerable<char> chars = (string)s;
        Out.Line(c.CompareTo("text"), chars.Count(), s is IEnumerable<char>, s is IList<char>);
        object[] objects = new string[] { "a", "b" };
        Out.Line(objects.Length, objects is string[], objects.GetType().Name);
        try
        {
            objects[0] = 5;
        }
        catch (ArrayTypeMismatchException e)
        {
            Out.Line(e.GetType().Name);
        }

        int big = 300;
        Out.Line((byte)big, (sbyte)big, (char)65, unchecked((short)(big * 1000)), unchecked((ushort)-big), unchecked((uint)-big), unchecked((ulong)-big), (long)uint.MaxValue, unchecked((int)(3000000000u + (uint)big)), (float)big, unchecked((sbyte)(byte)big));
        object a = 1, b = 1;
        Out.Line(a == b, a.Equals(b), Equals(a, b), ReferenceEquals(a, a));

        // 列挙型と null 許容型の変換でも、桁あふれを調べる
        var wide = (Wide)(1L << 35);
        long? maybe = 1L << 35;
        Out.Line((sbyte)wide, unchecked((int)wide), (NarrowKind)big, (int?)maybe, checked((long)wide), checked((int?)(long?)null));
        Try(() => checked((sbyte)wide));
        Try(() => checked((int)wide));
        Try(() => checked((ulong)unchecked((Wide)(-(long)big))));
        Try(() => checked((NarrowKind)big));
        Try(() => checked((NarrowKind)wide));
        Try(() => checked((int?)maybe));
        Try(() => checked((NarrowKind?)maybe));
        Try(() => checked(unchecked((int)wide) + (int)wide));
        checked
        {
            Try(() => (NarrowKind)big);
            Try(() => unchecked((NarrowKind)big));
            Try(() => { var x = (NarrowKind)255; x++; return x; });
            Try(() => { var x = (NarrowKind)255; x += 1; return x; });
            Try(() => { byte? x = 255; x++; return x; });
            Try(() => { byte? x = 255; x += 1; return x; });
        }

        static void Try(Func<object?> action)
        {
            try
            {
                Out.Line(action());
            }
            catch (Exception e)
            {
                Out.Line(e.GetType().Name, e.Message);
            }
        }
    }

    private enum NarrowKind : byte;
}
