using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Corpus;

/// <summary>実際のプログラムに近い、少し長い処理。</summary>
[Corpus]
public static partial class Programs
{
    private enum TokenKind { Number, Identifier, Operator, Open, Close, End }

    private readonly record struct Token(TokenKind Kind, string Text, double Value = 0);

    private abstract record Node
    {
        public abstract double Evaluate(IReadOnlyDictionary<string, double> variables);

        public sealed record Number(double Value) : Node
        {
            public override double Evaluate(IReadOnlyDictionary<string, double> variables) => Value;
        }

        public sealed record Variable(string Name) : Node
        {
            public override double Evaluate(IReadOnlyDictionary<string, double> variables)
                => variables.TryGetValue(Name, out double value) ? value : throw new KeyNotFoundException($"変数 {Name} がありません");
        }

        public sealed record Binary(char Operator, Node Left, Node Right) : Node
        {
            public override double Evaluate(IReadOnlyDictionary<string, double> variables)
            {
                double left = Left.Evaluate(variables);
                double right = Right.Evaluate(variables);
                return Operator switch
                {
                    '+' => left + right,
                    '-' => left - right,
                    '*' => left * right,
                    '/' when right == 0 => throw new DivideByZeroException(),
                    '/' => left / right,
                    '^' => Math.Pow(left, right),
                    _ => throw new InvalidOperationException($"未知の演算子 {Operator}"),
                };
            }
        }

        public sealed record Negate(Node Operand) : Node
        {
            public override double Evaluate(IReadOnlyDictionary<string, double> variables) => -Operand.Evaluate(variables);
        }
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens = [];
        private int _position;

        public Parser(string text)
        {
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                int start = i;
                if (char.IsDigit(c))
                {
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.'))
                    {
                        i++;
                    }

                    string number = text[start..i];
                    _tokens.Add(new Token(TokenKind.Number, number, double.Parse(number, CultureInfo.InvariantCulture)));
                }
                else if (char.IsLetter(c))
                {
                    do
                    {
                        i++;
                    }
                    while (i < text.Length && char.IsLetterOrDigit(text[i]));
                    _tokens.Add(new Token(TokenKind.Identifier, text.Substring(start, i - start)));
                }
                else
                {
                    TokenKind kind = c switch
                    {
                        '(' => TokenKind.Open,
                        ')' => TokenKind.Close,
                        '+' or '-' or '*' or '/' or '^' => TokenKind.Operator,
                        _ => throw new FormatException($"{i} 文字目の '{c}' は使えません"),
                    };
                    _tokens.Add(new Token(kind, c.ToString()));
                    i++;
                }
            }

            _tokens.Add(new Token(TokenKind.End, ""));
        }

        private Token Current => _tokens[_position];

        public Node Parse()
        {
            Node node = ParseBinary(0);
            return Current.Kind == TokenKind.End ? node : throw new FormatException($"余分な '{Current.Text}'");
        }

        private Node ParseBinary(int minimum)
        {
            Node left = ParseUnary();
            while (Current is { Kind: TokenKind.Operator, Text: [var op] } && GetPrecedence(op) is var precedence && precedence >= minimum)
            {
                _position++;
                left = new Node.Binary(op, left, ParseBinary(op == '^' ? precedence : precedence + 1));
            }

            return left;
        }

        private Node ParseUnary()
        {
            if (Current is { Kind: TokenKind.Operator, Text: "-" })
            {
                _position++;
                return new Node.Negate(ParseUnary());
            }

            Token token = _tokens[_position++];
            switch (token.Kind)
            {
                case TokenKind.Number:
                    return new Node.Number(token.Value);
                case TokenKind.Identifier:
                    return new Node.Variable(token.Text);
                case TokenKind.Open:
                    Node inner = ParseBinary(0);
                    if (_tokens[_position++].Kind != TokenKind.Close)
                    {
                        throw new FormatException("閉じ括弧がありません");
                    }

                    return inner;
                default:
                    throw new FormatException("式が途中で終わっています");
            }
        }

