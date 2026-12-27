using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Cslive.Compilation;

/// <summary>ソースジェネレーターの出力と、メソッドの本体との関係。</summary>
internal enum BodyDependency : byte
{
    /// <summary>まだ調べていない。</summary>
    Unknown,

    /// <summary>本体を変えても、出力は変わらない。</summary>
    Independent,

    /// <summary>本体の中を調べる。毎回動かして確かめる必要がある。</summary>
    Dependent,
}

/// <summary>1 つのソースジェネレーターの出力。</summary>
/// <param name="Assembly">ジェネレーターのアセンブリ。worktree によらない形のパス。</param>
/// <param name="Type">ジェネレーターのクラス。</param>
/// <param name="Files">ファイルのパスと内容。</param>
internal sealed record GeneratorOutput(string Assembly, string Type, BodyDependency Dependency, (string Path, string Text)[] Files)
{
    public bool HasSameFiles(GeneratorOutput other)
        => Files.OrderBy(x => x.Path, StringComparer.Ordinal).SequenceEqual(other.Files.OrderBy(x => x.Path, StringComparer.Ordinal));
}

/// <summary>ソースジェネレーターの前回の出力。</summary>
/// <param name="Key">メソッドの本体を除いた、ジェネレーターの入力を表す値。</param>
/// <param name="Root">出力に絶対パスが含まれるときの、ソースの場所。含まれなければ空。</param>
internal sealed record GeneratedSources(string Key, string Root, GeneratorOutput[] Outputs)
{
    public static GeneratedSources Create(string key, LocalPaths paths, GeneratorOutput[] outputs)
    {
        bool isLocal = outputs.SelectMany(x => x.Files).Any(x => paths.IsLocal(x.Path) || paths.IsLocal(x.Text));
        return new GeneratedSources(key, isLocal ? paths.Root : "", outputs);
    }

    public static GeneratedSources? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using BinaryReader reader = CompressedFile.Read(path);
        (string key, string root) = (reader.ReadString(), reader.ReadString());
        var outputs = new GeneratorOutput[reader.ReadInt32()];
        for (int i = 0; i < outputs.Length; i++)
        {
            (string assembly, string type, var dependency) = (reader.ReadString(), reader.ReadString(), (BodyDependency)reader.ReadByte());
            var files = new (string, string)[reader.ReadInt32()];
            for (int j = 0; j < files.Length; j++)
            {
                files[j] = (reader.ReadString(), reader.ReadString());
            }

            outputs[i] = new GeneratorOutput(assembly, type, dependency, files);
        }

        return new GeneratedSources(key, root, outputs);
    }

    public void Save(string path) => CompressedFile.Write(path, writer =>
    {
        writer.Write(Key);
        writer.Write(Root);
        writer.Write(Outputs.Length);
        foreach (GeneratorOutput output in Outputs)
        {
            writer.Write(output.Assembly);
            writer.Write(output.Type);
            writer.Write((byte)output.Dependency);
            writer.Write(output.Files.Length);
            foreach ((string file, string text) in output.Files)
            {
                writer.Write(file);
                writer.Write(text);
            }
        }
    });

    public SyntaxTree[] Parse(CSharpParseOptions options, CancellationToken cancellationToken)
    {
        (string Path, string Text)[] files = [.. Outputs.SelectMany(x => x.Files)];
        var trees = new SyntaxTree[files.Length];
        Parallel.For(0, trees.Length, i => trees[i] = CSharpSyntaxTree.ParseText(
            SourceText.From(files[i].Text, Encoding.UTF8), options, files[i].Path, cancellationToken));
        return trees;
    }
}
