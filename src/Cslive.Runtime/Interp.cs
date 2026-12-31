using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>コンパイル済みのアセンブリに埋め込まれた「殻」のメソッドから呼ばれる入口。</summary>
[StackTraceHidden]
public static class Interp
{
    static Interp()
    {
        // 捕まえられなかった例外は CLR が表示する。その前に、スタックトレースを利用者のソースの位置に書き換えておく
        AppDomain.CurrentDomain.UnhandledException += static (_, e) =>
        {
            for (var exception = e.ExceptionObject as Exception; exception is not null; exception = exception.InnerException)
            {
                SourceTrace.Apply(exception, null, 0, isVisible: false);
            }
        };

        LiveUpdate.Start();

        // cslive 自体の開発用。通常は隠しているエンジン内部の呼び出しも含めて表示する
        if (Environment.GetEnvironmentVariable("CSLIVE_DEBUG") == "1")
        {
            AppDomain.CurrentDomain.UnhandledException += static (_, e) =>
            {
                foreach (StackFrame frame in new StackTrace((Exception)e.ExceptionObject, fNeedFileInfo: true).GetFrames())
                {
                    MethodBase? method = frame.GetMethod();
                    Console.Error.WriteLine($"  [cslive] {method?.DeclaringType?.Name}.{method?.Name} {Path.GetFileName(frame.GetFileName())}:{frame.GetFileLineNumber()}");
                }
            };
        }
    }

    /// <summary>型引数のない場所で宣言されたメソッドの入口。モジュール全体で 1 つの配列を共有する。</summary>
    /// <param name="slots">配列を持つクラス。</param>
    /// <param name="count">モジュール内のメソッドの数。</param>
    public static InterpretedMethod[] GetAll(Type slots, int count)
    {
        var methods = new InterpretedMethod[count];
        for (int id = 0; id < count; id++)
        {
            methods[id] = new InterpretedMethod(slots, id);
        }

        InterpretedMethod.Register(slots, methods);
        return methods;
    }

    /// <param name="slots">殻のメソッドと同じ型の中に作られた、入れ物のクラス。型引数も同じ順に持つ。</param>
    /// <param name="id">モジュール内でのメソッドの番号。</param>
    public static InterpretedMethod Get(Type slots, int id) => InterpretedMethod.Get(slots, id);
}

/// <summary>解釈実行するメソッド。ジェネリックな場合は、型引数の組ごとに 1 つずつ作られる。</summary>
[StackTraceHidden]
public sealed partial class InterpretedMethod
{
    /// <summary>殻を作る側と共有する、入れ物のクラスの名前。</summary>
    internal const string SlotsName = "__cslive";

    private const BindingFlags SlotMembers = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // ジェネリックなものなど、個別に入口を持つメソッド
    private static readonly TypeCache<ConcurrentDictionary<int, InterpretedMethod>> s_methods = new(static _ => new());

    // GetAll で作った配列。型引数のない場所で宣言されたメソッドは、すべてここにある
    private static readonly ConditionalWeakTable<Type, InterpretedMethod[]> s_tables = [];

    private readonly Type _slots;
    private readonly int _id;
    private volatile FunctionCode? _code;
    private Delegate? _typed;

    // デリゲートの型だけで決まるので、本体が編集されても使い続けられる
    private MethodInvoker? _typedInvoker;

    internal InterpretedMethod(Type slots, int id)
    {
        _slots = slots;
        _id = id;
    }

    /// <summary>引数を配列で渡す呼び出し。out 引数の結果と、構造体の this の変化は配列に書き戻す。</summary>
    /// <param name="arguments">インスタンスメソッドでは先頭が this になる。</param>
    public object? Call(object?[] arguments) => RunCore(arguments, keepsWrites: true);

    /// <summary>殻を経由しない、解釈実行中のコードからの呼び出し。例外で終わった場合の、引数への書き込みは反映しない。</summary>
    internal object? CallDirectly(object?[] arguments) => RunCore(arguments, keepsWrites: false);

