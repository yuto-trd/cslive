using Cslive.Evaluation;
using Cslive.Model;

namespace Cslive.Running;

/// <summary>
/// アプリを起動するためのフォルダー。`dotnet build` の出力フォルダーと同じ構成にすることで、
/// AppContext.BaseDirectory を前提にしたコードもそのまま動く。
/// </summary>
internal sealed class AppLayout(string directory)
{
    private readonly string _manifestFile = Path.Combine(Path.GetDirectoryName(directory)!, "app-files.txt");

    public string Directory => directory;

    /// <summary>変わったファイルだけをコピーし、内容全体を表すハッシュを返す。</summary>
    public string Update(IEnumerable<FileCopy> files)
    {
        using var fingerprint = new Fingerprint();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string source, string target) in files)
        {
            string destination = Path.GetFullPath(target, directory);
            FileStamp stamp = FileStamp.Get(source);

            // 出力フォルダーの外を指すもの (../ を含む Link など) は、意図しない上書きを避けるため配置しない
            if (!stamp.Exists || !destination.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !placed.Add(target))
            {
                continue;
            }

            fingerprint.AddFile(target, stamp);
            if (FileStamp.Get(destination) != stamp)
            {
                Copy(source, destination);
            }
        }

        RemoveStaleFiles(placed);
        return fingerprint.ToHexString();
    }

    private static void Copy(string source, string destination)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        // 上書きすると実行中のアプリが読み込んだファイルまで変わるので、別名で用意してから置き換える
        string temporary = destination + ".cslive-tmp";
        File.Copy(source, temporary, overwrite: true);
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
            File.Delete(Path.GetFullPath(stale, directory));
        }

        File.WriteAllLines(_manifestFile, placed);
    }
}
