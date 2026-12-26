using System.Collections.Concurrent;
using Cslive.Interpretation.Incremental;

namespace Cslive.Compilation;

/// <summary>
/// 参照アセンブリに含まれる宣言の一覧。参照元が、前回からどの API が変わったのかを調べるために使う。
/// 参照元がエラーなどで取り残されていることもあるので、古いものもしばらく残しておく。
/// </summary>
internal static class PublicSurfaceStore
{
    private const int MaxCount = 10;

    // 1 つの API の変更を、多数の参照元が同時に調べる。変更の前と後の分だけをメモリに残す
    private const int MaxLoadedCount = 2;
    private static readonly ConcurrentDictionary<string, DeclarationSet?> s_loaded = new(StringComparer.Ordinal);

    public static void Add(string referencePath, string hash, byte[] assembly)
    {
        string path = GetPath(referencePath, hash);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DeclarationSet declarations = MetadataDeclarationReader.Read(assembly);
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            ModuleCache.WriteDeclarations(writer, declarations);
        }

        s_loaded[path] = declarations;
        FileInfo[] files = [.. directory.GetFiles().OrderByDescending(x => x.LastWriteTimeUtc)];
        foreach (FileInfo old in files.Skip(MaxLoadedCount))
        {
            s_loaded.TryRemove(old.FullName, out _);
        }

        foreach (FileInfo old in files.Skip(MaxCount))
        {
            old.Delete();
        }
    }

    /// <returns>残っていなければ null。</returns>
    public static DeclarationSet? Load(string referencePath, string hash) => s_loaded.GetOrAdd(GetPath(referencePath, hash), static path =>
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var reader = new BinaryReader(new MemoryStream(File.ReadAllBytes(path)));
        return ModuleCache.ReadDeclarations(reader);
    });

    private static string GetPath(string referencePath, string hash) => Path.Combine(Path.GetDirectoryName(referencePath)!, "surfaces", hash);
}
