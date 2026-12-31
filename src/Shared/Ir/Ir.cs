using System.Text;

namespace Cslive.Ir;

/// <summary>
/// 中間表現 (IR) の命令。CLI が Roslyn の制御フローグラフから組み立て、アプリ側のエンジンが解釈または JIT する。
/// 各命令のオペランドの並びは、組み立てる側 (Lowerer) と読む側 (NodeBuilder) の約束事になる。
/// </summary>
internal enum Op : byte
{
    // 式
    Const,            // 型, 値
    Default,          // 型
    TypeOf,           // 型
    Local,            // スロット番号
    Field,            // 対象?, 宣言型, 名前
    Element,          // 配列, 添字[]
    Length,           // 配列
    Call,             // メソッド, 対象?, 引数[], CallKind, 制約の型?
    DelegateInvoke,   // デリゲート, 引数[]
    LocalFunctionCall, // スロット番号, 引数[]
    New,              // コンストラクター, 引数[]
    NewArray,         // 要素の型, 次元の長さ[]
    ArrayInit,        // 要素の型, 値[]
    Unary,            // UnaryOp, 値, checked
    Binary,           // BinaryOp, 左, 右, checked
    AndAlso,          // 左, 右
    OrElse,           // 左, 右
    Conditional,      // 条件, 真, 偽
    Convert,          // 値, 型, checked
    TypeIs,           // 値, 型
    TypeAs,           // 値, 型
    IsNull,           // 値
    Assign,           // 格納先, 値
    Update,           // 格納先, 元の値を入れるスロット, 新しい値, 元の値を結果とするか
    Sequence,         // 式[], 結果?
    Lambda,           // デリゲートの型, 関数, 窓口のクラス?
    MethodDelegate,   // デリゲートの型, メソッド, 対象?, CallKind
    LocalFunctionDelegate, // デリゲートの型, スロット番号, 窓口のクラス?
    Concat,           // 値[]
    Interpolate,      // 部品[] (文字列定数または Hole)
    Hole,             // 値, 幅, 書式?
    Anonymous,        // 型, 値[]
    AnonymousMember,  // 対象, 番号
    NullableValue,    // 値 (null なら例外)
    RefArgument,      // 格納先, RefKind
    SpanArgument,     // 値, Span の型 (配列や文字列から Span への変換)
    AwaitResult,      // 型 (直前の Await の結果)

    // 文 (式も文になる)
    Box,              // 新しい箱を作るスロット[]
    LocalFunction,    // スロット番号, 関数

    // ブロックの終わり
    Jump,             // 行き先
    Branch,           // 条件, 真のときの行き先, 偽のときの行き先
    Return,           // 値?
    Throw,            // 例外
    Rethrow,          // 例外のスロット
    EndFinally,
    EndFilter,        // 例外フィルターが条件を満たさなかった
    Await,            // 待つ値, GetAwaiter? (拡張メソッドの場合だけ), 再開する位置, 中断するなら手放すスロット[]
    YieldReturn,      // 値, 再開する位置, 手放すスロット[]

    Block,            // 文[], 終わり, 領域の番号
    Region,           // RegionKind, 親の領域, 先頭のブロック, 対になる Try の領域, 例外の型?, スロット[]
    Function,         // FunctionInfo, ブロック[], 領域[]
}

internal enum BinaryOp : byte
{
    Add, Subtract, Multiply, Divide, Remainder,
    And, Or, Xor, ShiftLeft, ShiftRight, UnsignedShiftRight,
    Equal, NotEqual, LessThan, LessThanOrEqual, GreaterThan, GreaterThanOrEqual,
}

internal enum UnaryOp : byte
{
    Negate, OnesComplement, Not,
}

internal enum CallKind : byte
{
    /// <summary>通常の呼び出し。仮想メソッドなら実行時の型で決まる。</summary>
    Normal,

    /// <summary>`base.M()` のように、仮想メソッドでも指定したものをそのまま呼ぶ。</summary>
    NonVirtual,

    /// <summary>`T.M()` のように、型引数の実際の型が持つ静的メソッドを呼ぶ。</summary>
    Constrained,
}

internal enum RefKind : byte
{
    Ref = 1,
    Out = 2,

    /// <summary>値を読むだけの引数。写しを渡してもよい。</summary>
    In = 3,

    /// <summary>書き換えないが、変数そのものへの参照が必要な引数。`Unsafe` のように、隣の要素まで読むものがある。</summary>
    ReadOnlyRef = 4,
}

/// <summary>例外処理の領域。Try 以外の領域は、対になる Try の外側にあるものとして扱う。</summary>
internal enum RegionKind : byte
{
    Root,
    Try,

    /// <summary>スロット: 例外</summary>
    Filter,

    /// <summary>スロット: 例外。フィルターがある場合は、直前の領域が対応する Filter になる。</summary>
    Catch,

    Finally,