        private static int GetPrecedence(char op) => op switch { '+' or '-' => 1, '*' or '/' => 2, _ => 3 };
    }

    public static void Calculator()
    {
        var variables = new Dictionary<string, double> { ["x"] = 3, ["rate"] = 0.5 };
        foreach (string text in new[] { "1 + 2 * 3", "(1+2)*3 - -x", "2^3^2", "10/4/5", "x*rate + 1.25", "1 +", "(1", "2 $ 3", "y + 1", "1/0", "1 2" })
        {
            try
            {
                Node node = new Parser(text).Parse();
                Console.WriteLine($"{text} = {node.Evaluate(variables).ToString("G6", CultureInfo.InvariantCulture)}");
            }
            catch (Exception e) when (e is FormatException or KeyNotFoundException or DivideByZeroException)
            {
                Console.WriteLine($"{text}: {e.Message}");
            }
        }

        Console.WriteLine(new Parser("a*(b+1)").Parse());
    }

    private sealed class Graph
    {
        private readonly Dictionary<string, List<(string To, int Cost)>> _edges = [];

        public void Add(string from, string to, int cost)
        {
            foreach ((string a, string b) in new[] { (from, to), (to, from) })
            {
                if (!_edges.TryGetValue(a, out List<(string, int)>? list))
                {
                    _edges[a] = list = [];
                }

                list.Add((b, cost));
            }
        }

        public (int Cost, string Path)? FindPath(string from, string to)
        {
            var costs = new Dictionary<string, int> { [from] = 0 };
            var previous = new Dictionary<string, string>();
            var queue = new PriorityQueue<string, int>();
            queue.Enqueue(from, 0);
            while (queue.TryDequeue(out string? current, out int cost))
            {
                if (current == to)
                {
                    var path = new Stack<string>();
                    for (string? node = to; node is not null; node = previous.GetValueOrDefault(node))
                    {
                        path.Push(node);
                    }

                    return (cost, string.Join("→", path));
                }

                if (cost > costs[current])
                {
                    continue;
                }

                foreach ((string next, int step) in _edges[current])
                {
                    int total = cost + step;
                    if (!costs.TryGetValue(next, out int known) || total < known)
                    {
                        costs[next] = total;
                        previous[next] = current;
                        queue.Enqueue(next, total);
                    }
                }
            }

            return null;
        }
    }

    public static void ShortestPath()
    {
        var graph = new Graph();
        graph.Add("東京", "名古屋", 366);
        graph.Add("名古屋", "大阪", 186);
        graph.Add("東京", "金沢", 450);
        graph.Add("金沢", "大阪", 267);
        graph.Add("大阪", "福岡", 554);
        graph.Add("那覇", "石垣", 410);
        Out.Line(graph.FindPath("東京", "福岡"), graph.FindPath("金沢", "名古屋"), graph.FindPath("東京", "那覇"));
    }

    private sealed class LruCache<TKey, TValue>(int capacity) where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new(capacity);
        private readonly LinkedList<(TKey Key, TValue Value)> _order = new();

        public event EventHandler<TKey>? Evicted;

        public int Hits { get; private set; }

        public TValue GetOrAdd(TKey key, Func<TKey, TValue> create)
        {
            if (_map.TryGetValue(key, out var node))
            {
                Hits++;
                _order.Remove(node);
                _order.AddFirst(node);
                return node.Value.Value;
            }

            if (_map.Count == capacity)
            {
                TKey last = _order.Last!.Value.Key;
                _order.RemoveLast();
                _map.Remove(last);
                Evicted?.Invoke(this, last);
            }

            TValue value = create(key);
            _map[key] = _order.AddFirst((key, value));
            return value;
        }
    }

    public static void Cache()
    {
        var cache = new LruCache<int, string>(3);
        List<int> evicted = [];
        cache.Evicted += (_, key) => evicted.Add(key);
        foreach (int key in new[] { 1, 2, 3, 1, 4, 5, 1, 2 })
        {
            Console.Write(cache.GetOrAdd(key, x => new string((char)('a' + x), x)) + " ");
        }

        Out.Line(cache.Hits, evicted);
    }

    private sealed record Order(int Id, string Customer, DateOnly Date, IReadOnlyList<OrderLine> Lines)
    {
        public decimal Total => Lines.Sum(x => x.Price * x.Quantity);
    }

    private sealed record OrderLine(string Product, decimal Price, int Quantity);

    public static void Report()
    {
        Order[] orders =
        [
            new(1, "青木", new(2026, 1, 5), [new("ペン", 120m, 10), new("紙", 450.5m, 2)]),
            new(2, "井上", new(2026, 1, 20), [new("机", 25800m, 1)]),
            new(3, "青木", new(2026, 2, 3), [new("椅子", 9800m, 2), new("ペン", 120m, 3)]),
            new(4, "上田", new(2026, 2, 28), []),
        ];
        var builder = new StringBuilder();
        foreach (var month in orders.GroupBy(x => (x.Date.Year, x.Date.Month)).OrderBy(x => x.Key))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"{month.Key.Year}-{month.Key.Month:D2}: {month.Sum(x => x.Total):N2}");
            foreach (Order order in month.OrderByDescending(x => x.Total))
            {
                builder.Append("  ").Append(order.Customer.PadRight(4, '　')).Append($"{order.Total,12:N1}");
                builder.AppendLine(order.Lines switch
                {
                    [] => " (明細なし)",
                    [var only] => $" ({only.Product} のみ)",
                    [var first, .., { Quantity: > 1 } last] => $" ({first.Product} から {last.Product} まで)",
                    _ => "",
                });
            }
        }

        Console.Write(builder);
        ILookup<string, Order> byCustomer = orders.ToLookup(x => x.Customer);
        Out.Line(byCustomer["青木"].Count(), orders.SelectMany(x => x.Lines).GroupBy(x => x.Product, x => x.Quantity, (p, q) => $"{p}{q.Sum()}").Order());
        string json = JsonSerializer.Serialize(orders[1]);
        Order? copy = JsonSerializer.Deserialize<Order>(json);
        Out.Line(copy!.Lines[0], copy.Total == orders[1].Total, json.Length > 50);
    }

    [GeneratedRegex(@"(?<key>\w+)=(?<value>[^;]*)")]
    private static partial Regex PairPattern();

    public static void TextProcessing()
    {
        const string Text = "name=太郎;age=20;empty=;city=東京";
        Dictionary<string, string> pairs = PairPattern().Matches(Text).ToDictionary(x => x.Groups["key"].Value, x => x.Groups["value"].Value);
        Out.Line(pairs.Select(x => $"{x.Key}:{x.Value}"), Regex.Replace("a1b22c333", @"\d+", m => (int.Parse(m.Value) * 2).ToString()));
        string wrapped = Wrap("the quick brown fox jumps over the lazy dog and runs away", 16);
        Console.WriteLine(wrapped);
        var counts = new SortedDictionary<char, int>();
        foreach (char c in wrapped.Where(char.IsLetter))
        {
            counts[c] = counts.GetValueOrDefault(c) + 1;
        }

        Out.Line(counts.Where(x => x.Value > 3).Select(x => $"{x.Key}{x.Value}"), Caesar(Caesar("Hello, World", 3), -3), Caesar("xyz", 3));

        static string Wrap(string text, int width)
        {
            var result = new StringBuilder();
            int column = 0;
            foreach (string word in text.Split(' '))
            {
                if (column > 0 && column + 1 + word.Length > width)
                {
                    result.Append('\n');
                    column = 0;
                }

                if (column > 0)
                {
                    result.Append(' ');
                    column++;
                }

                result.Append(word);
                column += word.Length;
            }

            return result.ToString();
        }

        static string Caesar(string text, int shift) => string.Concat(text.Select(c => c switch
        {
            >= 'a' and <= 'z' => (char)('a' + (((c - 'a' + shift) % 26) + 26) % 26),
            >= 'A' and <= 'Z' => (char)('A' + (((c - 'A' + shift) % 26) + 26) % 26),
            _ => c,
        }));
    }

    public static void Algorithms()
    {
        var random = new Random(42);
        int[] values = new int[500];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = random.Next(1000);
        }

        int[] sorted = [.. values];
        QuickSort(sorted, 0, sorted.Length - 1);
        int[] expected = [.. values.Order()];
        Out.Line(sorted.SequenceEqual(expected), BinarySearch(sorted, sorted[123]) >= 0, BinarySearch(sorted, -5));

        double[,] a = { { 1, 2 }, { 3, 4 } }, b = { { 0.5, -1 }, { 2, 0 } };
        double[,] product = Multiply(a, b);
        Out.Line(product[0, 0], product[0, 1], product[1, 0], product[1, 1]);

        bool[,] board = new bool[8, 8];
        for (int i = 0; i < 3; i++)
        {
            board[3, 2 + i] = true;
        }

        for (int generation = 0; generation < 3; generation++)
        {
            board = Step(board);
        }

        Out.Line(Enumerable.Range(0, 8).Select(y => string.Concat(Enumerable.Range(0, 8).Select(x => board[y, x] ? '#' : '.'))));
        Out.Line(Permutations("abcd").Count(), Permutations("abc").Order(), Gcd(1071, 462), Collatz(27), Hanoi(6, 'A', 'B', 'C'));
        long hash = 1469598103934665603;
        foreach (byte x in Encoding.UTF8.GetBytes("ハッシュ"))
        {
            hash = unchecked((hash ^ x) * 1099511628211);
        }

        Out.Line(hash, Crc32(Encoding.ASCII.GetBytes("123456789")).ToString("X8"));

        static void QuickSort(int[] array, int low, int high)
        {
            while (low < high)
            {
                int pivot = array[(low + high) >>> 1], i = low, j = high;
                while (i <= j)
                {
                    while (array[i] < pivot)
                    {
                        i++;
                    }

                    while (array[j] > pivot)
                    {
                        j--;
                    }

                    if (i <= j)
                    {
                        (array[i], array[j]) = (array[j], array[i]);
                        i++;
                        j--;
                    }
                }

                QuickSort(array, low, j);
                low = i;
            }
        }

        static int BinarySearch(int[] array, int value)
        {
            int low = 0, high = array.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                switch (array[middle].CompareTo(value))
                {
                    case 0:
                        return middle;
                    case < 0:
                        low = middle + 1;
                        break;
                    default:
                        high = middle - 1;
                        break;
                }
            }

            return ~low;
        }

        static double[,] Multiply(double[,] a, double[,] b)
        {
            int rows = a.GetLength(0), columns = b.GetLength(1), inner = b.GetLength(0);
            var result = new double[rows, columns];
            for (int i = 0; i < rows; i++)
            {
                for (int j = 0; j < columns; j++)
                {
                    for (int k = 0; k < inner; k++)
                    {
                        result[i, j] += a[i, k] * b[k, j];
                    }
                }
            }

            return result;
        }

        static bool[,] Step(bool[,] board)
        {
            var next = (bool[,])board.Clone();
            for (int y = 0; y < board.GetLength(0); y++)
            {
                for (int x = 0; x < board.GetLength(1); x++)
                {
                    int count = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if ((dy != 0 || dx != 0) && y + dy is >= 0 and < 8 && x + dx is >= 0 and < 8 && board[y + dy, x + dx])
                            {
                                count++;
                            }
                        }
                    }

                    next[y, x] = (board[y, x], count) is (true, 2 or 3) or (false, 3);
                }
            }

            return next;
        }

        static IEnumerable<string> Permutations(string text)
        {
            if (text.Length <= 1)
            {
                yield return text;
                yield break;
            }

            for (int i = 0; i < text.Length; i++)
            {
                foreach (string rest in Permutations(text.Remove(i, 1)))
                {
                    yield return text[i] + rest;
                }
            }
        }

        static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

        static int Collatz(long n)
        {
            int steps = 0;
            for (; n != 1; steps++)
            {
                n = n % 2 == 0 ? n / 2 : (3 * n) + 1;
            }

            return steps;
        }

        static int Hanoi(int n, char from, char to, char via) => n == 0 ? 0 : Hanoi(n - 1, from, via, to) + 1 + Hanoi(n - 1, via, to, from);

        static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
                }
            }

            return ~crc;
        }
    }

    public static async Task Pipeline()
    {
        var channel = Channel.CreateBounded<int>(4);
        Task producer = Task.Run(async () =>
        {
            for (int i = 1; i <= 50; i++)
            {
                await channel.Writer.WriteAsync(i);
            }

            channel.Writer.Complete();
        });
        long total = 0;
        async Task ConsumeAsync()
        {
            await foreach (int value in channel.Reader.ReadAllAsync())
            {
                Interlocked.Add(ref total, value * value);
                if (value % 10 == 0)
                {
                    await Task.Yield();
                }
            }
        }

        await Task.WhenAll(producer, ConsumeAsync(), ConsumeAsync());
        Out.Line(total);

        using var limit = new SemaphoreSlim(2);
        int running = 0, peak = 0;
        object gate = new();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            await limit.WaitAsync();
            try
            {
                lock (gate)
                {
                    peak = Math.Max(peak, ++running);
                }

                await Task.Delay(1);
            }
            finally
            {
                lock (gate)
                {
                    running--;
                }

                limit.Release();
            }
        }));
        Out.Line(peak <= 2, running);

        using var cancellation = new CancellationTokenSource();
        Task endless = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(1, cancellation.Token);
            }
        });
        cancellation.CancelAfter(10);
        try
        {
            await endless;
        }
        catch (OperationCanceledException e)
        {
            Out.Line(e.CancellationToken == cancellation.Token, endless.IsCanceled);
        }

        string winner = await await Task.WhenAny(Slow("遅い", 500), Slow("速い", 1));
        Out.Line(winner);

        static async Task<string> Slow(string name, int delay)
        {
            await Task.Delay(delay);
            return name;
        }
    }
}
