using System.Security.Cryptography;
using System.Text;
using Cslive.Evaluation;

namespace Cslive.Compilation;

/// <summary>ファイルの中身のハッシュ。</summary>
/// <param name="entries">前回までの結果。</param>
internal sealed class ContentHashes(Dictionary<string, ContentHash> entries, LocalPaths paths)
{
    /// <summary>埋め込みリソースなどは大きいことがあるので、結果を保存しておき、変わらない限り計算し直さない。</summary>
    public string Get(string path)
    {
        FileStamp stamp = FileStamp.Get(path);
        string key = paths.Normalize(path);
        if (!entries.TryGetValue(key, out ContentHash? entry) || (entry.Length, entry.WriteTimeTicks) != (stamp.Length, stamp.WriteTimeTicks))
        {
            entries[key] = entry = new ContentHash(stamp.Length, stamp.WriteTimeTicks, Compute(path));
        }

        return entry.Hash;
    }

    /// <returns>ファイルがなければ空。</returns>
    public string Compute(string path)
    {
        if (!File.Exists(path))
        {
            return "";
        }

        // MSBuild が生成したソースや設定には、プロジェクトのフォルダーの絶対パスなどが書かれている
        if (paths.IsGenerated(path) && Path.GetExtension(path) is ".cs" or ".editorconfig")
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.HideRevision(paths.Normalize(File.ReadAllText(path))))), 0, 16);
        }

        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream), 0, 16);
    }
}

internal sealed record ContentHash(long Length, long WriteTimeTicks, string Hash);
