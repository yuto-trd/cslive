using System.Diagnostics;
using System.Reflection;

namespace Cslive.Runtime;

/// <summary>
/// アプリに渡すデリゲートの Method から、元のラムダと同じ引数が見えるようにする。
/// 実際に呼ばれるのは <see cref="Delegates"/> の橋渡しなので、そのままでは引数の名前が違い、エンジンが使う引数も先頭に見えてしまう。
/// </summary>
[StackTraceHidden]
internal static class LambdaParameters
{
    private static readonly FieldInfo? s_position = typeof(ParameterInfo).GetField("PositionImpl", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <param name="method">1 つのラムダのためだけに作った橋渡し。呼び出し方は変わらない。</param>
    /// <param name="names">元の引数の名前。橋渡しの引数のうち、後ろにあるものがこれに対応する。</param>
    public static void Apply(MethodInfo method, string[] names)
    {
        ParameterInfo[] parameters = method.GetParameters();

        // .NET が、一度調べた引数を覚えておくためのフィールド。見つからなければ、橋渡しの引数がそのまま見えるだけになる
        FieldInfo? cache = method.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(x => typeof(ParameterInfo[]).IsAssignableFrom(x.FieldType));
        if (cache is null || parameters.Length < names.Length)
        {
            return;
        }

        int hidden = parameters.Length - names.Length;
        if (cache.FieldType == typeof(ParameterInfo[]))
        {
            cache.SetValue(method, parameters[hidden..].Select((x, i) => (ParameterInfo)new LambdaParameter(x, names[i], i)).ToArray());
        }
        else if (cache.GetValue(method) is ParameterInfo[] cached && cached.Length == parameters.Length)
        {
            // DynamicMethod。独自の型は入れられないが、名前は宣言するときに付けてある
            ParameterInfo[] visible = cached[hidden..];
            for (int i = 0; i < visible.Length; i++)
            {
                s_position?.SetValue(visible[i], i);
            }

            cache.SetValue(method, visible);
        }
    }

    private sealed class LambdaParameter : ParameterInfo
    {
        public LambdaParameter(ParameterInfo source, string name, int position)
        {
            ClassImpl = source.ParameterType;
            MemberImpl = source.Member;
            NameImpl = name;
            PositionImpl = position;
        }

        public override bool HasDefaultValue => false;

        public override object? DefaultValue => DBNull.Value;

        public override object? RawDefaultValue => DBNull.Value;

        public override IList<CustomAttributeData> GetCustomAttributesData() => [];
    }
}
