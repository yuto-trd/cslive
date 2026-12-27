using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Cslive.Cli;
using Cslive.Compilation;
using Cslive.Interpretation;
using Cslive.Interpretation.Incremental;
using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Cslive.Tests;

/// <summary>
/// 宣言を編集すると、影響を受けるメソッドだけが変換し直され、結果は最初から変換した場合と同じになること。
/// </summary>
public sealed partial class ConversionTests : IDisposable
{
    /// <summary>編集する側。</summary>
    private const string Library = """
        using System.Collections.Generic;
        namespace Lib
        {
            public static class Settings
            {
                public const int Limit = 10;
                public const int Twice = Limit * 2;
            }

            public enum Level { Low, High }
            public interface IShape { }
            public class Shape { public Shape(int size = 1) { } public int Size => 1; }
            public class Box : Shape { }
            public class Items { public List<int>.Enumerator GetEnumerator() => new List<int> { 1 }.GetEnumerator(); }

            public class Store
            {
                public Box Box { get; } = new();
                public Items Items { get; } = new();
                public string Find(object key) => "object";
                public int Count(int limit = 5) => limit;
            }

            public record Point(int X, int Y);
            public static class Extensions { public static string Show(this object value) => "object"; }
        }
        """;

    /// <summary>使う側。1 行に 1 つずつ、使い方の違うメソッドを並べる。</summary>
    private const string User = """
        using Lib;
        using Alias = Lib.Shape;
        namespace App;
        public class User(Store store)
        {
            public int Constant() => Settings.Twice;
            public int DefaultValue() => store.Count();
            public Level Enum() => Level.High;
            public string Overload() => store.Find("key");
            public string Extension() => "text".Show();
            public object New() => new Shape();
            public object NewByAlias() => new Alias();
            public int Inferred() { var box = store.Box; return box.Size; }
            public int Loop() { int sum = 0; foreach (var item in store.Items) { sum += item; } return sum; }
            public int Pattern(object value) => value is Point(var x, var y) ? x + y : 0;
            public string Unrelated(int value) => $"{value + 1}";
        }
        """;

    private static readonly LocalPaths s_paths = new("/source", "/workspace", "", UsesTokens: true);

