using System.ComponentModel;
using System.Reflection;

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

    /// <summary>窓口を用意できないものは、メソッドごとネイティブで動く。</summary>
    public static void Unsupported()
    {
        Func<string, string> typed = name => name + "!";
        Show(typed, "a");
        Show((int id) => new { id }, 3);
    }
}
