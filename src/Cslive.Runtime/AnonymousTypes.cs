using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;

namespace Cslive.Runtime;

/// <summary>匿名型の実体。等価比較などはコンパイラが生成するものと同じ規則に従う。</summary>
[StackTraceHidden]
public abstract class AnonymousObject
{
    private FieldInfo[] Fields => AnonymousTypes.GetFields(GetType());

    public override bool Equals(object? obj)
        => obj is AnonymousObject other && other.GetType() == GetType() && Fields.All(x => Equals(x.GetValue(this), x.GetValue(other)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (FieldInfo field in Fields)
        {
            hash.Add(field.GetValue(this));
        }

        return hash.ToHashCode();
    }

    public override string ToString()
    {
        var builder = new StringBuilder("{ ");
        PropertyInfo[] properties = GetType().GetProperties();
        for (int i = 0; i < properties.Length; i++)
        {
            builder.Append(i > 0 ? ", " : "").Append(properties[i].Name).Append(" = ").Append(properties[i].GetValue(this));
        }

        return builder.Append(" }").ToString();
    }
}

/// <summary>`new { X = 1 }` の型は宣言がどこにもないので、必要になった時点で作る。</summary>
[StackTraceHidden]
internal static class AnonymousTypes
{
    private static readonly ConcurrentDictionary<string, Lazy<Type>> s_definitions = new(StringComparer.Ordinal);
    private static readonly TypeCache<FieldInfo[]> s_fields = new(static x => x.GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly));
    private static readonly object s_lock = new();
    private static readonly ModuleBuilder s_module = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("Cslive.Anonymous"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("Cslive.Anonymous");

    public static Type Get(string[] names, Type[] types)
    {
        Type definition = s_definitions.GetOrAdd(string.Join('|', names), _ => new Lazy<Type>(() => Define(names))).Value;
        return names.Length == 0 ? definition : definition.MakeGenericType(types);
    }

    /// <summary>値を持つフィールドを、宣言した順に返す。</summary>
    public static FieldInfo[] GetFields(Type type) => s_fields.Get(type);

    private static Type Define(string[] names)
    {
        lock (s_lock)
        {
            TypeBuilder type = s_module.DefineType(
                $"<>f__AnonymousType{s_definitions.Count}_{string.Join('_', names)}", TypeAttributes.Public | TypeAttributes.Sealed, typeof(AnonymousObject));
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(CompilerGeneratedAttribute).GetConstructor([])!, []));
            GenericTypeParameterBuilder[] parameters = names.Length == 0 ? [] : type.DefineGenericParameters([.. names.Select((_, i) => $"T{i}")]);

            ConstructorBuilder constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, parameters);
            ILGenerator il = constructor.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(AnonymousObject).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [])!);
            for (int i = 0; i < names.Length; i++)
            {
                // シリアライザーなどが値を二重に見つけないように、C# のコンパイラと同じ名前の、非公開のフィールドにする
                FieldBuilder field = type.DefineField($"<{names[i]}>i__Field", parameters[i], FieldAttributes.Private | FieldAttributes.InitOnly);
                constructor.DefineParameter(i + 1, ParameterAttributes.None, names[i]);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg, i + 1);
                il.Emit(OpCodes.Stfld, field);

                MethodBuilder getter = type.DefineMethod(
                    $"get_{names[i]}", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, parameters[i], []);
                ILGenerator body = getter.GetILGenerator();
                body.Emit(OpCodes.Ldarg_0);
                body.Emit(OpCodes.Ldfld, field);
                body.Emit(OpCodes.Ret);
                type.DefineProperty(names[i], PropertyAttributes.None, parameters[i], null).SetGetMethod(getter);
            }

            il.Emit(OpCodes.Ret);
            return type.CreateType();
        }
    }
}
