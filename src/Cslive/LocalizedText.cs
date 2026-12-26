using Cslive.Cli;

namespace Cslive;

/// <summary>キャッシュに保存するなど、言語を後から選ぶ文。すぐに表示する文には <see cref="UserLanguage.Select"/> を使う。</summary>
internal readonly record struct LocalizedText(string English, string Japanese)
{
    public override string ToString() => UserLanguage.Select(English, Japanese);
}
