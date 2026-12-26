using System.Buffers.Binary;

namespace Cslive.Ir;

/// <summary>
/// 1 つのアセンブリの IR をまとめたファイルの形式。先頭に各メソッドの位置の表があり、メソッドの番号で引ける。
/// </summary>
internal static class IrFile
{
    public const string Extension = ".cslive";

    private const int Magic = 0x52495343;

    public static byte[] Write(IReadOnlyList<byte[]> functions)
    {
        int header = 4 * (functions.Count + 3);
        var data = new byte[header + functions.Sum(x => x.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(data, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), functions.Count);
        int offset = header;
        for (int i = 0; i < functions.Count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + (4 * i)), offset);
            functions[i].CopyTo(data, offset);
            offset += functions[i].Length;
        }

        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + (4 * functions.Count)), offset);
        return data;
    }

    /// <returns>各メソッドの先頭の位置。最後の要素は末尾の位置。</returns>
    public static (int[] Offsets, int Count) ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || BinaryPrimitives.ReadInt32LittleEndian(data) != Magic)
        {
            throw new InvalidDataException("cslive の IR ファイルではありません。");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var offsets = new int[count + 1];
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(8 + (4 * i))..]);
        }

        return (offsets, count);
    }
}
