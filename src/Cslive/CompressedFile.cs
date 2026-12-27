using System.IO.Compression;

namespace Cslive;

/// <summary>次の変換のためだけに残しておくデータ。似た内容の繰り返しが多く、軽い圧縮でも数分の一になる。</summary>
internal static class CompressedFile
{
    public static BinaryReader Read(string path)
    {
        var content = new MemoryStream();
        using (var stream = new DeflateStream(new MemoryStream(File.ReadAllBytes(path)), CompressionMode.Decompress))
        {
            stream.CopyTo(content);
        }

        content.Position = 0;
        return new BinaryReader(content);
    }

    /// <summary>途中で強制終了しても壊れたファイルが残らないように、別名で書いてから置き換える。</summary>
    public static void Write(string path, Action<BinaryWriter> write)
    {
        var content = new MemoryStream();
        using (var writer = new BinaryWriter(content, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            write(writer);
        }

        string temporary = path + ".tmp";
        using (var stream = new DeflateStream(File.Create(temporary), CompressionLevel.Fastest))
        {
            stream.Write(content.GetBuffer(), 0, (int)content.Length);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
