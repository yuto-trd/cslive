using System.Buffers.Binary;

namespace Cslive.Ir;

/// <summary>
/// 1 つのアセンブリの IR をまとめたファイル。メソッドは番号で引ける。
/// 先頭から、目印、メソッドの数、文字列の数、それぞれの位置の表 (最後の要素は末尾の位置)、文字列、メソッドの順に並ぶ。
/// </summary>
internal sealed class IrFile
{
    public const string Extension = ".cslive";

    private const int Magic = 0x32495343;
    private const int HeaderLength = 12;

    private readonly byte[] _data;
    private readonly string?[] _strings;
    private readonly Func<string, string>? _restore;

    /// <param name="restore">文字列の中の目印 (<see cref="LocalTokens"/>) を実際の値に戻す処理。目印のまま扱うなら null。</param>
    public IrFile(byte[] data, Func<string, string>? restore = null)
    {
        if (data.Length < HeaderLength || ReadInt32(data, 0) != Magic)
        {
            throw new InvalidDataException("Not a cslive IR file.");
        }

        _data = data;
        _restore = restore;
        FunctionCount = ReadInt32(data, 4);
        _strings = new string?[ReadInt32(data, 8)];
    }

    public int FunctionCount { get; }

    public int StringCount => _strings.Length;

    public static byte[] Write(ReadOnlyMemory<byte>[] functions, IrStrings strings)
    {
        ReadOnlyMemory<byte>[] texts = strings.ToArray();
        int offset = HeaderLength + (4 * (functions.Length + 1 + texts.Length + 1));
        var data = new byte[offset + texts.Sum(x => x.Length) + functions.Sum(x => x.Length)];
        WriteInt32(data, 0, Magic);
        WriteInt32(data, 4, functions.Length);
        WriteInt32(data, 8, texts.Length);
        Append(texts, HeaderLength + (4 * (functions.Length + 1)));
        Append(functions, HeaderLength);
        return data;

        void Append(ReadOnlyMemory<byte>[] contents, int entry)
        {
            foreach (ReadOnlyMemory<byte> content in contents)
            {
                WriteInt32(data, entry, offset);
                entry += 4;
                content.Span.CopyTo(data.AsSpan(offset));
                offset += content.Length;
            }

            WriteInt32(data, entry, offset);
        }
    }

    /// <returns>メソッドの IR。解釈実行の対象にならないものは空。</returns>
    public ReadOnlyMemory<byte> GetBytes(int id) => GetEntry(HeaderLength + (4 * id));

    public IrNode GetFunction(int id) => IrSerializer.Read(GetBytes(id), this);

    /// <summary>実際に使うのは一部だけなので、必要になってから読み解く。</summary>
    public string GetString(int index) => _strings[index] ??= Decode(index);

    public ReadOnlyMemory<byte> GetStringBytes(int index) => GetEntry(HeaderLength + (4 * (FunctionCount + 1 + index)));

    /// <summary>内容が変わったメソッドの番号。</summary>
    /// <param name="other">同じ宣言から作られた、新しいファイル。</param>
    public HashSet<int> FindChanges(IrFile other)
    {
        if (other.FunctionCount != FunctionCount)
        {
            throw new InvalidDataException("The declarations have changed.");
        }

        // 文字列の表は、普通は後ろに追加されるだけなので、番号の意味は変わらない
        bool sharesStrings = other.StringCount >= StringCount
            && Enumerable.Range(0, StringCount).All(x => GetStringBytes(x).Span.SequenceEqual(other.GetStringBytes(x).Span));
        HashSet<int> changed = [];
        for (int id = 0; id < FunctionCount; id++)
        {
            ReadOnlySpan<byte> before = GetBytes(id).Span;
            ReadOnlySpan<byte> after = other.GetBytes(id).Span;
            if (before.IsEmpty != after.IsEmpty)
            {
                throw new InvalidDataException("The declarations have changed.");
            }

            if (!before.IsEmpty && !(sharesStrings && before.SequenceEqual(after)))
            {
                changed.Add(id);
            }
        }

        return changed;
    }

    private string Decode(int index)
    {
        string text = IrStrings.Decode(GetStringBytes(index).Span);
        return _restore is null ? text : _restore(text);
    }

    private ReadOnlyMemory<byte> GetEntry(int position)
    {
        int start = ReadInt32(_data, position);
        return _data.AsMemory(start, ReadInt32(_data, position + 4) - start);
    }

    private static int ReadInt32(byte[] data, int position) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));

    private static void WriteInt32(byte[] data, int position, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(position), value);
}
