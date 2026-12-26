using System.Globalization;

namespace Cslive.Compilation;

/// <summary>
/// コンパイラを動かすときの文化圏。日本語や中国語の環境では、文化圏に従った文字列の比較を準備するだけで 0.2 秒ほどかかる。
/// コンパイルの結果には影響しないので中立にしておき、利用者の環境に依存しうるソースジェネレーターを動かす間だけ元に戻す。
/// </summary>
internal static class CompilerCulture
{
    private static CultureInfo? s_user;

    public static void UseInvariant()
    {
        s_user ??= CultureInfo.CurrentCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    public static T RunWithUserCulture<T>(Func<T> action)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = s_user ?? previous;
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
