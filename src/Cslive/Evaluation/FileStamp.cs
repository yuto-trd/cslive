using System.Security.Cryptography;
using System.Text;

namespace Cslive.Evaluation;

/// <summary>ファイルが変わったかどうかを、中身を読まずに判定するための値。</summary>
internal readonly record struct FileStamp(long Length, long WriteTimeTicks)
{
    public static readonly FileStamp Missing = new(-1, 0);

    public bool Exists => Length >= 0;

    public static FileStamp Get(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks) : Missing;
    }
}

/// <summary>複数の入力をまとめて 1 つのハッシュ値にする。</summary>
internal sealed class Fingerprint : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public Fingerprint Add(string value)
    {
        Span<byte> buffer = stackalloc byte[512];
        int length = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (length <= buffer.Length)
        {
            length = Encoding.UTF8.GetBytes(value, buffer);
            Add(length);
            _hash.AppendData(buffer[..length]);
        }
        else
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Add(bytes.Length);
            _hash.AppendData(bytes);
        }

        return this;
    }

    public Fingerprint Add(long value)
    {
        _hash.AppendData(BitConverter.GetBytes(value));
        return this;
    }

    public Fingerprint AddFile(string path) => AddFile(path, FileStamp.Get(path));

    public Fingerprint AddFile(string path, FileStamp stamp) => Add(path).Add(stamp.Length).Add(stamp.WriteTimeTicks);

    public string ToHexString() => Convert.ToHexStringLower(_hash.GetHashAndReset().AsSpan(0, 16));

    public void Dispose() => _hash.Dispose();
}
