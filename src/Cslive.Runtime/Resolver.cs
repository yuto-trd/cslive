using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>
/// ジェネリックな型やメソッドの中で、型引数が実際に何になっているか。
/// 解釈用のノードは型引数の組ごとに作るので、実行時の型は常に確定している。
/// </summary>
[StackTraceHidden]
internal sealed class TypeContext(Assembly module, Type[] typeArguments, Type[] methodArguments)
{
    // 型引数を含まない名前は、同じアセンブリの中なら、どの関数から見ても同じ型になる。
    // 別々の AssemblyLoadContext に読み込まれた、名前が同じアセンブリもあるので、全体では共有できない
    private static readonly ConditionalWeakTable<Assembly, ConcurrentDictionary<string, Type>> s_closedTypes = new();

    private readonly ConcurrentDictionary<string, Type> _closedTypes = s_closedTypes.GetValue(module, static _ => new(StringComparer.Ordinal));
    private readonly ConcurrentDictionary<string, Type> _types = new(StringComparer.Ordinal);

    public Assembly Module { get; } = module;

    public Type[] TypeArguments { get; } = typeArguments;

    public Type[] MethodArguments { get; } = methodArguments;

    /// <summary>
    /// 型名を実際の型にする。書式は次のとおり。
    /// `[アセンブリ]名前空間.外側+内側`、型引数は `⟨a¦b⟩`、配列は `[]` や `[,]`、参照渡しは `&amp;`、
    /// 型引数の参照は `!0` (型) と `!!0` (メソッド)、匿名型は `⦃名前:型¦名前:型⦄`。
    /// </summary>
    public Type GetType(string name) => (name.Contains('!') ? _types : _closedTypes).GetOrAdd(name, static (name, context) =>
    {
        ReadOnlySpan<char> text = name;
        return context.Parse(ref text);
    }, this);

    public Type[] GetTypes(string[] names) => Array.ConvertAll(names, GetType);

    private Type Parse(ref ReadOnlySpan<char> text)
    {
        Type type;
        if (text.StartsWith("!!"))
        {
            text = text[2..];
            type = MethodArguments[ParseNumber(ref text)];
        }
        else if (text[0] == '!')
        {
            text = text[1..];
            type = TypeArguments[ParseNumber(ref text)];
        }
        else if (text[0] == '⦃')
        {
            type = ParseAnonymous(ref text);
        }
        else
        {
            type = ParseNamed(ref text);
        }

        while (text.Length > 0 && text[0] is '[' or '&')
        {
            if (text[0] == '&')
            {
                text = text[1..];
                type = type.MakeByRefType();
                continue;
            }

            int rank = text.IndexOf(']');
            text = text[(rank + 1)..];
            type = rank == 1 ? type.MakeArrayType() : type.MakeArrayType(rank);
        }

        return type;
    }

    private Type ParseNamed(ref ReadOnlySpan<char> text)
    {
        int close = text.IndexOf(']');
        string assembly = text[1..close].ToString();
        text = text[(close + 1)..];
        int end = text.IndexOfAny("⟨⟩¦⦄[&");
        string name = (end < 0 ? text : text[..end]).ToString();
        text = end < 0 ? default : text[end..];

        Type definition = LoadAssembly(assembly).GetType(name, throwOnError: true)!;
        if (text.Length == 0 || text[0] != '⟨')
        {
            return definition;
        }

        List<Type> arguments = [];
        do
        {
            text = text[1..];
            arguments.Add(Parse(ref text));
        }
        while (text[0] == '¦');

        text = text[1..];
        return definition.MakeGenericType([.. arguments]);
    }

    private Type ParseAnonymous(ref ReadOnlySpan<char> text)
    {
        List<string> names = [];
        List<Type> types = [];
        do
        {
            text = text[1..];
            if (text[0] == '⦄')
            {
                break;
            }

            int colon = text.IndexOf(':');
            names.Add(text[..colon].ToString());
            text = text[(colon + 1)..];
            types.Add(Parse(ref text));
        }
        while (text[0] == '¦');

        text = text[1..];
        return AnonymousTypes.Get([.. names], [.. types]);
    }

    private Assembly LoadAssembly(string name)
        => name == Module.GetName().Name
            ? Module
            : (AssemblyLoadContext.GetLoadContext(Module) ?? AssemblyLoadContext.Default).LoadFromAssemblyName(new AssemblyName(name));

    private static int ParseNumber(ref ReadOnlySpan<char> text)
    {
        int length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length]))
        {
            length++;
        }

        int number = int.Parse(text[..length]);
        text = text[length..];
        return number;
    }
}

/// <summary>IR に書かれた名前から、リフレクションのメンバーを探す。</summary>
[StackTraceHidden]
internal static class MemberResolver
{
    public const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static readonly TypeCache<ConcurrentDictionary<string, FieldInfo>> s_fields = new(static _ => new());

