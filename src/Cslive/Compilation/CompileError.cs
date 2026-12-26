using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cslive.Compilation;

/// <summary>利用者に見せるコンパイルエラー。行と桁は 1 から数え、位置が不明なら 0。</summary>
/// <param name="Path">エラーのあるファイル。特定のファイルに結び付かない場合は空。</param>
internal sealed record CompileError(string Path, int Line, int Column, string Code, Func<CultureInfo, string> GetMessage)
{
    public static CompileError FromDiagnostic(Diagnostic diagnostic)
    {
        // #line を考慮した位置にする。.razor などの生成コードのエラーが、元のファイルの行として表示される
        FileLinePositionSpan span = diagnostic.Location.GetMappedLineSpan();
        return string.IsNullOrEmpty(span.Path)
            ? new CompileError("", 0, 0, diagnostic.Id, diagnostic.GetMessage)
            : new CompileError(
                span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1, diagnostic.Id, diagnostic.GetMessage);
    }
}
