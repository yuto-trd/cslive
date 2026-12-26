using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace Cslive.Compilation;

/// <summary>
/// ソースジェネレーターの読み込み。Roslyn 本体と同じく、フォルダーごとに読み込みコンテキストを分け、
/// パッケージ間で依存ライブラリのバージョンが食い違っても衝突しないようにする。
/// </summary>
internal sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
{
    private readonly ConcurrentDictionary<string, DirectoryLoadContext> _contexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _knownPaths = new(StringComparer.OrdinalIgnoreCase);

    public void AddDependencyLocation(string fullPath)
        => _knownPaths[Path.GetFileNameWithoutExtension(fullPath)] = fullPath;

    public Assembly LoadFromPath(string fullPath)
    {
        // Avalonia のビルドタスクのように、ファイル名とアセンブリ名が異なるものもある
        AssemblyName name = AssemblyName.GetAssemblyName(fullPath);
        _knownPaths[name.Name!] = fullPath;

        string directory = Path.GetDirectoryName(fullPath)!;
        return _contexts.GetOrAdd(directory, x => new DirectoryLoadContext(x, this)).LoadFromAssemblyName(name);
    }

    private sealed class DirectoryLoadContext(string directory, AnalyzerLoader loader) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            // コンパイラと共有すべき型 (Microsoft.CodeAnalysis や System.*) が二重に読み込まれないよう、まず本体側に探させる
            try
            {
                return Default.LoadFromAssemblyName(name);
            }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
            }

            string path = Path.Combine(directory, name.CultureName ?? "", name.Name + ".dll");
            if (File.Exists(path))
            {
                return LoadFromAssemblyPath(path);
            }

            // 依存先が別のフォルダーから /analyzer: で渡されている場合
            return name.Name is not null && loader._knownPaths.TryGetValue(name.Name, out string? known) && File.Exists(known)
                ? LoadFromAssemblyPath(known)
                : null;
        }
    }
}
