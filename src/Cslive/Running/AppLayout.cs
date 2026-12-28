using Cslive.Cli;
using Cslive.Compilation;
using Cslive.Evaluation;
using Cslive.Model;

namespace Cslive.Running;

/// <summary>
/// アプリを起動するためのフォルダー。`dotnet build` の出力フォルダーと同じ構成にすることで、
/// AppContext.BaseDirectory を前提にしたコードもそのまま動く。
/// </summary>
internal sealed class AppLayout
{
    private readonly string _root;
    private readonly SourceMirror? _mirror;
    private readonly string _manifestFile;
    private readonly string _pathsFile;
    private readonly string _locationFile;

    /// <param name="workspace">キャッシュのフォルダー。</param>
    /// <param name="outputDirectory">`dotnet build` の出力先。</param>
    public AppLayout(string workspace, string projectPath, string outputDirectory)
    {
        _root = Path.Combine(workspace, "app");
        _mirror = SourceMirror.Create(_root, projectPath, outputDirectory);
        _manifestFile = Path.Combine(workspace, "app-files.txt");
        _pathsFile = Path.Combine(workspace, "app-paths.txt");
        _locationFile = Path.Combine(workspace, "app-location.txt");
        Directory = _mirror?.AppDirectory ?? _root;
    }

    public string Directory { get; }

    /// <summary>アプリのフォルダーと、そこから上にたどったときに見えるものを用意する。</summary>
    public void Prepare()
    {
        string? previous = File.Exists(_locationFile) ? File.ReadAllText(_locationFile) : null;
        if (previous is not null && previous != Directory && System.IO.Directory.Exists(_root))
        {
            // 出力先の設定が変わった。前の場所に作ったフォルダーが残っていると、リンクを置くべき場所がふさがってしまう
            File.Delete(_manifestFile);
            try
            {
                System.IO.Directory.Delete(_root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Windows では、実行中のアプリのファイルを消せない
                Log.Write($"Could not delete the previous app folder: {e.Message}");
            }
        }

        if (_mirror is not null)
        {
            _mirror.Update();
        }
        else
        {
            System.IO.Directory.CreateDirectory(Directory);
        }

        if (previous != Directory)
        {
            File.WriteAllText(_locationFile, Directory);
        }
    }

    /// <summary>変わったファイルだけをコピーする。</summary>
    /// <param name="paths">変換結果に書かれた目印を戻すための、実際の値。</param>
    /// <param name="fixedKeys">アプリの実行中に差し替えられるものを含むファイルと、それ以外の部分を表す値。</param>
    /// <returns>内容全体を表すハッシュと、アプリの実行中には差し替えられないものだけを表すハッシュ。</returns>
    public (string BuildId, string FixedId) Update(IEnumerable<FileCopy> files, LocalPaths paths, IReadOnlyDictionary<string, string> fixedKeys)
    {
        using var fingerprint = new Fingerprint();
        using var fixedFingerprint = new Fingerprint();
        fingerprint.Add(paths.Key);
        fixedFingerprint.Add(paths.Key);
        bool pathsChanged = !File.Exists(_pathsFile) || File.ReadAllText(_pathsFile) != paths.Key;
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string source, string target) in files)
        {
            string destination = Path.GetFullPath(target, Directory);
            FileStamp stamp = FileStamp.Get(source);

            // 出力フォルダーの外を指すもの (../ を含む Link など) は、意図しない上書きを避けるため配置しない
            if (!stamp.Exists || !destination.StartsWith(Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !placed.Add(target))
            {
                continue;
            }

            // 解析し直すと、設定ファイルなどが同じ内容で作り直されることがある。そのたびにアプリを再起動しないように、置いてあるものをそのまま使う
            FileStamp placedStamp = FileStamp.Get(destination);
            if (placedStamp == stamp ? pathsChanged && paths.IsGenerated(source) : !HasSameContent(source, stamp, destination, placedStamp))
            {
                Copy(source, destination, paths);
                placedStamp = stamp;
            }

            fingerprint.AddFile(target, placedStamp);
            if (fixedKeys.TryGetValue(source, out string? key))
            {
                fixedFingerprint.Add(target).Add(key);
            }
            else
            {
                fixedFingerprint.AddFile(target, placedStamp);
            }
        }

        RemoveStaleFiles(placed);
        File.WriteAllText(_pathsFile, paths.Key);
        return (fingerprint.ToHexString(), fixedFingerprint.ToHexString());
    }

    private static bool HasSameContent(string source, FileStamp sourceStamp, string destination, FileStamp destinationStamp)
        => destinationStamp.Exists && sourceStamp.Length == destinationStamp.Length
            && File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(destination));

    private static void Copy(string source, string destination, LocalPaths paths)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        // 上書きすると実行中のアプリが読み込んだファイルまで変わるので、別名で用意してから置き換える
        string temporary = destination + ".cslive-tmp";
        File.Copy(source, temporary, overwrite: true);
        RestorePaths(source, temporary, paths);
        try
        {
            File.Move(temporary, destination, overwrite: true);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            // Windows では読み込み中の DLL を置き換えられないが、名前の変更はできる
            File.Move(destination, $"{destination}.{Guid.NewGuid():N}.old");
            File.Move(temporary, destination);
        }
    }

    /// <summary>コピーした変換結果の中の目印を、実際の値に戻す。</summary>
    private static void RestorePaths(string source, string copy, LocalPaths paths)
    {
        const int BlockSize = 4096;
        string extension = Path.GetExtension(source);
        if (!paths.UsesTokens || !paths.IsGenerated(source) || extension is not (".dll" or ".exe" or ".pdb"))
        {
            return;
        }

        byte[] original = File.ReadAllBytes(source);
        byte[] content = [.. original];
        if (!(extension == ".pdb" ? paths.RestoreSymbols(content) : paths.RestoreAssembly(content)))
        {
            return;
        }

        // APFS や XFS では、コピーと元のファイルが実体を共有している。違う部分だけを書いて、残りは共有したままにする
        using (FileStream stream = File.OpenWrite(copy))
        {
            for (int start = 0; start < content.Length; start += BlockSize)
            {
                ReadOnlySpan<byte> block = content.AsSpan(start, Math.Min(BlockSize, content.Length - start));
                if (!block.SequenceEqual(original.AsSpan(start, block.Length)))
                {
                    stream.Position = start;
                    stream.Write(block);
                }
            }
        }

        // 大きさも変わらないので、次回からは更新日時と大きさだけで同じものだと分かる
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(source));
    }

    /// <summary>前回は配置したが、今回は不要になったファイルを消す。アプリ自身が作ったファイルには触らない。</summary>
    private void RemoveStaleFiles(HashSet<string> placed)
    {
        string[] previous = File.Exists(_manifestFile) ? File.ReadAllLines(_manifestFile) : [];
        if (previous.Length == placed.Count && placed.SetEquals(previous))
        {
            return;
        }

        foreach (string stale in previous.Where(x => !placed.Contains(x)))
        {
            File.Delete(Path.GetFullPath(stale, Directory));
        }

        File.WriteAllLines(_manifestFile, placed);
    }
}
