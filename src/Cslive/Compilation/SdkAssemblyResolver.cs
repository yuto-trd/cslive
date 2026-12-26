using System.Runtime.Loader;

namespace Cslive.Compilation;

/// <summary>
/// Roslyn を NuGet パッケージではなく SDK のフォルダーから読み込む。
/// `dotnet build` とコンパイラの版が一致し、SDK 付属のソースジェネレーターもそのまま動く。
/// さらに ReadyToRun でコンパイル済みなので、最初のコンパイルが速い。
/// </summary>
internal static class SdkAssemblyResolver
{
    public static void Register(string sdkDirectory)
    {
        string[] probingDirectories = [Path.Combine(sdkDirectory, "Roslyn", "bincore"), sdkDirectory];

        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (string directory in probingDirectories)
            {
                string path = Path.Combine(directory, name.CultureName ?? "", name.Name + ".dll");
                if (File.Exists(path))
                {
                    return context.LoadFromAssemblyPath(path);
                }
            }

            return null;
        };
    }
}
