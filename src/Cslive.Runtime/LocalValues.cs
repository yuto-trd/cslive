using System.Diagnostics;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>IR の中の目印を、このアプリのソースがある場所などの実際の値に戻す。</summary>
[StackTraceHidden]
internal static class LocalValues
{
    private static readonly (string Token, string Value)[] s_values =
    [
        (LocalTokens.SourceRoot, Get(LocalTokens.SourceRootProperty)),
        (LocalTokens.Workspace, Get(LocalTokens.WorkspaceProperty)),
        (LocalTokens.Revision, Get(LocalTokens.RevisionProperty)),
    ];

    public static string Restore(string text)
    {
        if (text.Contains("<cslive:", StringComparison.Ordinal))
        {
            foreach ((string token, string value) in s_values)
            {
                text = text.Replace(token, value, StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static string Get(string name) => AppContext.GetData(name) as string ?? "";
}
