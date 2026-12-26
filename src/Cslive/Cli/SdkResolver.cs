using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Cslive.Cli;

/// <param name="DotnetRoot">dotnet 実行ファイルのあるフォルダー。</param>
/// <param name="SdkDirectory">global.json を考慮して選ばれた SDK のフォルダー。</param>
internal sealed record SdkLocation(string DotnetRoot, string SdkDirectory)
{
    public string DotnetPath => Path.Combine(DotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
}

/// <summary>
/// `dotnet --version` を起動せずに、hostfxr の API で SDK を選ぶ。
/// 選択規則 (global.json の rollForward など) を自前で再実装しないための措置でもある。
/// </summary>
internal static unsafe partial class SdkResolver
{
    [ThreadStatic]
    private static string? t_resolvedSdk;

    public static SdkLocation Resolve(string workingDirectory)
    {
        string root = FindDotnetRoot();
        nint library = LoadHostFxr(root);
        var resolve = (delegate* unmanaged[Cdecl]<void*, void*, int, delegate* unmanaged[Cdecl]<int, void*, void>, int>)
            NativeLibrary.GetExport(library, "hostfxr_resolve_sdk2");

        void* exeDirectory = (void*)Marshal.StringToCoTaskMemAuto(root);
        void* directory = (void*)Marshal.StringToCoTaskMemAuto(workingDirectory);
        try
        {
            t_resolvedSdk = null;
            int result = resolve(exeDirectory, directory, 0, &OnResolved);
            return result == 0 && t_resolvedSdk is { } sdk
                ? new SdkLocation(root, sdk)
                : throw new CsliveException(
                    $"No usable .NET SDK was found for {workingDirectory}. Check the version in global.json.",
                    $"{workingDirectory} で使える .NET SDK が見つかりません。global.json の指定を確認してください。");
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)exeDirectory);
            Marshal.FreeCoTaskMem((nint)directory);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnResolved(int key, void* value)
    {
        const int ResolvedSdkDirectory = 0;
        if (key == ResolvedSdkDirectory)
        {
            t_resolvedSdk = Marshal.PtrToStringAuto((nint)value);
        }
    }

    // <root>/shared/Microsoft.NETCore.App/<version>/ で動いているので、3 つ上が dotnet のルートになる
    private static string FindDotnetRoot()
        => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    private static nint LoadHostFxr(string dotnetRoot)
    {
        string fileName = OperatingSystem.IsWindows() ? "hostfxr.dll"
            : OperatingSystem.IsMacOS() ? "libhostfxr.dylib"
            : "libhostfxr.so";

        string? best = null;
        Version? bestVersion = null;
        foreach (string directory in Directory.EnumerateDirectories(Path.Combine(dotnetRoot, "host", "fxr")))
        {
            string name = Path.GetFileName(directory);
            int suffix = name.IndexOf('-');
            if (Version.TryParse(suffix < 0 ? name : name[..suffix], out Version? version)
                && (bestVersion is null || version > bestVersion))
            {
                (best, bestVersion) = (directory, version);
            }
        }

        return best is null
            ? throw new CsliveException(
                $"hostfxr was not found in {dotnetRoot}. The .NET installation may be damaged.",
                $"{dotnetRoot} に hostfxr が見つかりません。.NET のインストールが壊れている可能性があります。")
            : NativeLibrary.Load(Path.Combine(best, fileName));
    }
}
