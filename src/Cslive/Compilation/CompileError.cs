using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Compilation;

/// <summary>利用者に見せるコンパイルエラー。行と桁は 1 から数え、位置が不明なら 0。</summary>
/// <param name="Path">エラーのあるファイル。特定のファイルに結び付かない場合は空。</param>
/// <param name="Length">エラーの範囲の、最初の行での長さ。分からなければ 0。</param>
internal sealed record CompileError(string Path, int Line, int Column, int Length, string Code, Func<CultureInfo, string> GetMessage)
{
    public static CompileError FromDiagnostic(Diagnostic diagnostic)
    {
        // #line を考慮した位置にする。.razor などの生成コードのエラーが、元のファイルの行として表示される
        FileLinePositionSpan span = diagnostic.Location.GetMappedLineSpan();
        if (string.IsNullOrEmpty(span.Path))
        {
            return new CompileError("", 0, 0, 0, diagnostic.Id, diagnostic.GetMessage);
        }

        (LinePosition start, LinePosition end) = (span.StartLinePosition, span.EndLinePosition);
        int length = end.Line > start.Line ? int.MaxValue / 2 : end.Character - start.Character;
        return new CompileError(span.Path, start.Line + 1, start.Character + 1, length, diagnostic.Id, diagnostic.GetMessage);
    }
}
