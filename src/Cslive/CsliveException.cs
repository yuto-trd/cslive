namespace Cslive;

/// <summary>利用者に見せるためのエラー。スタックトレースは表示しない。</summary>
internal sealed class CsliveException(string message) : Exception(message);