    /// <summary>これまでに使われた、またはこれから使われうるメソッド。</summary>
    internal static IEnumerable<InterpretedMethod> Known => s_tables.SelectMany(static x => x.Value).Concat(s_methods.Values.SelectMany(static x => x.Values));

    internal Assembly Assembly => _slots.Assembly;

    internal int Id => _id;

    internal Type Slots => _slots;

    /// <summary>今の本体。まだ実行されていなければ null。</summary>
    internal FunctionCode? Code => _code;

    internal static void Register(Type slots, InterpretedMethod[] methods) => s_tables.TryAdd(slots, methods);

    internal static InterpretedMethod Get(Type slots, int id)
        => s_methods.Get(slots).GetOrAdd(id, static (id, slots) => new InterpretedMethod(slots, id), slots);

    /// <summary>
    /// 番号の付いたメソッドが解釈実行の対象かどうか。編集によって、番号はそのままでネイティブに変わることもある。
    /// </summary>
    internal static bool Exists(MethodInfo method, int id) => id >= 0 && IrModule.For(method.Module.Assembly).Contains(id);

    /// <summary>殻のメソッドに対応するものを探す。</summary>
    internal static InterpretedMethod Find(MethodInfo method, int id)
    {
        Type declaring = method.DeclaringType!;
        Type definition = declaring.IsGenericType ? declaring.GetGenericTypeDefinition() : declaring;
        string name = method.IsGenericMethod ? $"{SlotsName}_{id}`{method.GetGenericArguments().Length}" : SlotsName;
        Type? slots = definition.GetNestedType(name, BindingFlags.NonPublic);
        if (slots?.GetField($"M{id}", SlotMembers) is null)
        {
            Type table = method.Module.Assembly.GetType(SlotsName, throwOnError: true)!;
            return (s_tables.TryGetValue(table, out InterpretedMethod[]? methods) ? methods : (InterpretedMethod[])table.GetField("M", SlotMembers)!.GetValue(null)!)[id];
        }

        return Get(slots.IsGenericTypeDefinition ? slots.MakeGenericType([.. declaring.GetGenericArguments(), .. method.GetGenericArguments()]) : slots, id);
    }

    /// <summary>殻を経由せずに呼び出す準備をする。殻を呼べば起きるはずの静的コンストラクターの実行を補う。</summary>
    internal static InterpretedMethod Prepare(MethodInfo method, int id)
    {
        Type declaring = method.DeclaringType!;
        if ((declaring.Attributes & TypeAttributes.BeforeFieldInit) == 0)
        {
            RuntimeHelpers.RunClassConstructor(declaring.TypeHandle);
        }

        return Find(method, id);
    }

    /// <summary>JIT した結果を殻から直接呼べるようにする。</summary>
    /// <returns>型付きのデリゲートで表せる場合だけ true。</returns>
    internal bool TryCompile(FunctionCode code)
    {
        // out 引数を持つものは、殻が専用のデリゲート型と、それを入れるフィールドを宣言している
        FieldInfo? field = code.HasReferenceParameters ? _slots.GetField($"F{_id}", SlotMembers) : null;
        if ((field?.FieldType ?? (code.HasReferenceParameters ? null : Delegates.GetEntryType(code))) is not { } type)
        {
            return false;
        }

        Delegate compiled = Emitter.CompileMethod(code, this, type);
        lock (code)
        {
            if (!code.IsRetired)
            {
                _typedInvoker = MethodInvoker.Create(type.GetMethod("Invoke")!);
                Volatile.Write(ref _typed, compiled);
                field?.SetValue(null, compiled);
            }
        }

        return true;
    }

    /// <summary>本体を編集後のものに差し替える。次の呼び出しから使われる。</summary>
    /// <param name="replacement">差し替える先。null なら、次に呼ばれたときに読み込む。</param>
    internal void Replace(FunctionCode? replacement)
    {
        if (_code is not { } old)
        {
            return;
        }

        lock (old)
        {
            old.Retire();
            _code = replacement;
            _typed = null;
            if (old.HasReferenceParameters)
            {
                _slots.GetField($"F{_id}", SlotMembers)?.SetValue(null, null);
            }
        }
    }

