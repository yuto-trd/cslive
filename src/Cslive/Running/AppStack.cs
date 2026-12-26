using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Cslive.Running;

/// <summary>
/// 解釈実行は同じ処理のネイティブコードよりずっと多くのスタックを使うので、アプリのスレッドに広いスタックを用意する。
/// 実際に触れた分しかメモリは使われない。
/// </summary>
internal static partial class AppStack
{
    private const int DefaultSize = 16 * 1024 * 1024;
    private const ulong MainThreadSize = 64 * 1024 * 1024;
    private const string ConfigProperty = "System.Threading.DefaultStackSize";
    private const string EnvironmentVariable = "DOTNET_DefaultStackSize";

    /// <summary>メイン以外のスレッドの大きさ。.NET 10 以降はこの設定で決まる。</summary>
    public static void Configure(JsonObject configProperties) => configProperties.TryAdd(ConfigProperty, DefaultSize);

    /// <summary>メイン以外のスレッドの大きさ。.NET 9 までは環境変数でしか変えられない。値は 16 進数で書く。</summary>
    public static IEnumerable<KeyValuePair<string, string>> GetEnvironment(string targetFramework)
        => targetFramework is "net8.0" or "net9.0" && Environment.GetEnvironmentVariable(EnvironmentVariable) is null
            ? [new(EnvironmentVariable, DefaultSize.ToString("x"))]
            : [];

    /// <summary>メインスレッドの大きさは、起動するときのリソース制限で決まる。これから起動するプロセスのために、許される範囲で引き上げる。</summary>
    public static void RaiseMainThreadLimit()
    {
        const int StackResource = 3;
        if (OperatingSystem.IsWindows() || !Environment.Is64BitProcess || getrlimit(StackResource, out ResourceLimit limit) != 0)
        {
            return;
        }

        ulong size = Math.Min(limit.Maximum, MainThreadSize);
        if (limit.Current < size)
        {
            _ = setrlimit(StackResource, limit with { Current = size });
        }
    }

    [LibraryImport("libc")]
    private static partial int getrlimit(int resource, out ResourceLimit limit);

    [LibraryImport("libc")]
    private static partial int setrlimit(int resource, in ResourceLimit limit);

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Current;
        public ulong Maximum;
    }
}
