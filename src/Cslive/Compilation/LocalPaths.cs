using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Cslive.Ir;

namespace Cslive.Compilation;

/// <summary>
/// worktree ごとに違う値 (ソースとワークスペースの絶対パス、コミットの番号) と、変換結果に書く目印との対応。
/// </summary>
/// <param name="Root">ソースの一番上のフォルダー。</param>
/// <param name="Workspace">キャッシュのフォルダー。MSBuild が生成したソースなどがある。</param>
/// <param name="Revision">アセンブリの情報に書かれるコミットの番号。なければ空。</param>
/// <param name="UsesTokens">変換結果に目印を書くか。書かなければ、結果はこの worktree だけのものになる。</param>
internal sealed record LocalPaths(string Root, string Workspace, string Revision, bool UsesTokens)
{
    private const string TokenPrefix = "<cslive:";
    private static readonly byte[] s_utf8Prefix = Encoding.UTF8.GetBytes(TokenPrefix);
    private static readonly byte[] s_utf16Prefix = Encoding.Unicode.GetBytes(TokenPrefix);

    private readonly (string Actual, string Token)[] _paths = CreatePaths(Root, Workspace);

    // 長いパスは、目印を書いた場所に収まらない
    public bool UsesTokens { get; } = UsesTokens && Encoding.UTF8.GetByteCount(Root) <= LocalTokens.PaddedLength && Encoding.UTF8.GetByteCount(Workspace) <= LocalTokens.PaddedLength;

    public string Revision { get; } = Revision.Length == LocalTokens.RevisionLength ? Revision : "";

    /// <summary>Roslyn が PDB などにパスを書くときの置き換え。</summary>
    public ImmutableArray<KeyValuePair<string, string>> PathMap => UsesTokens
        ? [new(Workspace, LocalTokens.PaddedWorkspace), new(Root, LocalTokens.PaddedSourceRoot)]
        : [];

    /// <summary>この worktree でしか使えない値を表す文字列。</summary>
    public string Key => $"{Root}\n{Workspace}\n{Revision}";

    /// <summary>文字列の中の絶対パスを目印に置き換える。</summary>
    public string Normalize(string text)
    {
        foreach ((string actual, string token) in _paths)
        {
            text = text.Replace(actual, token, StringComparison.Ordinal);
        }

        return text;
    }

    public string Restore(string text)
    {
        foreach ((string actual, string token) in _paths)
        {
            text = text.Replace(token, actual, StringComparison.Ordinal);
        }

        return text;
    }

    public string HideRevision(string text)
        => UsesTokens && Revision.Length > 0 ? text.Replace(Revision, LocalTokens.Revision, StringComparison.Ordinal) : text;

    /// <summary>MSBuild が生成したファイルか。中身には、この worktree だけの値が含まれることがある。</summary>
    public bool IsGenerated(string path) => PathUtility.IsUnder(path, Workspace);

    /// <summary>アセンブリや IR に、目印に置き換えられなかった絶対パスが残っているか。</summary>
    public bool IsLocal(ReadOnlySpan<byte> content)
        => Contains(content, Root) || Contains(content, Workspace);

    public bool IsLocal(string text) => text.Contains(Root, StringComparison.Ordinal) || text.Contains(Workspace, StringComparison.Ordinal);

    /// <summary>PDB のソースファイルの一覧に、目印に置き換えられなかった絶対パスが残っているか。</summary>
    public bool HasLocalDocuments(byte[] symbols)
    {
        using MetadataReaderProvider provider = MetadataReaderProvider.FromPortablePdbImage([.. symbols]);
        MetadataReader reader = provider.GetMetadataReader();
        return reader.Documents.Any(x => reader.GetString(reader.GetDocument(x).Name) is var name
            && (PathUtility.IsUnder(name, Root) || PathUtility.IsUnder(name, Workspace)));
    }

    /// <summary>
    /// アセンブリの中の目印を、大きさを変えずに実際の値へ戻す。
    /// パスが書かれるのは、CallerFilePath を受け取るメソッドの呼び出し (ldstr) と、属性の引数だけ。
    /// </summary>
    /// <returns>書き換えたら true。</returns>
    public bool RestoreAssembly(byte[] assembly)
    {
        bool isRestored = RestoreRevision(assembly);
        if (assembly.AsSpan().IndexOf(s_utf16Prefix) >= 0)
        {
            foreach ((int offset, int length) in GetHeapEntries(assembly, HeapIndex.UserString))
            {
                // 最後の 1 バイトは、記号などを含むかどうかの印。目印には「-」が含まれるので必ず付いていて、そのままでよい
                string text = Encoding.Unicode.GetString(assembly, offset, length - 1);
                if (RestorePadded(text) is var actual && actual != text)
                {
                    WriteEntry(assembly, offset, length, [.. Encoding.Unicode.GetBytes(actual), assembly[offset + length - 1]]);
                    isRestored = true;
                }
            }
        }

        if (assembly.AsSpan().IndexOf(s_utf8Prefix) >= 0)
        {
            foreach ((int offset, int length) in GetHeapEntries(assembly, HeapIndex.Blob))
            {
                if (RestoreArguments(assembly.AsSpan(offset, length)) is { } content)
                {
                    WriteEntry(assembly, offset, length, content);
                    isRestored = true;
                }
            }
        }

        return isRestored;
    }