    private static readonly MetadataReference[] s_references =
        [.. Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "System*.dll").Where(IsManaged).Select(x => MetadataReference.CreateFromFile(x))];

    private static readonly MetadataReference s_engine = MetadataReference.CreateFromFile(
        Path.Combine(Path.GetDirectoryName(CsliveFixture.GetMetadata("CslivePath"))!, "engine", "Cslive.Runtime.dll"));

    private readonly string _directory = Directory.CreateTempSubdirectory("cslive-conversion-").FullName;

    /// <summary>編集前、編集後、変換し直すべきメソッドの一覧。</summary>
    public static TheoryData<string, string, string> Edits => new()
    {
        // 使っていないものが増えても影響しない
        { "class Store", "class Unused { public void Clear() { } } public class Store", "" },
        { "public Box Box", "private int _count; public void Clear() => _count = 0; public Box Box", "" },

        // ほかの定数や別名を通して使っている場合にも伝わる
        { "Limit = 10", "Limit = 20", "Constant" },
        { "Shape(int size = 1)", "Shape(int size = 2)", "New NewByAlias" },
        { "int limit = 5", "int limit = 6", "DefaultValue" },
        { "Low, High", "Low, Middle, High", "Enum" },

        // 引数の型がより近いものが増えて、呼び出し先が変わる
        { "public string Find(", "public string Find(string key) => \"string\"; public string Find(", "Overload" },
        { "public static string Show(", "public static string Show(this string value) => \"string\"; public static string Show(", "Extension" },

        // 名前を書かずに使うもの
        { "List<int>.Enumerator GetEnumerator() => new List<int>", "List<short>.Enumerator GetEnumerator() => new List<short>", "Loop" },
        { "Point(int X", "Point(short X", "Pattern" },

        // 型の性質が変わると、その型の名前を書いていないメソッドにも影響する
        { "class Box : Shape", "class Box : Shape, IShape", "Inferred" },
        { "class Shape", "class Shape : IShape", "New NewByAlias Inferred" },
        { "class Items", "struct Items", "Loop" },
        { "class Shape {", "class Shape { public static implicit operator int(Shape x) => 1;", "New NewByAlias Inferred" },

        // 同じ名前の型が、より近い場所に増える
        { "namespace Lib", "namespace App { public static class Settings { public const int Twice = 5; } }\nnamespace Lib", "Constant" },
    };

    [ModuleInitializer]
    internal static void Initialize() => SdkAssemblyResolver.Register(SdkResolver.Resolve(AppContext.BaseDirectory).SdkDirectory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [MemberData(nameof(Edits))]
    public void 同じプロジェクトの宣言を編集する(string oldText, string newText, string affected)
    {
        string edited = Edit(Library, oldText, newText);
        Convert("cache", Compile("App", [], ("Library.cs", Library), ("User.cs", User)));

        InterpretedModule module = Convert("cache", Compile("App", [], ("Library.cs", edited), ("User.cs", User)));

        Assert.Equal(affected, GetNames(module));
        Convert("clean", Compile("App", [], ("Library.cs", edited), ("User.cs", User)));
        Assert.Equal(Describe("clean"), Describe("cache"));
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public void 参照先のプロジェクトの宣言を編集する(string oldText, string newText, string affected)
    {
        byte[] before = EmitReference(Library), after = EmitReference(Edit(Library, oldText, newText));
        NameChanges changes = Compare(before, after);
        Convert("cache", Compile("App", [before], ("User.cs", User)));

        // 影響がないと判断した参照元は、読み込みもせずに飛ばすことになる
        if (affected.Length > 0)
        {
            Assert.True(new ModuleInterpreter(GetPath("cache"), GetIrPath("cache"), s_paths).IsAffected(changes));
        }

        InterpretedModule module = Convert("cache", Compile("App", [after], ("User.cs", User)), changes);

        Assert.Equal(affected, GetNames(module));
        Convert("clean", Compile("App", [after], ("User.cs", User)));
        Assert.Equal(Describe("clean"), Describe("cache"));
    }

    [Fact]
    public void 書き込みの途中で強制終了した記録は使わない()
    {
        CSharpCompilation original = Compile("App", [], ("A.cs", "class A { int M() => 1; }"));
        Convert("cache", original);
        byte[] record = File.ReadAllBytes(GetPath("cache"));
        Convert("cache", Compile("App", [], ("A.cs", "class A { int M() => 2; }")));

        // IR のファイルだけが新しくなり、その後でソースを元に戻した
        File.WriteAllBytes(GetPath("cache"), record);
        Convert("cache", original);

        Convert("clean", original);
        Assert.Equal(Describe("clean"), Describe("cache"));
    }

    private static string Edit(string source, string oldText, string newText)
    {
        Assert.Contains(oldText, source);
        return source.Replace(oldText, newText);
    }

    private static CSharpCompilation Compile(string name, byte[][] references, params (string Path, string Text)[] sources)
    {
        var compilation = CSharpCompilation.Create(
            name,
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Text, path: x.Path, encoding: Encoding.UTF8)),
            [.. s_references, .. references.Select(x => MetadataReference.CreateFromImage(x))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(), x => x.Severity == DiagnosticSeverity.Error);
        return compilation;
    }

    private static byte[] EmitReference(string library)
    {
        var stream = new MemoryStream();
        Assert.True(Compile("Lib", [], ("Library.cs", library)).Emit(stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false)).Success);
        return stream.ToArray();
    }

    private static NameChanges Compare(byte[] before, byte[] after)
    {
        DeclarationSet current = MetadataDeclarationReader.Read(after);
        var changes = new NameChanges();
        changes.Compare(
            new Dictionary<string, DeclarationSet> { [""] = MetadataDeclarationReader.Read(before) },
            new Dictionary<string, DeclarationSet> { [""] = current });
        changes.Propagate([current]);
        return changes;
    }

    /// <summary>前回の結果があれば引き継いで変換する。</summary>
    private InterpretedModule Convert(string cache, CSharpCompilation compilation, NameChanges? references = null)
    {
        var interpreter = new ModuleInterpreter(GetPath(cache), GetIrPath(cache), s_paths);
        interpreter.Analyze(compilation, [.. compilation.SyntaxTrees], "", references ?? new NameChanges(), s_engine);
        Assert.DoesNotContain(interpreter.GetDiagnostics(default), x => x.Severity == DiagnosticSeverity.Error);
        interpreter.Lower(default);
        InterpretedModule module = interpreter.CreateModule("", default);
        Assert.DoesNotContain((module.Shell ?? interpreter.CreateShell(default)).GetDiagnostics(), x => x.Severity == DiagnosticSeverity.Error);
        File.WriteAllBytes(GetIrPath(cache), module.Ir);
        interpreter.Save();
        return module;
    }

    /// <summary>変換し直した、使う側のメソッドの名前。</summary>
    private static string GetNames(InterpretedModule module)
        => string.Join(' ', module.LoweredMethods.Where(x => x.StartsWith("User.cs"))
            .Select(x => NamePattern().Match(User.Split('\n')[int.Parse(x.Split(':')[1]) - 1]).Groups[1].Value));

    /// <summary>メソッドの番号は変換の履歴によって変わるので、番号を除いて比べられる形にする。</summary>
    private Dictionary<string, string> Describe(string cache)
    {
        var ir = new IrFile(File.ReadAllBytes(GetIrPath(cache)));
        return ModuleCache.Load(GetPath(cache), GetIrPath(cache))!.Files.Values.SelectMany(x => x.Methods)
            .ToDictionary(x => x.Key, x => x.Ir is null ? x.Reason.English : ir.GetFunction(x.Id).ToString());
    }

    private string GetIrPath(string cache) => GetPath(cache) + IrFile.Extension;

    private string GetPath(string cache) => Path.Combine(_directory, cache);

    private static bool IsManaged(string path)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"(\w+)\(")]
    private static partial Regex NamePattern();
}
