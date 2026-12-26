namespace Corpus;

[Corpus]
public static class Directives
{
    public static void Conditional()
    {
#if DEBUG
        Console.Write("DEBUG ");
#else
        Console.Write("それ以外 ");
#endif
#if NEVER_DEFINED
        これは C# として正しくない行
#elif !NEVER_DEFINED
        #region 範囲
        Console.Write("定義なし ");
        #endregion
#endif
#pragma warning disable CS0219
        int unused = 1;
#pragma warning restore CS0219
        Out.Line(Expression, Value);
    }

    private static int Expression =>
#if DEBUG
        1
#else
        2
#endif
        + 10;

#if DEBUG
    private static string Value
    {
        get
        {
            return "a";
        }
    }
#else
    private static string Value => "b";
#endif
}
