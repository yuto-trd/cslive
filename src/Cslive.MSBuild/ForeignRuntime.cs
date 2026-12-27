using System.Runtime.InteropServices;

namespace Cslive.MSBuild;

/// <summary>
/// NuGet パッケージに含まれる、ほかの OS や CPU 向けのファイル (runtimes/&lt;RID&gt;/) を見分ける。
/// .NET のホストは今の環境に合うものしか読まず、残りがなくても動く。確実に使わないと分かるものだけを対象にする。
/// </summary>
internal static class ForeignRuntime
{
    private static readonly string[] s_systems =
    [
        "win", "osx", "maccatalyst", "ios", "iossimulator", "tvos", "tvossimulator", "android", "browser", "wasi",
        "linux", "freebsd", "illumos", "solaris", "haiku",
    ];

    private static readonly string[] s_architectures =
        ["x64", "x86", "arm64", "arm", "armel", "armv6", "loongarch64", "riscv64", "ppc64le", "s390x", "mips64", "wasm"];

    private static readonly string s_system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "";
    private static readonly string s_architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    private static readonly bool s_isMusl = RuntimeInformation.RuntimeIdentifier.Contains("musl") || RuntimeInformation.RuntimeIdentifier.StartsWith("alpine", StringComparison.Ordinal);

    public static bool IsForeign(string runtimeIdentifier) => IsForeign(runtimeIdentifier, s_system, s_architecture, s_isMusl);

    /// <param name="runtimeIdentifier">linux-musl-x64 や win10-arm64 など。すべての環境で使うファイルでは空。</param>
    internal static bool IsForeign(string runtimeIdentifier, string system, string architecture, bool isMusl)
    {
        if (runtimeIdentifier.Length == 0 || system.Length == 0)
        {
            return false;
        }

        // win10 や osx.10.12 のように、OS の版が付くことがある
        string[] parts = runtimeIdentifier.ToLowerInvariant().Split('-');
        string target = parts[0].TrimEnd('.', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return (s_systems.Contains(target) && target != system)
            || Array.Exists(parts, x => s_architectures.Contains(x) && x != architecture)
            || parts.Contains("bionic")
            || (parts.Contains("musl") && !isMusl);
    }
}