    private object? RunOn<TSelf>(ref TSelf self, object?[] arguments)
    {
        try
        {
            return Run(arguments);
        }
        finally
        {
            // 途中で例外が起きても、それまでの変更は残る
            self = (TSelf)arguments[0]!;
        }
    }

    private object? Run(object?[] arguments)
    {
        bool isCompleted = false;
        try
        {
            object? result = RunCore(arguments, keepsWrites: true);
            isCompleted = true;
            return result;
        }
        catch (Exception e) when (SourceTrace.Publish(e))
        {
            throw;
        }
        finally
        {
            if (!isCompleted)
            {
                SourceTrace.Complete();
            }
        }
    }

    /// <param name="keepsWrites">途中で例外が起きても、それまでに引数へ書き込まれた値を配列に反映する。</param>
    private object? RunCore(object?[] arguments, bool keepsWrites)
    {
        FunctionCode code = _code ?? CreateCode();
        code.Prepare();
        Jit.CountCall(code);

        // JIT した結果をリフレクションで呼ぶと、例外が起きたときに書き込みが失われる。JIT が済めば殻は直接呼び出すので、ここでは解釈実行してよい
        if (!(keepsWrites && code.WritesArguments) && Volatile.Read(ref _typed) is { } typed)
        {
            // 参照渡しの引数の結果は、呼び出し後に配列へ書き戻される
            return _typedInvoker!.Invoke(typed, arguments.AsSpan());
        }

        Frame frame = code.CreateFrame(arguments, captured: null);
        if (!code.WritesArguments)
        {
            return code.Run(frame);
        }

        try
        {
            return code.Run(frame);
        }
        finally
        {
            code.CopyArguments(frame, arguments);
        }
    }

    private FunctionCode CreateCode()
    {
        IrModule module = IrModule.For(_slots.Assembly);
        Type[] all = _slots.GetGenericArguments();
        int count = _slots.DeclaringType?.GetGenericArguments().Length ?? 0;
        var context = new TypeContext(_slots.Assembly, all[..count], all[count..]);
        while (true)
        {
            IrFile file = module.File;
            var created = new FunctionCode(file.GetFunction(_id), context, this, parent: null);
#pragma warning disable CS0420 // Interlocked は volatile として扱う
            FunctionCode code = Interlocked.CompareExchange(ref _code, created, null) ?? created;
            if (file == module.File)
            {
                return code;
            }

            // 読み込んでいる間に、編集後のものに差し替わっていた
            Interlocked.CompareExchange(ref _code, null, created);
#pragma warning restore CS0420
        }
    }
}

/// <summary>アセンブリと同じフォルダーに置かれた IR のファイル。必要になったメソッドだけを読み解く。</summary>
[StackTraceHidden]
internal sealed class IrModule
{
    private static readonly ConditionalWeakTable<Assembly, IrModule> s_modules = [];

    private readonly string _path;
    private volatile IrFile _file;

    private IrModule(Assembly assembly)
    {
        Assembly = assembly;
        _path = Path.ChangeExtension(assembly.Location, IrFile.Extension);
        _file = Read();
    }

    /// <summary>これまでに使われたモジュール。</summary>
    public static IEnumerable<IrModule> All => s_modules.Select(static x => x.Value);

    public Assembly Assembly { get; }

    /// <summary>今の IR。アプリの実行中に編集されると、新しいものに差し替わる。</summary>
    public IrFile File
    {
        get => _file;
        set => _file = value;
    }

    public static IrModule For(Assembly assembly) => s_modules.GetValue(assembly, static x => new IrModule(x));

    /// <summary>解釈実行の対象になっているアセンブリかどうか。</summary>
    public static bool Exists(Assembly assembly) => s_modules.TryGetValue(assembly, out _);

    public bool Contains(int id) => id < _file.FunctionCount && !_file.GetBytes(id).IsEmpty;

    /// <summary>ファイルを読み直す。</summary>
    public IrFile Read() => new(System.IO.File.ReadAllBytes(_path), LocalValues.Restore);
}
