using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Cslive.Ir;

/// <summary>
/// IR に現れる文字列 (型名など) の表。同じ文字列が多くのメソッドに現れるので、アセンブリごとに 1 つだけ持ち、IR には番号を書く。
/// 番号は後から変わらないので、一部のメソッドだけを変換し直しても、ほかのメソッドの IR はそのまま使える。
/// </summary>
internal sealed class IrStrings
{
    private const byte Utf8 = 0;
    private const byte Utf16 = 1;

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ConcurrentDictionary<string, int> _indexes;
    private readonly List<ReadOnlyMemory<byte>> _encoded;

    public IrStrings() => (_indexes, _encoded) = (new(StringComparer.Ordinal), []);

    /// <summary>前回の表を引き継ぐ。</summary>
    public IrStrings(IrFile file)
    {
        _indexes = new(concurrencyLevel: -1, file.StringCount, StringComparer.Ordinal);
        _encoded = new(file.StringCount);
        for (int i = 0; i < file.StringCount; i++)
        {
            _indexes[file.GetString(i)] = i;
            _encoded.Add(file.GetStringBytes(i));
        }
    }

    public int GetIndex(string text)
    {
        text = LocalTokens.TrimPadding(text);
        if (_indexes.TryGetValue(text, out int index))
        {
            return index;
        }

        byte[] encoded = Encode(text);
        lock (_encoded)
        {
            if (!_indexes.TryGetValue(text, out index))
            {
                index = _encoded.Count;
                _encoded.Add(encoded);
                _indexes[text] = index;
            }

            return index;
        }
    }

    /// <summary>番号順に並べた、ファイルに書く形の文字列。</summary>
    public ReadOnlyMemory<byte>[] ToArray()
    {
        lock (_encoded)
        {
            return [.. _encoded];
        }
    }

    public static string Decode(ReadOnlySpan<byte> bytes)
        => bytes[0] == Utf8 ? s_utf8.GetString(bytes[1..]) : new string(MemoryMarshal.Cast<byte, char>(bytes[1..].ToArray()));

    private static byte[] Encode(string text)
    {
        try
        {
            var bytes = new byte[1 + s_utf8.GetByteCount(text)];
            bytes[0] = Utf8;
            s_utf8.GetBytes(text, bytes.AsSpan(1));
            return bytes;
        }
        catch (EncoderFallbackException)
        {
            // 不正なサロゲートを含む文字列リテラルは、UTF-8 にすると壊れる
            return [Utf16, .. MemoryMarshal.AsBytes(text.AsSpan())];
        }
    }
}
