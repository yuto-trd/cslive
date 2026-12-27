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

    public IrFile(byte[] data)
    {
        if (data.Length < HeaderLength || ReadInt32(data, 0) != Magic)
        {
            throw new InvalidDataException("Not a cslive IR file.");
        }

        _data = data;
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
    public string GetString(int index) => _strings[index] ??= IrStrings.Decode(GetStringBytes(index).Span);

    public ReadOnlyMemory<byte> GetStringBytes(int index) => GetEntry(HeaderLength + (4 * (FunctionCount + 1 + index)));

    private ReadOnlyMemory<byte> GetEntry(int position)
    {
        int start = ReadInt32(_data, position);
        return _data.AsMemory(start, ReadInt32(_data, position + 4) - start);
    }

    private static int ReadInt32(byte[] data, int position) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));

    private static void WriteInt32(byte[] data, int position, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(position), value);
}
