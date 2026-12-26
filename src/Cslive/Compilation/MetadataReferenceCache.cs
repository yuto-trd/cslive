using System.Collections.Concurrent;
using Cslive.Evaluation;
using Microsoft.CodeAnalysis;

namespace Cslive.Compilation;

/// <summary>
/// 参照アセンブリのキャッシュ。フレームワークの参照だけでも 160 個以上あり、
/// プロジェクトごとに読み直すと時間もメモリも無駄になるため、全プロジェクトで共有する。
/// </summary>
internal sealed class MetadataReferenceCache
{
    private readonly ConcurrentDictionary<(string Path, string Aliases, bool Embed), Slot> _slots = new();

    /// <summary>
    /// ファイルが変わらない限り、必ず同じインスタンスを返す。
    /// インスタンスが変わると、Roslyn は参照の解決を最初からやり直してしまう。
    /// </summary>
    public PortableExecutableReference Get(string path, MetadataReferenceProperties properties)
    {
        FileStamp stamp = FileStamp.Get(path);
        if (!stamp.Exists)
        {
            throw new CsliveException(
                $"A referenced assembly was not found: {path}\nRun `cslive --force` to evaluate the project again.",
                $"参照しているアセンブリが見つかりません: {path}\n`cslive --force` で解析し直してください。");
        }

        Slot slot = _slots.GetOrAdd((path, string.Join(',', properties.Aliases), properties.EmbedInteropTypes), static _ => new Slot());
        lock (slot)
        {
            if (slot.Reference is null || slot.Stamp != stamp)
            {
                slot.Reference = MetadataReference.CreateFromFile(path, properties);
                slot.Stamp = stamp;
            }

            return slot.Reference;
        }
    }

    private sealed class Slot
    {
        public FileStamp Stamp { get; set; }

        public PortableExecutableReference? Reference { get; set; }
    }
}
