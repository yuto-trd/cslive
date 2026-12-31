using System.Security.Cryptography;
using System.Text;
using Cslive.Evaluation;

namespace Cslive;

/// <summary>キャッシュの置き場所。ソースツリーには何も書かない。</summary>
internal static class CslivePaths
{
    // SDK の中には、シンボリックリンクを含むパスから相対パスをたどると失敗する処理があるため、実体の場所にしておく
    public static string CacheRoot { get; } = PathUtility.ResolveLinks(GetCacheRoot());

    private static readonly string s_cacheTagFile = Path.Combine(CacheRoot, "CACHEDIR.TAG");

    public static string ToolDirectory { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>ツール自身のバージョンを表す値。更新したときに、古いキャッシュを使わないようにする。</summary>
    public static string ToolStamp { get; } = $"{typeof(CslivePaths).Module.ModuleVersionId:N}-{MSBuildAddIn.GetFingerprint()}";

    /// <summary>アプリのプロセスで動く、解釈実行と JIT のエンジン。</summary>
    public static string EngineAssembly { get; } = Path.Combine(ToolDirectory, "engine", "Cslive.Runtime.dll");

    public static string LogFile => Path.Combine(CacheRoot, "cslive.log");

    public static string WorkspacesDirectory => Path.Combine(CacheRoot, "workspaces");

    public static string ShortHash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 8));

    /// <summary>キャッシュのルートを作り、cslive が管理していることを示す目印を置く。</summary>
    public static void CreateCacheRoot()
    {
        if (!File.Exists(s_cacheTagFile))
        {
            // https://bford.info/cachedir/ の形式。バックアップツールの対象から外れる効果もある
            CreatePrivateDirectory(CacheRoot);
            try
            {
                File.WriteAllText(s_cacheTagFile, "Signature: 8a477f597d28d172789f06886806bc55\n# This folder is the cache of cslive.\n");
            }
            catch (IOException) when (File.Exists(s_cacheTagFile))
            {
                // 初めて使うときに 2 つ同時に起動すると、もう一方が書いている間は、Windows では開けない
            }
        }
    }

    /// <summary>使っているものも含めて、ワークスペースをすべて削除する。</summary>
    public static void DeleteWorkspaces()
    {
        // CSLIVE_HOME の指定を誤ったときに、無関係なフォルダーを消さないようにする
        if (Directory.Exists(WorkspacesDirectory) && File.Exists(s_cacheTagFile))
        {
            Directory.Delete(WorkspacesDirectory, recursive: true);
        }
    }

    /// <summary>本人だけが読み書きできるフォルダーを作る。</summary>
    public static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string GetCacheRoot()
    {
        if (Environment.GetEnvironmentVariable("CSLIVE_HOME") is { Length: > 0 } custom)
        {
            return Path.GetFullPath(custom);
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "cslive");
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cslive");
        }

        string cacheHome = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } xdg
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return Path.Combine(cacheHome, "cslive");
    }
}