    public static FieldInfo GetField(Type type, string name) => s_fields.Get(type).GetOrAdd(name, static (name, type) =>
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            if (current.GetField(name, All | BindingFlags.DeclaredOnly) is { } field)
            {
                return field;
            }
        }

        throw new MissingFieldException(type.FullName, name);
    }, type);

    public static MethodBase GetMethod(MethodRef reference, TypeContext context)
    {
        Type type = context.GetType(reference.DeclaringType);
        Type definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        MethodBase method = Find(definition, reference, context.Module)
            ?? throw new MissingMethodException(type.FullName, reference.Name);

        if (type.IsGenericType && method.DeclaringType!.IsGenericTypeDefinition)
        {
            Type declaring = method.DeclaringType == definition ? type : FindBase(type, method.DeclaringType);
            method = MethodBase.GetMethodFromHandle(method.MethodHandle, declaring.TypeHandle)!;
        }

        return reference.TypeArguments.Length > 0
            ? ((MethodInfo)method).MakeGenericMethod(context.GetTypes(reference.TypeArguments))
            : method;
    }

    /// <summary>静的抽象メンバーなど、インターフェイスのメソッドに対応する実装を探す。</summary>
    public static MethodInfo GetImplementation(Type type, MethodInfo method)
    {
        Type declaring = method.DeclaringType!;
        if (!declaring.IsInterface)
        {
            return method;
        }

        // 型引数がインターフェイスで、それ自身が静的抽象メンバーを実装している。リフレクションでは対応を調べられない
        if (type.IsInterface)
        {
            return CreateConstrainedCall(type, method);
        }

        InterfaceMapping map = type.GetInterfaceMap(declaring);
        MethodInfo definition = method.IsGenericMethod ? method.GetGenericMethodDefinition() : method;
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i].MethodHandle == definition.MethodHandle)
            {
                MethodInfo target = map.TargetMethods[i];
                return method.IsGenericMethod ? target.MakeGenericMethod(method.GetGenericArguments()) : target;
            }
        }

        return method;
    }

    /// <summary>型を指定して静的抽象メンバーを呼び出すだけのメソッド。どの実装になるかは CLR が決める。</summary>
    private static DynamicMethod CreateConstrainedCall(Type type, MethodInfo method)
    {
        Type[] parameters = Array.ConvertAll(method.GetParameters(), x => x.ParameterType);
        var call = new DynamicMethod(Emitter.InternalPrefix + "constrained", method.ReturnType, parameters, typeof(MemberResolver).Module, skipVisibility: true);
        ILGenerator il = call.GetILGenerator();
        for (int i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i);
        }

        il.Emit(OpCodes.Constrained, type);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Ret);
        return call;
    }

    private static MethodBase? Find(Type definition, MethodRef reference, Assembly module)
    {
        // 参照アセンブリでは派生型に宣言されていても、実装では基底型にあることがある
        for (Type? current = definition; current is not null; current = current.BaseType)
        {
            Type searched = current.IsGenericType ? current.GetGenericTypeDefinition() : current;
            IEnumerable<MethodBase> candidates = reference.Name is ".ctor" or ".cctor"
                ? searched.GetConstructors(All | BindingFlags.DeclaredOnly)
                : searched.GetMember(reference.Name, MemberTypes.Method, All | BindingFlags.DeclaredOnly).Cast<MethodBase>();
            foreach (MethodBase candidate in candidates)
            {
                if (candidate.Name == reference.Name && Matches(candidate, searched, reference, module))
                {
                    return candidate;
                }
            }

            if (reference.Name == ".ctor")
            {
                break;
            }
        }

        return definition.IsInterface
            ? definition.GetInterfaces().Select(x => Find(x, reference, module)).FirstOrDefault(x => x is not null)
            : null;
    }

    private static bool Matches(MethodBase candidate, Type definition, MethodRef reference, Assembly module)
    {
        ParameterInfo[] parameters = candidate.GetParameters();
        if (parameters.Length != reference.ParameterTypes.Length
            || (candidate.IsGenericMethodDefinition ? candidate.GetGenericArguments().Length : 0) != reference.TypeArguments.Length)
        {
            return false;
        }

        var open = new TypeContext(
            module,
            definition.IsGenericTypeDefinition ? definition.GetGenericArguments() : [],
            candidate.IsGenericMethodDefinition ? candidate.GetGenericArguments() : []);
        try
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType != open.GetType(reference.ParameterTypes[i]))
                {
                    return false;
                }
            }

            return reference.ReturnType.Length == 0 || ((MethodInfo)candidate).ReturnType == open.GetType(reference.ReturnType);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException)
        {
            // 型引数の数や制約が違う、別のオーバーロード
            return false;
        }
    }

    private static Type FindBase(Type type, Type definition)
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == definition)
            {
                return current;
            }
        }

        return type.GetInterfaces().First(x => x.IsGenericType && x.GetGenericTypeDefinition() == definition);
    }
}
