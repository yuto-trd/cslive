namespace Cslive.Evaluation;

/// <summary>
/// MSBuild に読み込ませるアドオンの置き場所。
/// 評価中に cslive が更新されても途中で壊れないよう、内容ごとに別のフォルダーへ複製したものを読ませる。
/// </summary>
internal static class MSBuildAddIn
{
    private static readonly string[] s_files = ["Cslive.MSBuild.dll", "Cslive.targets", "Cslive.CrossTargeting.targets"];

    private static readonly Lazy<string> s_directory = new(Prepare);

    public static string TasksAssembly => Path.Combine(s_directory.Value, s_files[0]);

    public static string Targets => Path.Combine(s_directory.Value, s_files[1]);

    public static string CrossTargetingTargets => Path.Combine(s_directory.Value, s_files[2]);

    private static string SourceDirectory => Path.Combine(CslivePaths.ToolDirectory, "msbuild");

    public static string GetFingerprint()
    {
        using var fingerprint = new Fingerprint();
        foreach (string file in s_files)
        {
            fingerprint.AddFile(file, FileStamp.Get(Path.Combine(SourceDirectory, file)));
        }

        return fingerprint.ToHexString();
    }

    private static string Prepare()
    {
        string directory = Path.Combine(CslivePaths.CacheRoot, "msbuild", GetFingerprint());
        AtomicDirectory.EnsureCreated(directory, static temporary =>
        {
            foreach (string file in s_files)
            {
                File.Copy(Path.Combine(SourceDirectory, file), Path.Combine(temporary, file));
            }
        });
        return directory;
    }
}
