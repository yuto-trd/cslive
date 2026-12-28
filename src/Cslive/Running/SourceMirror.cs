using Cslive.Cli;
using Cslive.Evaluation;

namespace Cslive.Running;

/// <summary>
/// アプリのフォルダーから上にたどったときに、ソースのフォルダーの中身が見えるようにする。
/// 途中のフォルダーを、リポジトリの一番上から `dotnet build` の出力先までと同じ構成で作り、そこに元のフォルダーの中身へのリンクを並べる。
/// `../../../TestData` のように相対パスでたどるコードや、上に向かって .sln を探すコードが動くようになる。
/// </summary>
internal sealed class SourceMirror
{
    // Windows では、長すぎるパスにあるネイティブの DLL を読み込めない。中に置かれるファイルの分を空けておく
    private const int MaxWindowsPathLength = 180;

    // リンクを作れないときに、代わりにコピーするファイルの大きさの上限
    private const long MaxCopyLength = 16 << 20;

    private readonly string _root;
    private readonly string _mirror;
    private readonly string[] _folders;
    private readonly string _copiesFile;
    private bool _usesSymbolicLinks;

    private SourceMirror(string root, string mirror, string[] folders, bool usesSymbolicLinks)
    {
        _root = root;
        _mirror = mirror;
        _folders = folders;
        _copiesFile = Path.GetDirectoryName(mirror) + "-copies.txt";
        _usesSymbolicLinks = usesSymbolicLinks;
        AppDirectory = Path.Combine([mirror, .. folders]);
    }

    /// <summary>アプリを置くフォルダー。</summary>
    public string AppDirectory { get; }

    /// <param name="parent">この中に、リポジトリと同じ名前のフォルダーを作る。</param>
    /// <param name="projectPath">起動対象のプロジェクト。</param>
    /// <param name="outputDirectory">`dotnet build` の出力先。</param>
    /// <returns>出力先がソースの外にあり、上にたどってもソースには着かない場合は null。</returns>
    public static SourceMirror? Create(string parent, string projectPath, string outputDirectory, bool usesSymbolicLinks = true)
    {
        string root = FindRoot(projectPath);
        outputDirectory = Path.TrimEndingDirectorySeparator(outputDirectory);
        if (Path.GetFileName(root) is not { Length: > 0 } name || !PathUtility.IsUnder(outputDirectory, root))
        {
            return null;
        }

        var mirror = new SourceMirror(root, Path.Combine(parent, name), Path.GetRelativePath(root, outputDirectory).Split(Path.DirectorySeparatorChar), usesSymbolicLinks);
        return OperatingSystem.IsWindows() && mirror.AppDirectory.Length > MaxWindowsPathLength ? null : mirror;
    }

    /// <summary>ソースの一番上のフォルダー。Git を使っていなければ、.sln のあるフォルダーを探す。</summary>
    private static string FindRoot(string projectPath)
    {
        string projectDirectory = Path.GetDirectoryName(projectPath)!;
        if (GitWorktree.Find(projectPath) is { } worktree)
        {
            return worktree.Root;
        }

        for (string? directory = projectDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (Directory.EnumerateFiles(directory, "*.sln*").Any(x => Path.GetExtension(x) is ".sln" or ".slnx"))
            {
                return directory;
            }
        }

        return projectDirectory;
    }

    /// <summary>元のフォルダーで増減したものを反映する。アプリ自身が作ったものは、同じ名前のファイルが元のフォルダーにできない限り残す。</summary>
    public void Update()
    {
        HashSet<string> copies = File.Exists(_copiesFile) ? [.. File.ReadAllLines(_copiesFile)] : [];
        int count = copies.Count;
        (string source, string target) = (_root, _mirror);
        foreach (string folder in _folders)
        {
            // 上の階層から順に進める。前の配置のリンクが残っていると、その先にあるソースのフォルダーに書いてしまう
            Update(source, target, folder, copies);
            (source, target) = (Path.Combine(source, folder), Path.Combine(target, folder));
        }

        Directory.CreateDirectory(target);
        if (count > 0 || copies.Count > 0)
        {
            File.WriteAllLines(_copiesFile, copies);
        }
    }

    /// <param name="folder">この階層にある、アプリに続くフォルダー。リンクではなく、本物のフォルダーを作る。</param>
    /// <param name="copies">リンクを作れず、コピーしたファイル。</param>
    private void Update(string source, string target, string folder, HashSet<string> copies)
    {
        Directory.CreateDirectory(target);
        string actualSource = PathUtility.ResolveLinks(source);
        Dictionary<string, FileSystemInfo> entries = Directory.Exists(source)
            ? GetEntries(source)
                .Where(x => !x.Name.Equals(folder, StringComparison.OrdinalIgnoreCase) && !ContainsCache(Path.Combine(actualSource, x.Name)))
                .ToDictionary(x => x.Name, StringComparer.Ordinal)
            : [];
        foreach (FileSystemInfo existing in GetEntries(target))
        {
            FileSystemInfo? entry = entries.GetValueOrDefault(existing.Name);
            bool isCopy = copies.Contains(existing.FullName);
            if (existing.LinkTarget is { } link ? link == entry?.FullName
                : isCopy ? entry is FileInfo && FileStamp.Get(entry.FullName) == FileStamp.Get(existing.FullName)
                : entry is null or DirectoryInfo || existing is DirectoryInfo)
            {
                entries.Remove(existing.Name);
                continue;
            }

            Delete(existing);
            copies.Remove(existing.FullName);
        }

        foreach (FileSystemInfo entry in entries.Values)
        {
            try
            {
                Place(entry, Path.Combine(target, entry.Name), copies);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 見えなくても動くアプリのほうが多いので、起動は続ける
                Log.Write($"Could not link {entry.FullName}: {e.Message}");
            }
        }
    }

    private static IEnumerable<FileSystemInfo> GetEntries(string directory)
        => new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 });

    // キャッシュがソースの中にあると、フォルダーを再帰的に調べるアプリが、同じ場所を回り続けてしまう
    private static bool ContainsCache(string path) => PathUtility.IsUnder(CslivePaths.CacheRoot + Path.DirectorySeparatorChar, path);

    private void Place(FileSystemInfo entry, string target, HashSet<string> copies)
    {
        if (_usesSymbolicLinks)
        {
            try
            {
                _ = entry is DirectoryInfo ? Directory.CreateSymbolicLink(target, entry.FullName) : File.CreateSymbolicLink(target, entry.FullName);
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
            {
                // 開発者モードを有効にしていない Windows では、管理者しか作れない
                _usesSymbolicLinks = false;
            }
        }

        if (entry is DirectoryInfo)
        {
            WindowsJunction.Create(target, entry.FullName);
        }
        else if (entry is FileInfo { Length: <= MaxCopyLength })
        {
            File.Copy(entry.FullName, target);
            copies.Add(target);
        }
    }

    /// <summary>リンクかコピーを消す。リンク先には触らない。</summary>
    private static void Delete(FileSystemInfo entry)
    {
        if (OperatingSystem.IsWindows() && entry is DirectoryInfo)
        {
            Directory.Delete(entry.FullName);
        }
        else
        {
            File.Delete(entry.FullName);
        }
    }
}
