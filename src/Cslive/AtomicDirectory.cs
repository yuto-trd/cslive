namespace Cslive;

/// <summary>
/// 中身が決まっているフォルダーを一度だけ作る。同時に作ろうとしても、途中で強制終了しても、
/// 不完全なフォルダーが正式な名前で残ることはない。
/// </summary>
internal static class AtomicDirectory
{
    public static void EnsureCreated(string directory, Action<string> populate)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        string temporary = $"{directory}.{Guid.NewGuid():N}";
        Directory.CreateDirectory(temporary);
        populate(temporary);
        try
        {
            Directory.Move(temporary, directory);
        }
        catch (IOException) when (Directory.Exists(directory))
        {
            // ほかの処理が先に作り終えた。中身は同じなので、そちらを使う
            Directory.Delete(temporary, recursive: true);
        }
    }
}
