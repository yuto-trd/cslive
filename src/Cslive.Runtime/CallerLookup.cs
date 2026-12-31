using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;

namespace Cslive.Runtime;

/// <summary>
/// <see cref="Assembly.GetCallingAssembly"/> を使うメソッドを見つける。リフレクションで呼び出すと、呼び出し元が標準ライブラリになってしまうので、
/// 呼び出す側のアセンブリに属するネイティブコードから呼び出す必要がある。
/// </summary>
[StackTraceHidden]
internal static unsafe class CallerLookup
{
    // アセンブリごとの、GetCallingAssembly を指すトークン。ほとんどのアセンブリでは空になる
    private static readonly ConditionalWeakTable<Assembly, int[]> s_tokens = [];

    public static bool IsUsedBy(MethodBase method)
    {
        int[] tokens = method.Module.Assembly is var assembly && assembly == typeof(object).Assembly ? [] : s_tokens.GetValue(assembly, FindTokens);
        if (tokens.Length == 0 || method is DynamicMethod || method.GetMethodBody()?.GetILAsByteArray() is not { } code)
        {
            return false;
        }

        Span<byte> call = stackalloc byte[5];
        call[0] = (byte)OpCodes.Call.Value;
        foreach (int token in tokens)
        {
            BinaryPrimitives.WriteInt32LittleEndian(call[1..], token);
            if (code.AsSpan().IndexOf(call) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int[] FindTokens(Assembly assembly)
    {
        // MetadataReader の読み込みは起動を遅らせるので、名前がどこかに書かれているときだけ使う
        return assembly.TryGetRawMetadata(out byte* start, out int length) && new ReadOnlySpan<byte>(start, length).IndexOf("GetCallingAssembly\0"u8) >= 0
            ? ReadTokens(start, length)
            : [];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int[] ReadTokens(byte* start, int length)
    {
        var reader = new MetadataReader(start, length);
        return [.. reader.MemberReferences
            .Where(x => reader.StringComparer.Equals(reader.GetMemberReference(x).Name, nameof(Assembly.GetCallingAssembly)))
            .Select(x => MetadataTokens.GetToken(x))];
    }
}