    /// <summary>await を含む finally。途中で中断できるように、例外と行き先をスロットに退避する。スロット: 例外, 行き先</summary>
    AsyncFinally,
}

[Flags]
internal enum FunctionFlags : byte
{
    None = 0,
    Async = 1,
    Iterator = 2,

    /// <summary>スロット 0 が this。</summary>
    Instance = 4,

    /// <summary>コンストラクター。readonly フィールドを書き換えられる。</summary>
    Constructor = 8,

    /// <summary>out 引数がある。</summary>
    HasOutParameters = 16,

    /// <summary>構造体のメソッドで、this を参照で受け取って書き換えることができる。</summary>
    MutableThis = 32,

    /// <summary>アプリの入口 (Main など)。プロセスの中で一度しか実行されない。</summary>
    EntryPoint = 64,
}

internal sealed class IrNode(Op op, params object?[] operands)
{
    public Op Op { get; } = op;

    // 配列を 1 つだけ渡すと、C# の規則では配列そのものがオペランドの一覧になってしまうので、1 つのオペランドとして包み直す
    public object?[] Operands { get; } = operands.GetType() == typeof(object[]) ? operands : [operands];

    /// <summary>文に対応するソースの行番号 (1 始まり)。不明なら 0。</summary>
    public int Line { get; set; }

    public override string ToString()
    {
        var builder = new StringBuilder();
        Append(builder, this, 0);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, object? value, int depth)
    {
        switch (value)
        {
            case IrNode node:
                builder.Append('\n').Append(' ', depth * 2).Append(node.Op);
                foreach (object? operand in node.Operands)
                {
                    builder.Append(' ');
                    Append(builder, operand, depth + 1);
                }

                break;
            case Array array:
                builder.Append('[');
                foreach (object? item in array)
                {
                    Append(builder, item, depth);
                    builder.Append(' ');
                }

                builder.Append(']');
                break;
            case MethodRef method:
                builder.Append(method.DeclaringType).Append("::").Append(method.Name).Append('(').AppendJoin(", ", method.ParameterTypes).Append(')');
                break;
            case FunctionInfo function:
                builder.Append(function.Name).Append(" slots=[").AppendJoin(", ", function.SlotTypes).Append(']');
                break;
            default:
                builder.Append(value ?? "-");
                break;
        }
    }
}

/// <summary>関数 (メソッド、ラムダ、ローカル関数) の情報。変数は番号の付いたスロットで表す。</summary>
internal sealed class FunctionInfo
{
    /// <summary>ラムダの名前。外側の関数の名前の後ろに付く。</summary>
    public const string LambdaSuffix = ".<lambda>";

    public required string Name { get; init; }

    public required FunctionFlags Flags { get; init; }

    /// <summary>this を除いた引数の数。スロットは this、引数、ローカル変数の順に並ぶ。</summary>
    public required int ParameterCount { get; init; }

    /// <summary>引数の名前。リフレクションから見えるようにするためのもので、名前が殻に残っているメソッドでは空。</summary>
    public required string[] ParameterNames { get; init; }

    public required string ReturnType { get; init; }

    /// <summary>各スロットの型。ローカル関数が入るスロットは空文字列。</summary>
    public required string[] SlotTypes { get; init; }

    /// <summary>内側の関数に捕捉されるため、箱 (StrongBox) に入れる必要があるスロット。</summary>
    public required int[] BoxedSlots { get; init; }

    /// <summary>捕捉した変数の、外側の関数でのスロット番号。</summary>
    public required int[] CapturedFrom { get; init; }

    /// <summary>捕捉した変数の、この関数でのスロット番号。CapturedFrom と対になる。</summary>
    public required int[] CapturedTo { get; init; }

    /// <summary><see cref="CapturedNames"/> の中で、変数ではなく this を表すもの。</summary>
    public const string CapturedThis = "<this>";

    /// <summary>捕捉した変数の名前。CapturedFrom と対になる。編集の前後で、同じ変数を対応させるために使う。</summary>
    public required string[] CapturedNames { get; init; }

    /// <summary>ソースファイルのパス。</summary>
    public required string File { get; init; }
}

/// <summary>呼び出すメソッド。参照アセンブリと実装アセンブリではトークンが違うため、名前と引数の型で特定する。</summary>
internal sealed class MethodRef
{
    public required string DeclaringType { get; init; }

    public required string Name { get; init; }

    /// <summary>メソッド定義の引数の型。型引数は !0 (型) や !!0 (メソッド) と書く。参照渡しは末尾に &amp; を付ける。</summary>
    public required string[] ParameterTypes { get; init; }

    public string[] TypeArguments { get; init; } = [];

    /// <summary>変換演算子は戻り値の型だけが違うことがある。それ以外では空にする。</summary>
    public string ReturnType { get; init; } = "";

    /// <summary>解釈実行の対象になっているメソッドの番号。それ以外は -1。</summary>
    public int Id { get; init; } = -1;
}
