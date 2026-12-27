using System.IO.Enumeration;

namespace Cslive.Evaluation;

/// <summary>
/// フォルダー内のファイル名の一覧を 1 つの値に要約する。
/// csproj の `**/*.cs` のようなワイルドカードの結果は、ファイル名の一覧が同じなら変わらない。
/// そのため、この値が同じ間は MSBuild の評価結果を使い回せる。
/// </summary>
internal static class DirectoryListing
{
    /// <param name="includeSources">`.cs` も含めるか。</param>
    public static long GetHash(string directory, bool recursive, bool includeSources = true)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var names = new FileSystemEnumerable<ulong>(
            directory,
            (ref FileSystemEntry entry) => Hash(entry.Directory[entry.RootDirectory.Length..], entry.FileName),
            CreateOptions(recursive))
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory
                ? !recursive && !IsIgnoredDirectory(ref entry)
                : !IsIgnoredFile(entry.FileName) && (includeSources || !IsSource(entry.FileName)),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsIgnoredDirectory(ref entry),
        };

        // 列挙の順序は保証されないので、順序に依存しない形で合成する
        ulong sum = 0;
        ulong count = 0;
        foreach (ulong hash in names)
        {
            sum += hash;
            count++;
        }

        return (long)(sum ^ (count * 0x9E3779B97F4A7C15));
    }

    /// <summary>フォルダーの中のすべての `.cs`。</summary>
    public static IEnumerable<string> GetSources(string directory) => new FileSystemEnumerable<string>(
        directory, (ref FileSystemEntry entry) => entry.ToFullPath(), CreateOptions(recursive: true))
    {
        ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !IsIgnoredFile(entry.FileName) && IsSource(entry.FileName),
        ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsIgnoredDirectory(ref entry),
    };

    private static EnumerationOptions CreateOptions(bool recursive) => new()
    {
        RecurseSubdirectories = recursive,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
    };

    private static bool IsSource(ReadOnlySpan<char> name) => name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnoredDirectory(ref FileSystemEntry entry)
    {
        ReadOnlySpan<char> name = entry.FileName;
        if (name.StartsWith('.') || name is "node_modules")
        {
            return true;
        }

        // SDK の既定の除外規則と同じく、bin と obj はプロジェクト直下のものだけを無視する
        return name is "bin" or "obj" && entry.Directory.Length == entry.RootDirectory.Length;
    }

    // エディターの一時ファイルで再評価が走らないようにする
    private static bool IsIgnoredFile(ReadOnlySpan<char> name)
        => name.StartsWith('.') && name is not ".editorconfig"
            || name.EndsWith('~')
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".swp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".user", StringComparison.OrdinalIgnoreCase);

    private static ulong Hash(ReadOnlySpan<char> directory, ReadOnlySpan<char> name)
    {
        // FNV-1a。プロセスをまたいで保存するので、実行ごとに変わる string.GetHashCode は使えない
        const ulong Prime = 0x100000001B3;
        ulong hash = 0xCBF29CE484222325;
        foreach (char c in directory)
        {
            hash = (hash ^ c) * Prime;
        }

        hash = (hash ^ '/') * Prime;
        foreach (char c in name)
        {
            hash = (hash ^ c) * Prime;
        }

        return hash;
    }
}
