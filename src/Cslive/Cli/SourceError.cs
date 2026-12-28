using System.Text.RegularExpressions;

namespace Cslive.Cli;

/// <summary>ソースやプロジェクトファイルのエラー。行と桁は 1 から数え、分からなければ 0。</summary>
/// <param name="Path">エラーのあるファイル。特定のファイルに結び付かない場合は、プロジェクトなどの名前。</param>
/// <param name="Length">エラーの範囲の、最初の行での長さ。分からなければ 0。</param>
internal sealed partial record SourceError(string Path, int Line, int Column, int Length, string Code, string Message)
{
    // 自動生成されたような長い行は、見せても役に立たない
    private const int MaxSourceLength = 200;

    /// <summary>MSBuild が出力した行を読み取る。エラーの行でなければ null。</summary>
    public static SourceError? Parse(string line)
    {
        if (MSBuildPattern().Match(line) is not { Success: true } match)
        {
            return null;
        }

        string path = match.Groups["path"].Value;
        string message = match.Groups["message"].Value;

        // 末尾の [プロジェクト] は、エラーのあるファイル自身なら分かりきっている
        string suffix = $" [{path}]";
        return new SourceError(
            path,
            match.Groups["line"] is { Success: true } x ? int.Parse(x.Value) : 0,
            match.Groups["column"] is { Success: true } y ? int.Parse(y.Value) : 0,
            0,
            match.Groups["code"].Value,
            message.EndsWith(suffix, StringComparison.Ordinal) ? message[..^suffix.Length] : message);
    }

    /// <summary>
    /// 1 行目は `dotnet build` と同じ書式にして、エディターや端末のリンク機能がそのまま使えるようにする。
    /// </summary>
    /// <param name="baseDirectory">このフォルダーの中のファイルは、相対パスで表示する。</param>
    /// <param name="isStyled">色を付け、該当する行の内容も見せる。</param>
    public string Format(string baseDirectory, bool isStyled, bool showsSource)
    {
        string location = GetLocation(baseDirectory);
        string label = Code.Length > 0 ? $"error {Code}:" : "error:";
        return isStyled
            ? $"\e[1m{location}:\e[0m \e[31m{label}\e[0m {Message}{(showsSource ? GetStyledSource() : "")}"
            : $"{location}: {label} {Message}";
    }

    private string GetLocation(string baseDirectory)
    {
        string path = Path;
        if (System.IO.Path.IsPathRooted(path))
        {
            string relative = System.IO.Path.GetRelativePath(baseDirectory, path);
            path = relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
        }

        return (Line, Column) switch
        {
            (0, _) => path,
            (_, 0) => $"{path}({Line})",
            _ => $"{path}({Line},{Column})",
        };
    }

    /// <summary>エラーのある行の内容。エラーの範囲に下線を引く。記号で指し示すのと違い、全角の文字があってもずれない。</summary>
    private string GetStyledSource()
    {
        // 端末の表示を変えてしまうような文字は出さない
        if (Line == 0 || ReadSourceLine() is not { } source || source.Any(static x => char.IsControl(x) && x != '\t'))
        {
            return "";
        }

        string trimmed = source.Trim();
        if (trimmed.Length is 0 or > MaxSourceLength)
        {
            return "";
        }

        if (Column == 0)
        {
            return $"\n    {trimmed}";
        }

        int start = Math.Min(Column - 1, source.Length);
        int end = Math.Min(start + Math.Max(Length, 1), source.Length);

        // 「; が必要です」のように、行の終わりを指すエラーでは、空白に下線を引く
        string marked = start < end ? source[start..end] : " ";
        return $"\n    {source[..start].TrimStart()}\e[31;4m{marked}\e[0m{source[end..].TrimEnd()}";
    }

    private string? ReadSourceLine()
    {
        try
        {
            // ソースジェネレーターの出力のように、ファイルとしては存在しないこともある
            return File.Exists(Path) ? File.ReadLines(Path).ElementAtOrDefault(Line - 1) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // 例: /src/App/App.csproj(3,5): error MSB4025: 説明 [/src/App/App.csproj]。位置がなければ、ファイル名の後に空白が入る
    [GeneratedRegex(@"^(?<path>.+?)(\((?<line>\d+)(,(?<column>\d+))?[^()]*\))? ?: error (?<code>\w+): (?<message>.+)$")]
    private static partial Regex MSBuildPattern();
}
