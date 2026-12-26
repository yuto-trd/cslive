using Cslive.Cli;

namespace Cslive;

/// <summary>利用者に見せるためのエラー。スタックトレースは表示しない。</summary>
internal sealed class CsliveException(string message) : Exception(message)
{
    public CsliveException(string english, string japanese) : this(UserLanguage.Select(english, japanese))
    {
    }
}