    /// <summary>PDB の中の目印を、大きさを変えずに実際のパスへ戻す。</summary>
    /// <returns>書き換えたら true。</returns>
    public bool RestoreSymbols(byte[] symbols)
    {
        // ソースファイルのパスは、区切り文字で分けた部分ごとに保存されている。目印は必ず 1 つの部分になる
        bool isRestored = false;
        foreach ((string token, string actual) in new[] { (LocalTokens.PaddedSourceRoot, Root), (LocalTokens.PaddedWorkspace, Workspace) })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(token);
            for (int start = symbols.AsSpan().IndexOf(bytes); start >= 0;)
            {
                WriteEntry(symbols, start, bytes.Length, Encoding.UTF8.GetBytes(actual));
                isRestored = true;
                int next = symbols.AsSpan(start + 1).IndexOf(bytes);
                start = next < 0 ? -1 : start + 1 + next;
            }
        }

        return isRestored;
    }

    private bool RestoreRevision(byte[] assembly)
    {
        bool isRestored = false;
        foreach (Encoding encoding in (Encoding[])[Encoding.UTF8, Encoding.Unicode])
        {
            byte[] token = encoding.GetBytes(LocalTokens.Revision);
            for (int start = assembly.AsSpan().IndexOf(token); Revision.Length > 0 && start >= 0; start = assembly.AsSpan().IndexOf(token))
            {
                encoding.GetBytes(Revision).CopyTo(assembly, start);
                isRestored = true;
            }
        }

        return isRestored;
    }

    /// <summary>属性の引数の並びの中で、目印から始まる文字列を実際のパスに戻す。</summary>
    /// <returns>目印がなければ null。</returns>
    private byte[]? RestoreArguments(ReadOnlySpan<byte> arguments)
    {
        List<byte>? result = null;
        for (int start = arguments.IndexOf(s_utf8Prefix); start >= 0; start = arguments.IndexOf(s_utf8Prefix))
        {
            // 文字列の前に長さが書かれている。余白があるので、必ず 2 バイトで表される長さになる
            int length = start < 2 ? 0 : ((arguments[start - 2] & 0x3F) << 8) | arguments[start - 1];
            if (length < LocalTokens.PaddedLength || start + length > arguments.Length)
            {
                break;
            }

            var text = new BlobBuilder();
            text.WriteSerializedString(RestorePadded(Encoding.UTF8.GetString(arguments.Slice(start, length))));
            result ??= [];
            result.AddRange(arguments[..(start - 2)]);
            result.AddRange(text.ToArray());
            arguments = arguments[(start + length)..];
        }

        result?.AddRange(arguments);
        return result is null ? null : [.. result];
    }

    private string RestorePadded(string text) => text
        .Replace(LocalTokens.PaddedSourceRoot, Root, StringComparison.Ordinal)
        .Replace(LocalTokens.PaddedWorkspace, Workspace, StringComparison.Ordinal);

    /// <summary>メタデータのヒープの 1 項目を、より短い内容に書き換える。余った部分はどこからも参照されなくなる。</summary>
    private static void WriteEntry(byte[] data, int offset, int length, byte[] content)
    {
        int start = offset - GetPrefixLength(length);
        Array.Clear(data, start, offset + length - start);
        var prefix = new BlobBuilder();
        prefix.WriteCompressedInteger(content.Length);
        prefix.WriteBytes(content);
        prefix.ToArray().CopyTo(data, start);
    }

    private static int GetPrefixLength(int length) => length < 0x80 ? 1 : length < 0x4000 ? 2 : 4;

    /// <summary>メタデータのヒープの各項目の、ファイルの中での位置。</summary>
    private static List<(int Offset, int Length)> GetHeapEntries(byte[] assembly, HeapIndex heap)
    {
        using var pe = new PEReader(new MemoryStream(assembly));
        MetadataReader reader = pe.GetMetadataReader();
        int position = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(heap);
        int end = position + reader.GetHeapSize(heap);
        List<(int, int)> result = [];
        while (position < end)
        {
            int first = assembly[position];
            (int length, int prefix) = first < 0x80 ? (first, 1)
                : first < 0xC0 ? (((first & 0x3F) << 8) | assembly[position + 1], 2)
                : (((first & 0x1F) << 24) | (assembly[position + 1] << 16) | (assembly[position + 2] << 8) | assembly[position + 3], 4);
            position += prefix;
            if (length > 0)
            {
                result.Add((position, length));
            }

            position += length;
        }

        return result;
    }

    private static bool Contains(ReadOnlySpan<byte> content, string text)
        => content.IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || content.IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;

    private static (string, string)[] CreatePaths(string root, string workspace)
    {
        char separator = Path.DirectorySeparatorChar;
        List<(string, string)> paths =
        [
            (workspace + separator, LocalTokens.PaddedWorkspace + separator),
            (root + separator, LocalTokens.PaddedSourceRoot + separator),
        ];
        if (separator == '\\')
        {
            // .editorconfig の形式のファイルでは、Windows でも / で区切られる
            paths.AddRange([.. paths.Select(x => (x.Item1.Replace('\\', '/'), x.Item2.Replace('\\', '/')))]);
        }

        return [.. paths];
    }
}
