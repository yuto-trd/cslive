using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cslive.Compilation;

/// <summary>1 プロジェクトの、前回のコンパイルの状態。途中で失敗しても、確実に正しい部分だけは次回に引き継ぐ。</summary>
internal sealed class CompilerState
{
    /// <summary>参照先の公開 API を除く、入力全体を表す値。空なら、最後まで成功していない。</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>
    /// <see cref="Fingerprint"/> と同じ入力を、更新日時ではなく中身で表す値。worktree が違っても、中身が同じなら一致する。
    /// </summary>
    public string ContentFingerprint { get; set; } = "";

    /// <summary>アセンブリや PDB に、その worktree だけの絶対パスが含まれるときの、ソースの場所。どこでも使えるなら空。</summary>
    public string AssemblyRoot { get; set; } = "";

    /// <summary>IR に、その worktree だけの絶対パスが含まれるときの、ソースの場所。どこでも使えるなら空。</summary>
    public string IrRoot { get; set; } = "";

    /// <summary>埋め込みリソースなどの中身のハッシュ。</summary>
    public Dictionary<string, ContentHash> Contents { get; set; } = [];

    /// <summary>今ある参照アセンブリの内容を表す値。</summary>
    public string ReferenceHash { get; set; } = "";

    /// <summary>C# のコンパイル結果 (殻とリソース) の内容を表す値。</summary>
    public string EmitKey { get; set; } = "";

    /// <summary>XAML の組み込みまで含めた、アセンブリの内容を表す値。</summary>
    public string AssemblyKey { get; set; } = "";

    /// <summary><see cref="AssemblyKey"/> から、アプリの動作に関係しない行番号の違いを除いた値。解釈実行しないプロジェクトでは空。</summary>
    public string FixedKey { get; set; } = "";

    /// <summary>XML ドキュメントの内容を表す値。</summary>
    public string DocumentationKey { get; set; } = "";

    /// <summary>参照先の変更のために XAML を組み込み直した回数。</summary>
    public int XamlEpoch { get; set; }

    public bool UsesGenerators { get; set; }

    /// <summary>参照先のパスから、前回使った公開 API への対応。</summary>
    public Dictionary<string, ReferenceVersion> References { get; set; } = [];

    public static CompilerState Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), CompilerStateJsonContext.Default.CompilerState) ?? new() : new();
        }
        catch (JsonException)
        {
            // 書き込みの途中で強制終了した
            return new();
        }
    }

    public void Save(string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(this, CompilerStateJsonContext.Default.CompilerState));
}

/// <param name="Hash">C# から見える公開 API を表す値。</param>
/// <param name="Xaml">XAML から見える内容を表す値。</param>
internal sealed record ReferenceVersion(string Hash, string Xaml);

[JsonSerializable(typeof(CompilerState))]
internal sealed partial class CompilerStateJsonContext : JsonSerializerContext;
