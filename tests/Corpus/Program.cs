using System.Reflection;

namespace Corpus;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        foreach (Type type in typeof(Program).Assembly.GetTypes().Where(x => x.IsDefined(typeof(CorpusAttribute))).OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (args.Length > 0 && !args.Contains(type.Name))
            {
                continue;
            }

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (method.GetParameters().Length > 0 || method.IsGenericMethod || method.IsSpecialName)
                {
                    continue;
                }

                // JIT の有無や、途中からの切り替えで結果が変わらないことを確かめるため、2 回ずつ実行する
                for (int i = 0; i < 2; i++)
                {
                    Console.WriteLine($"== {type.Name}.{method.Name}");
                    try
                    {
                        object? result = method.Invoke(null, null);
                        if (result is Task task)
                        {
                            await task;
                        }
                    }
                    catch (Exception e)
                    {
                        Exception actual = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                        Console.WriteLine($"!! {actual.GetType().Name}: {actual.Message}");
                    }
                }
            }
        }

        return 42;
    }
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class CorpusAttribute : Attribute;

public static class Out
{
    public static void Line(params object?[] values)
        => Console.WriteLine(string.Join(" | ", values.Select(Format)));

    public static string Format(object? value) => value switch
    {
        null => "null",
        string text => $"\"{text}\"",
        char c => $"'{c}'",
        float f => f.ToString("R") + "f",
        double d => d.ToString("R") + "d",
        decimal m => m + "m",
        bool or int or long or uint or ulong or byte or sbyte or short or ushort or Enum => $"{value}:{value.GetType().Name}",
        System.Collections.IEnumerable sequence => "[" + string.Join(", ", sequence.Cast<object?>().Select(Format)) + "]",
        _ => value.ToString() ?? "",
    };
}
