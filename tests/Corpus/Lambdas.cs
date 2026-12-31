using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Corpus;

/// <summary>Delegate 型として渡されたラムダから、引数の名前や属性を調べられること。</summary>
[Corpus]
public static class Lambdas
{
    private static void Show(Delegate handler, params object?[] arguments)
    {
        var context = new NullabilityInfoContext();
        MethodInfo method = handler.Method;
        IEnumerable<string> parameters = method.GetParameters().Select(x =>
            $"{x.ParameterType.Name}{(context.Create(x).WriteState == NullabilityState.Nullable ? "?" : "")} {x.Name}{(x.HasDefaultValue ? $" = {x.DefaultValue}" : "")}{Describe(x)}");
        string returnType = method.ReturnType.Name.StartsWith("<>") ? "匿名型" : method.ReturnType.Name;
        Out.Line($"{returnType}{Describe(method)}({string.Join(", ", parameters)})", handler.DynamicInvoke(arguments), handler.Target is not null);

        static string Describe(ICustomAttributeProvider provider)
            => provider.GetCustomAttributes(typeof(DescriptionAttribute), false) is [DescriptionAttribute found] ? $"[{found.Description}]" : "";
    }

    public static void Parameters()
    {
        int captured = 1;
        Show((string name, int? count) => $"{name}{count}{captured++}", "a", 2);
        Show([Description("全体")] ([Description("値")] string? value, int size = 3) => value + size, null, 4);
        Show(() => captured += 10);
        Show((int x) => { captured += x; }, 5);
        var natural = (List<string> items, bool all) => all ? items.Count : -1;
        Show(natural, new List<string> { "x" }, true);
        Out.Line(captured, natural([], false));
        Show(Local, 6);
        Show(Method, 7, "b");

        [Description("局所")]
        string Local(int number) => $"{number} {captured}";
    }

    [Description("普通のメソッド")]
    private static string Method(int number, string? text = "既定") => $"{number}{text}";

    private sealed class Handlers<T>(T seed)
    {
        private int _calls;

        public void Run()
        {
            Show((T value, int index) => $"{seed} {value} {index} {++_calls}", seed, 1);
            Func<Delegate> nested = () => (T[] values) => values.Length + _calls;
            Show(nested(), new T[] { seed, seed });
        }
    }

    public static void InsideGenericType()
    {
        new Handlers<string>("s").Run();
        new Handlers<int>(5).Run();
    }

    public static async Task Asynchronous()
    {
        int captured = 0;
        Delegate handler = async (int x, CancellationToken token) =>
        {
            await Task.Yield();
            captured += x;
            return token.IsCancellationRequested ? -1 : captured;
        };
        Out.Line(await (Task<int>)handler.DynamicInvoke(3, CancellationToken.None)!, await (Task<int>)handler.DynamicInvoke(4, new CancellationToken(true))!, captured);
        Out.Line(handler.Method.GetParameters().Select(x => x.Name), handler.Method.ReturnType == typeof(Task<int>));
        object boxed = (string text) => text.Length;
        Out.Line(((Delegate)boxed).DynamicInvoke("四文字だ"), boxed is Func<string, int>);
    }

