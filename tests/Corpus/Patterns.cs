namespace Corpus;

[Corpus]
public static class Patterns
{
    private abstract record Shape;

    private sealed record Circle(double Radius) : Shape;

    private sealed record Rectangle(double Width, double Height) : Shape
    {
        public Point Origin { get; init; } = new(0, 0);
    }

    private sealed record Point(int X, int Y);

    private sealed class Pair
    {
        public int First { get; init; }

        public string? Second { get; init; }

        public void Deconstruct(out int first, out string? second) => (first, second) = (First, Second);
    }

    private static string Describe(object? value) => value switch
    {
        null => "null",
        0 => "零",
        int n and > 0 and < 10 => $"小さい {n}",
        int n when n % 2 == 0 => $"偶数 {n}",
        int => "奇数",
        "abc" or "def" => "既知の文字列",
        string { Length: 0 } => "空",
        string s => $"文字列 {s.Length}",
        char and (>= 'a' and <= 'z' or >= 'A' and <= 'Z') => "英字",
        double.NaN => "NaN",
        > 1.5 => "1.5 より大きい",
        Circle { Radius: 0 } => "点",
        Circle(var r) => $"円 {r}",
        Rectangle { Width: var w, Height: var h, Origin: { X: 0 } } when w == h => $"原点の正方形 {w}",
        Rectangle { Origin.X: > 5 } => "右の長方形",
        Rectangle(_, > 100) => "高い長方形",
        Pair(1, not null) => "一と何か",
        Pair { Second: null } p => $"第二なし {p.First}",
        int[] { Length: 0 } => "空の配列",
        int[] and [1, .., 9] => "1 で始まり 9 で終わる",
        int[] and [var first, _, .. var rest] => $"先頭 {first} 残り {rest.Length}",
        int[] and [var only] => $"一つ {only}",
        List<string> and ["x", ..] => "x で始まる一覧",
        (int a, int b) => $"組 {a + b}",
        DayOfWeek.Sunday or DayOfWeek.Saturday => "週末",
        not DayOfWeek => $"その他 {value.GetType().Name}",
        _ => "平日",
    };

    public static void SwitchExpressions()
    {
        object?[] values =
        [
            null, 0, 5, 12, 13, "abc", "", "長さ", 'q', '1', double.NaN, 2.5, 1.0, new Circle(0), new Circle(2),
            new Rectangle(3, 3), new Rectangle(3, 4) { Origin = new(9, 0) }, new Rectangle(1, 200) { Origin = new(1, 1) }, new Rectangle(1, 2),
            new Pair { First = 1, Second = "x" }, new Pair { First = 2 }, new Pair { First = 3, Second = "y" },
            Array.Empty<int>(), new[] { 1, 5, 9 }, new[] { 2, 3, 4, 5 }, new[] { 7 }, new List<string> { "x", "y" }, new List<string> { "z" },
            (3, 4), DayOfWeek.Sunday, DayOfWeek.Monday, 5L,
        ];
        foreach (object? value in values)
        {
            Out.Line(Describe(value));
        }
    }

    public static void IsPatterns()
    {
        object o = "テキスト";
        if (o is string s && s.Length > 2)
        {
            Out.Line(s);
        }

        if (o is not string t)
        {
            throw new InvalidOperationException();
        }

        Out.Line(t.Length, o is { }, o is null, o is not null, o is IEnumerable<char> and not List<char>);
        int? n = 5;
        Out.Line(n is 5, n is > 3 and < 6, n is null, n is { } v ? v : 0, n is int w && w == 5);
        n = null;
        Out.Line(n is 5, n is > 3, n is null, n is { }, n is not null);
        string? text = null;
        Out.Line(text is { Length: > 0 }, text is null or "", text is not "x");
        var point = new Point(3, 4);
        Out.Line(point is (3, _), point is { X: 3, Y: var y } && y > 3, point is var (a, b) ? a * b : 0);
        (int, string) pair = (1, "a");
        Out.Line(pair is (1, "a"), pair is (> 0, _), pair is (_, { Length: 2 }));
        Out.Line(Classify(-5), Classify(0), Classify(50), Classify(500), Quarter(5), Quarter(12));
        char c = 'x';
        Out.Line(c is 'x' or 'y', c is >= 'a' and <= 'z');
        long big = 5;
        Out.Line(big is 5, big is > 4L);

        static string Classify(int x) => x switch
        {
            < 0 => "負",
            0 => "零",
            < 100 => "小",
            _ => "大",
        };

        static int Quarter(int month) => month switch
        {
            >= 1 and <= 3 => 1,
            >= 4 and <= 6 => 2,
            >= 7 and <= 9 => 3,
            _ => 4,
        };
    }

    public static void NoMatch()
    {
        int x = 5;
        string s = x switch
        {
            1 => "一",
            2 => "二",
        };
        Out.Line(s);
    }

    public static void TupleSwitch()
    {
        foreach ((bool a, bool b) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            Console.Write((a, b) switch
            {
                (true, true) => "両方 ",
                (true, _) => "a だけ ",
                (_, true) => "b だけ ",
                _ => "なし ",
            });
        }

        string state = "開";
        foreach (string command in new[] { "閉じる", "鍵", "開ける" })
        {
            state = (state, command) switch
            {
                ("開", "閉じる") => "閉",
                ("閉", "鍵") => "施錠",
                (var current, _) => current + "のまま",
            };
        }

        Out.Line(state);
    }
}
