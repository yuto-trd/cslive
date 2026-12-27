using System.Security.Cryptography;
using Cslive.Ir;

namespace Cslive.Interpretation.Incremental;

/// <summary>1 つのメソッドの変換結果。</summary>
/// <param name="Id">モジュールの中での番号。ファイルを編集しても、同じメソッドなら変わらない。</param>
/// <param name="Key">同じメソッドかどうかを見分けるための、宣言の内容。</param>
/// <param name="Names">変換の結果を左右する名前。</param>
/// <param name="Ir">IR。ネイティブのまま実行するなら null。</param>
/// <param name="Shell">殻の内容のうち、このメソッドによって決まる部分を表す値。</param>
/// <param name="Facades">このメソッドの中のラムダのために、殻に加えるクラスの宣言。</param>
internal sealed record MethodCache(int Id, string Key, uint[] Names, ReadOnlyMemory<byte>? Ir, string Shell, string Location, LocalizedText Reason, string Facades);

/// <summary>1 つのファイルの変換結果。</summary>
/// <param name="Content">ファイルの内容を表す値。</param>
/// <param name="Surface">本体を除いた内容を表す値。</param>
/// <param name="Names">本体の外で使っている名前。ソースジェネレーターの出力では、ファイル全体で使っている名前。</param>
internal sealed record FileCache(string Content, string Surface, DeclarationSet Declarations, uint[] Names, MethodCache[] Methods);

/// <summary>前回の変換結果。プロジェクトごとに 1 つのファイルに保存する。IR だけは、アプリに渡すファイルから読む。</summary>
/// <param name="Environment">コンパイラ引数など、ソース以外の入力を表す値。</param>
/// <param name="ReferenceHash">このときに出力した参照アセンブリの内容を表す値。</param>
/// <param name="ShellKey">殻の内容を表す値。</param>
/// <param name="Epoch">参照先の変更のために殻を作り直した回数。</param>
/// <param name="NextId">次に割り当てるメソッドの番号。</param>
/// <param name="Strings">IR の文字列の表。</param>
internal sealed record ModuleCache(string Environment, string ReferenceHash, string ShellKey, int Epoch, int NextId, Lazy<IrStrings> Strings, Dictionary<string, FileCache> Files)
{
    /// <returns>前回の結果がないか、途中で強制終了したなどで IR のファイルと対応していなければ null。</returns>
    public static ModuleCache? Load(string path, string irPath)
    {
        if (!File.Exists(path) || !File.Exists(irPath))
        {
            return null;
        }

        using BinaryReader reader = CompressedFile.Read(path);
        byte[] ir = File.ReadAllBytes(irPath);
        if (reader.ReadString() != GetHash(ir))
        {
            return null;
        }

        var functions = new IrFile(ir);
        (string environment, string referenceHash, string shellKey) = (reader.ReadString(), reader.ReadString(), reader.ReadString());
        (int epoch, int nextId, int count) = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        var files = new Dictionary<string, FileCache>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            files.Add(reader.ReadString(), new FileCache(
                reader.ReadString(),
                reader.ReadString(),
                ReadDeclarations(reader),
                ReadNames(reader),
                ReadArray(reader, x =>
                {
                    int id = x.ReadInt32();
                    return new MethodCache(
                        id,
                        x.ReadString(),
                        ReadNames(x),
                        x.ReadBoolean() ? functions.GetBytes(id) : default(ReadOnlyMemory<byte>?),
                        x.ReadString(),
                        x.ReadString(),
                        new LocalizedText(x.ReadString(), x.ReadString()),
                        x.ReadString());
                })));
        }

        return new ModuleCache(environment, referenceHash, shellKey, epoch, nextId, new Lazy<IrStrings>(() => new IrStrings(functions)), files);
    }

    /// <param name="ir">IR のファイルの中身。</param>
    public void Save(string path, byte[] ir) => CompressedFile.Write(path, writer =>
    {
        writer.Write(GetHash(ir));
        writer.Write(Environment);
        writer.Write(ReferenceHash);
        writer.Write(ShellKey);
        writer.Write(Epoch);
        writer.Write(NextId);
        writer.Write(Files.Count);
        foreach ((string file, FileCache cache) in Files)
        {
            writer.Write(file);
            writer.Write(cache.Content);
            writer.Write(cache.Surface);
            WriteDeclarations(writer, cache.Declarations);
            WriteNames(writer, cache.Names);
            WriteArray(writer, cache.Methods, static (writer, x) =>
            {
                writer.Write(x.Id);
                writer.Write(x.Key);
                WriteNames(writer, x.Names);
                writer.Write(x.Ir is not null);
                writer.Write(x.Shell);
                writer.Write(x.Location);
                writer.Write(x.Reason.English ?? "");
                writer.Write(x.Reason.Japanese ?? "");
                writer.Write(x.Facades);
            });
        }
    });

    public static DeclarationSet ReadDeclarations(BinaryReader reader) => new(reader.ReadUInt32(), ReadArray(reader, static x => new Declaration(
        x.ReadString(), x.ReadString(), (DeclarationKind)x.ReadByte(), x.ReadUInt32(), ReadNames(x), ReadNames(x), ReadNames(x))));

    public static void WriteDeclarations(BinaryWriter writer, DeclarationSet declarations)
    {
        writer.Write(declarations.Overrides);
        WriteArray(writer, declarations.Declarations, static (writer, x) =>
        {
            writer.Write(x.Owner);
            writer.Write(x.Key);
            writer.Write((byte)x.Kind);
            writer.Write(x.Hash);
            WriteNames(writer, x.Names);
            WriteNames(writer, x.Types);
            WriteNames(writer, x.Values);
        });
    }

    private static string GetHash(byte[] ir) => Convert.ToHexString(SHA256.HashData(ir), 0, 16);

    private static uint[] ReadNames(BinaryReader reader) => ReadArray(reader, static x => x.ReadUInt32());

    private static void WriteNames(BinaryWriter writer, uint[] names) => WriteArray(writer, names, static (writer, x) => writer.Write(x));

    private static T[] ReadArray<T>(BinaryReader reader, Func<BinaryReader, T> read)
    {
        int count = reader.Read7BitEncodedInt();
        if (count == 0)
        {
            return [];
        }

        var items = new T[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = read(reader);
        }

        return items;
    }

    private static void WriteArray<T>(BinaryWriter writer, T[] items, Action<BinaryWriter, T> write)
    {
        writer.Write7BitEncodedInt(items.Length);
        foreach (T item in items)
        {
            write(writer, item);
        }
    }
}