    /// <summary>ラムダごとに Method が違い、this だけを捕捉するものは Target が this になる。描画や購読の管理に、これらを使うライブラリがある。</summary>
    public static void LambdaIdentity()
    {
        var first = new Subscriber(1);
        var second = new Subscriber(2);
        Action a = first.CreateAdd(), b = first.CreateAdd(), c = second.CreateAdd(), other = first.CreateSubtract();
        Out.Line(ReferenceEquals(a.Target, first), a.Equals(b), a.Equals(c), a.Equals(other), a.Method == c.Method, a.Method == other.Method);

        Action? changed = null;
        changed += first.CreateAdd();
        changed += second.CreateAdd();
        changed += first.CreateSubtract();
        changed -= first.CreateAdd();
        changed();
        Out.Line(changed.GetInvocationList().Length, first.Total, second.Total);

        Func<int, int> twice = static x => x * 2, triple = static x => x * 3;
        int offset = 5;
        Func<int, int> shift = x => x + offset, unshift = x => x - offset;
        Out.Line(twice.Method == triple.Method, twice.Method == shift.Method, shift.Method == unshift.Method, twice(4), triple(4), shift(4), unshift(4));

        WeakReference target = first.CreateWeak();
        GC.Collect();
        Out.Line(target.IsAlive, first.Count("いろは"), first.CreateLocal().Target == first, first.CreateLocal().Equals(first.CreateLocal()));
        for (int i = 0; i < 100; i++)
        {
            a();
        }

        Out.Line(first.Total, first.CreateNested()()(3));
        Func<int, int> indirect = first.CreateIndirect();
        Out.Line(ReferenceEquals(indirect.Target, first), indirect.Equals(first.CreateIndirect()), indirect.Equals(second.CreateIndirect()), second.CreateIndirect()(1));
        for (int i = 0; i < 100; i++)
        {
            indirect(i);
        }

        Out.Line(indirect(1), ReferenceEquals(Subscriber.CreateStatic(), Subscriber.CreateStatic()), Subscriber.CreateStatic()(4));
        GC.KeepAlive(first);
    }

    private sealed class Subscriber(int amount)
    {
        private readonly int _amount = amount;

        public int Total { get; private set; }

        public Action CreateAdd() => () => Total += _amount;

        public Action CreateSubtract() => () => Total -= _amount * 10;

        public WeakReference CreateWeak() => new(new Func<string, int>(x => x.Length + _amount).Target);

        public int Count(string text) => new Func<string, int>(x => x.Length + _amount)(text);

        public Func<Func<int, int>> CreateNested() => () => x => x * _amount + Total;

        public Func<int, int> CreateIndirect()
        {
            return x => Scale(x) + Double(x);

            int Scale(int x) => x * _amount;
            static int Double(int x) => x * 2;
        }

        public static Func<int, int> CreateStatic()
        {
            return static x => Double(x) + 1;

            static int Double(int x) => x * 2;
        }

        public Action CreateLocal()
        {
            return Reset;

            void Reset() => Total = 0;
        }
    }

    /// <summary>ローカル関数から作ったデリゲートは等しくなるので、イベントから外したり、比べたりできる。</summary>
    public static void LocalFunctionIdentity()
    {
        var button = new Button();
        for (int i = 0; i < 4; i++)
        {
            button.Attach(i);
            button.Raise();
        }

        Action previous = Unrelated;
        for (int i = 0; i < 4; i++)
        {
            int n = i;
            Action current = Count;
            Out.Line(current == Count, previous == current, current.Equals((Action)Count), (EventHandler)Handle == Handle, Even(n), (Func<int, bool>)Even == Even);
            previous = current;

            void Count() => n++;

            void Handle(object? sender, EventArgs e) => Count();

            static bool Even(int x) => x == 0 || Odd(x - 1);

            static bool Odd(int x) => x != 0 && Even(x - 1);
        }

        Out.Line(Button.GetStatic() == Button.GetStatic(), button.GetInstance() == button.GetInstance(), button.GetInstance() == new Button().GetInstance(),
            button.GetIndirect() == button.GetIndirect(), Button.GetCounter() == Button.GetCounter());

        static void Unrelated()
        {
        }
    }

    private sealed class Button
    {
        private int _calls;

        private event Action? Clicked;

        public void Attach(int id)
        {
            int handled = 0;
            Clicked += OnClicked;
            Clicked += Once;
            Raise();
            Clicked -= OnClicked;
            Clicked -= Once;
            Out.Line(id, handled, _calls, Clicked?.GetInvocationList().Length);

            void OnClicked() => handled++;

            void Once()
            {
                Clicked -= Once;
                _calls++;
            }
        }

        public void Raise() => Clicked?.Invoke();

        public static Action GetStatic()
        {
            return Target;

            static void Target()
            {
            }
        }

        public Action GetInstance()
        {
            return Target;

            void Target() => _calls++;
        }

        public Action GetIndirect()
        {
            return Outer;

            void Outer() => Inner(3);

            void Inner(int depth)
            {
                if (depth > 0)
                {
                    Inner(depth - 1);
                    Raise();
                }
            }
        }

        public static Func<int> GetCounter()
        {
            int count = 0;
            return Next;

            int Next() => count++;
        }
    }

    /// <summary>`x.Method` の形で拡張メソッドをデリゲートにすると、x が最初の引数として渡される。</summary>
    public static void ExtensionMethodGroups()
    {
        IEnumerable<int> items = [3, 1, 2];
        Func<int> first = items.First;
        Func<int, bool> contains = items.Contains;
        Func<IEnumerable<int>, int> asStatic = Enumerable.Max;
        Action consume = items.Consume;
        consume();
        Out.Line(first(), contains(2), contains(5), asStatic(items), new[] { 1, 5, 3 }.Where(items.Contains).Count());
        Action failing = ((IEnumerable<int>?)null)!.Consume;
        try
        {
            failing();
        }
        catch (ArgumentNullException e)
        {
            Out.Line(e.ParamName);
        }
    }

    private static void Consume<T>(this IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Out.Line(source.Count(), typeof(T).Name);
    }

    /// <summary>ラムダだけを区別して扱うライブラリは、名前に &lt; が含まれるかどうかで見分ける。</summary>
    public static void Names()
    {
        int captured = 1;
        new Named().Show();
        Describe<Func<int>>(() => captured);
        Describe<Action<string, int>>((_, _) => captured++);
        Describe<Func<int, int>>(static x => x);
        Describe<Func<string>>("text".Trim);
    }

    private delegate int Parser(string text, out int value);

    /// <summary>引数をリフレクションで割り当てるライブラリのために、Method の引数が元のラムダと同じに見えること。</summary>
    public static void Signatures()
    {
        int captured = 1;
        new Named().ShowSignatures();
        ShowSignature<Func<int, int>>(amount => captured += amount);
        ShowSignature<Func<int, int>>(static amount => amount);
        ShowSignature<Action<int, string>>(delegate { });
        ShowSignature<Func<int, int, int>>((_, _) => captured);
        ShowSignature<Func<int, int, int, int, int, int>>((a, b, c, d, e) => a + b + c + d + e + captured);
        ShowSignature<Parser>((string text, out int value) => value = text.Length + captured);
        ShowSignature<Func<int, string, string>>(Local);
        string Local(int number, string? text) => $"{number}{text}{captured}";
    }

    private static void ShowSignature<T>(T handler) where T : Delegate
        => Out.Line(handler.Method.GetParameters().Select(x => $"{x.Position} {x.ParameterType.Name} {x.Name} {x.IsOut} {x.HasDefaultValue}"));

    private static void Describe<T>(T handler) where T : Delegate
        => Out.Line(handler.Method.Name.Contains('<'), handler.Method.IsDefined(typeof(CompilerGeneratedAttribute), false) || handler.Method.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute), false));

    private sealed class Named
    {
        private int _value = 1;

        public void Show()
        {
            Describe<Func<int>>(() => _value);
            Describe<Action<int>>(x => _value = x);
        }

        public void ShowSignatures()
        {
            ShowSignature<Func<int, int>>(amount => _value += amount);
            ShowSignature<Action<int, string?>>((count, name) => _value = count + name!.Length);
            ShowSignature<Func<int, int>>(Local);
            int Local(int offset) => _value + offset;
        }
    }

    /// <summary>窓口を用意できないものは、メソッドごとネイティブで動く。</summary>
    public static void Unsupported()
    {
        Func<string, string> typed = name => name + "!";
        Show(typed, "a");
        Show((int id) => new { id }, 3);
    }
}
