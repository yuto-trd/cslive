using System.Collections.Immutable;
using Cslive.Compilation;
using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

/// <summary>1 つのモジュールの中で共通に使う情報。</summary>
internal sealed record LoweringContext(CSharpCompilation Compilation, SymbolNames Names, Lazy<IrStrings> Strings, LocalPaths Paths)
{
    public INamedTypeSymbol Object { get; } = Compilation.GetSpecialType(SpecialType.System_Object);

    public INamedTypeSymbol Boolean { get; } = Compilation.GetSpecialType(SpecialType.System_Boolean);

    public INamedTypeSymbol Int32 { get; } = Compilation.GetSpecialType(SpecialType.System_Int32);

    public INamedTypeSymbol String { get; } = Compilation.GetSpecialType(SpecialType.System_String);

    /// <summary>アプリの入口となるメソッドかどうか。</summary>
    public bool IsEntryPoint(IMethodSymbol method)
        => method.Name is WellKnownMemberNames.EntryPointMethodName or WellKnownMemberNames.TopLevelStatementsEntryPointMethodName
            && SymbolEqualityComparer.Default.Equals(method, Compilation.GetEntryPoint(CancellationToken.None));

    /// <summary>フレームワークの型。参照していないアセンブリにしかない型が必要なら、解釈実行を諦める。</summary>
    public INamedTypeSymbol GetType(string metadataName)
        => Compilation.GetTypeByMetadataName(metadataName) ?? throw new UnsupportedException($"type {metadataName} not found", $"型 {metadataName} が見つかりません");
}

/// <summary>
/// 関数 (メソッド、ラムダ、ローカル関数) 1 つ分の IR を、Roslyn の制御フローグラフから組み立てる。
/// 制御構文の展開は Roslyn に任せ、ここではブロックの分割、変数の割り当て、式の変換だけを行う。
/// </summary>
internal sealed partial class FunctionLowerer
{
    private const string ExceptionType = "[System.Runtime]System.Exception";
    private const string Int32Type = "[System.Runtime]System.Int32";

    private readonly LoweringContext _context;
    private readonly SemanticModel _model;
    private readonly FunctionLowerer? _parent;
    private readonly IMethodSymbol _symbol;
    private readonly int _id;
    private readonly ControlFlowGraph _graph;
    private readonly string _name;
    private readonly bool _isIterator;
    private readonly bool _hasClosures;

    // 変数
    private readonly List<string> _slotTypes = [];
    private readonly Dictionary<ISymbol, int> _slots = new(SymbolEqualityComparer.Default);
    private readonly SortedSet<int> _boxed = [];
    private readonly List<(int From, int To, string Name)> _captured = [];
    private readonly Dictionary<CaptureId, int> _captureSlots = [];
    private readonly Dictionary<CaptureId, LValue> _captureLocations = [];
    private readonly Dictionary<CaptureId, ArrayEnumerator> _arrayEnumerators = [];
    private readonly HashSet<CaptureId> _locationCaptures = [];
    private readonly Dictionary<CaptureId, (IrNode Target, ITypeSymbol Type)> _lockCaptures = [];
    private readonly Dictionary<CaptureId, StringHandler> _stringHandlers = [];
    private int _thisSlot = -1;

    // ブロックと領域
    private readonly List<BlockBuilder> _blocks = [];
    private readonly Dictionary<int, BlockBuilder> _blockByOrdinal = [];
    private readonly List<RegionBuilder> _regions = [];
    private readonly Dictionary<ControlFlowRegion, int> _regionIndices = [];
    private readonly HashSet<ControlFlowRegion> _droppedRegions = [];
    private readonly HashSet<ControlFlowRegion> _mergedRegions = [];
    private readonly List<(IrNode Node, ControlFlowRegion Region)> _pendingBoxes = [];
    private BlockBuilder _current = null!;
    private int _line;
    private int _conditionalDepth;

    private FunctionLowerer(
        LoweringContext context,
        SemanticModel model,
        FunctionLowerer? parent,
        IMethodSymbol symbol,
        ControlFlowGraph graph,
        string name,
        bool isIterator,
        int id = -1)
    {
        _context = context;
        _model = model;
        _parent = parent;
        _symbol = symbol;
        _graph = graph;
        _name = name;
        _isIterator = isIterator;
        _id = id;
        _hasClosures = !graph.LocalFunctions.IsEmpty || GetOperations().Any(x => x is IFlowAnonymousFunctionOperation);
    }

    private SymbolNames Names => _context.Names;

    /// <param name="id">メソッドの番号。</param>
    /// <param name="body">メソッド、アクセサー、式形式のプロパティの本体、またはファイル全体 (トップレベルのコード) の構文。</param>
    /// <returns>IR と、殻に加える窓口のクラスの宣言。</returns>
    public static (IrNode Function, string Facades) LowerMethod(
        LoweringContext context, SemanticModel model, IMethodSymbol symbol, int id, SyntaxNode body, CancellationToken cancellationToken)
    {
        IOperation operation = model.GetOperation(body, cancellationToken) ?? throw new UnsupportedException("the body could not be analyzed", "本体を解析できません");
        ControlFlowGraph graph = operation switch
        {
            IMethodBodyOperation x => ControlFlowGraph.Create(x, cancellationToken),
            IConstructorBodyOperation { Locals.IsEmpty: true } x => ControlFlowGraph.Create(x, cancellationToken),
            IBlockOperation x => ControlFlowGraph.Create(x, cancellationToken),
            _ => throw new UnsupportedException($"body of kind {operation.Kind}", $"本体の種類 {operation.Kind}"),
        };
        string name = $"{symbol.ContainingType.ToDisplayString()}.{GetDisplayName(symbol)}";
        var lowerer = new FunctionLowerer(context, model, null, symbol, graph, name, ContainsYield(body), id);
        return (lowerer.Lower(), string.Concat(lowerer._facades));
    }

    private static string GetDisplayName(IMethodSymbol symbol)
        => $"{(symbol.AssociatedSymbol is { } member ? symbol.MetadataName.Split('_')[0] + "_" + member.Name : symbol.Name)}"
            + $"({string.Join(", ", symbol.Parameters.Select(x => x.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)))})";

    private static bool ContainsYield(SyntaxNode body)
        => body.DescendantNodes(x => x == body || x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax))
            .Any(x => x is YieldStatementSyntax);

    private IrNode Lower()
    {
        CheckReturnType();
        DeclareParameters();
        FindCaptureUses();
        AddRegions(_graph.Root, 0);

        // 先にブロックの入れ物だけを作り、後ろのブロックへの分岐を書けるようにする
        foreach (BasicBlock block in _graph.Blocks)
        {
            if (block.IsReachable && block.Kind == BasicBlockKind.Block && !IsDropped(block.EnclosingRegion))
            {
                _blockByOrdinal.Add(block.Ordinal, new BlockBuilder(_regionIndices[block.EnclosingRegion]));
            }
        }

        // 入口のブロック。最初の領域に入る処理だけを行う
        Append(new BlockBuilder(0));
        End(Op.Jump, GetEdge(_graph.Blocks[0].FallThroughSuccessor!));

        foreach (BasicBlock block in _graph.Blocks)
        {
            if (_blockByOrdinal.TryGetValue(block.Ordinal, out BlockBuilder? builder))
            {
                AppendHandlerEntry(block, builder);
                Append(builder);
                for (int i = 0; i < block.Operations.Length; i++)
                {
                    if (!IsConstructorInitializer(block.Operations[i]))
                    {
                        LowerStatement(block.Operations[i]);
                    }
                    else if (block.Ordinal != 1 || i > 0)
                    {
                        throw new UnsupportedException("constructor initializer whose arguments do not fit in one expression", "引数の評価が 1 つの式に収まらないコンストラクター初期化子");
                    }

                    // `: base(...)` は殻のコンストラクターが実行するので、ここでは何もしない
                }

                LowerBranch(block);
            }
        }

        return Build();
    }

    /// <summary>async メソッドは独自の型も返せるが、エンジンが作れるのは標準の型だけになる。</summary>
    private void CheckReturnType()
    {
        if (_symbol is { IsAsync: true, ReturnsVoid: false }
            && _symbol.ReturnType.OriginalDefinition.ToDisplayString() is not ("System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<TResult>"
                or "System.Threading.Tasks.ValueTask" or "System.Threading.Tasks.ValueTask<TResult>"
                or "System.Collections.Generic.IAsyncEnumerable<T>" or "System.Collections.Generic.IAsyncEnumerator<T>"))
        {
            throw new UnsupportedException($"async method that returns {_symbol.ReturnType.ToDisplayString()}", $"{_symbol.ReturnType.ToDisplayString()} を返す async メソッド");
        }
    }

    private bool IsConstructorInitializer(IOperation operation)
        => _symbol.MethodKind == MethodKind.Constructor && _parent is null
            && operation is IExpressionStatementOperation { Operation: IInvocationOperation { TargetMethod.MethodKind: MethodKind.Constructor } };

    private IrNode Build()
    {
        // どの変数が捕捉されるかは、内側の関数まですべて変換し終えてから分かる
        foreach ((IrNode node, ControlFlowRegion region) in _pendingBoxes)
        {
            node.Operands[0] = region.Locals.Select(x => _slots.GetValueOrDefault(x, -1))
                .Concat(region.LocalFunctions.Select(x => _slots[x]))
                .Where(_boxed.Contains)
                .ToArray();
        }

        for (int i = 0; i < _blocks.Count; i++)
        {
            _blocks[i].Index = i;
        }

        var blocks = new IrNode[_blocks.Count];
        for (int i = 0; i < blocks.Length; i++)
        {
            BlockBuilder block = _blocks[i];
            object?[] operands = block.End!.Operands;
            for (int j = 0; j < operands.Length; j++)
            {
                operands[j] = operands[j] is BlockBuilder target ? target.Index : operands[j];
            }

            blocks[i] = new IrNode(
                Op.Block,
                block.Statements.Where(x => x.Op != Op.Box || ((int[])x.Operands[0]!).Length > 0).ToArray(),
                block.End,
                block.Region);
        }

        IrNode[] regions = [.. _regions.Select(x => new IrNode(Op.Region, x.Kind, x.Parent, x.First?.Index ?? 0, x.Try, x.ExceptionType, x.Slots))];
        if (_symbol.IsAsync || _isIterator)
        {
            SlotLiveness.Annotate(blocks, regions, _slotTypes.Count, _boxed);
        }

        FunctionFlags flags = (_symbol.IsAsync ? FunctionFlags.Async : 0)
            | (_isIterator ? FunctionFlags.Iterator : 0)
            | (_parent is null && !_symbol.IsStatic ? FunctionFlags.Instance : 0)
            | (_symbol.MethodKind == MethodKind.Constructor ? FunctionFlags.Constructor : 0)
            | (_symbol.Parameters.Any(x => x.RefKind == Microsoft.CodeAnalysis.RefKind.Out) ? FunctionFlags.HasOutParameters : 0)
            | (_parent is null && ShellBuilder.PassesThisByReference(_symbol, _isIterator) ? FunctionFlags.MutableThis : 0)
            | (_parent is null && _context.IsEntryPoint(_symbol) ? FunctionFlags.EntryPoint : 0);
        var info = new FunctionInfo
        {
            Name = _name,
            Flags = flags,
            ParameterCount = _symbol.Parameters.Length,
            // `delegate { }` のように書かれていない引数には、C# のコンパイラが名前を付ける
            ParameterNames = _parent is null ? [] : [.. _symbol.Parameters.Select((x, i) => x.Name.Length > 0 ? x.Name : $"<p{i}>")],
            ReturnType = _symbol.ReturnsVoid ? "[System.Runtime]System.Void" : Names.GetType(_symbol.ReturnType),
            SlotTypes = [.. _slotTypes],
            BoxedSlots = [.. _boxed],
            CapturedFrom = [.. _captured.Select(x => x.From)],
            CapturedTo = [.. _captured.Select(x => x.To)],
            CapturedNames = [.. _captured.Select(x => x.Name)],
            File = _context.Paths.Normalize(_model.SyntaxTree.FilePath),
        };
        return new IrNode(Op.Function, info, blocks, regions);
    }

    // ---- 変数 ----

    private void DeclareParameters()
    {
        if (_parent is null && !_symbol.IsStatic)
        {
            _thisSlot = NewSlot(_symbol.ContainingType);
        }

        foreach (IParameterSymbol parameter in _symbol.Parameters)
        {
            // ref 引数は、本物の参照を必要とする使い方 (Interlocked など) が多いのでネイティブコードに任せる
            if (parameter.RefKind == Microsoft.CodeAnalysis.RefKind.Ref)
            {
                throw new UnsupportedException("ref parameter", "ref 引数");
            }

            _slots.Add(parameter, NewSlot(parameter.Type));
        }

        foreach (ControlFlowRegion region in GetRegions(_graph.Root))
        {
            foreach (ILocalSymbol local in region.Locals)
            {
                if (local.RefKind != Microsoft.CodeAnalysis.RefKind.None || local.IsFixed)
                {
                    throw new UnsupportedException("ref local or fixed", "ref ローカル変数または fixed");
                }

                if (!local.HasConstantValue)
                {
                    _slots.TryAdd(local, NewSlot(local.Type));
                }
            }

            foreach (IMethodSymbol function in region.LocalFunctions)
            {
                if (function.IsGenericMethod || function.Parameters.Any(x => x.RefKind == Microsoft.CodeAnalysis.RefKind.Ref) || function.ReturnsByRef || function.ReturnsByRefReadonly)
                {
                    throw new UnsupportedException("local function that is generic or has ref parameters", "ジェネリックまたは参照渡しのローカル関数");
                }

                if (function.Parameters.Any(ShellBuilder.ReceivesEnumeratorToken))
                {
                    throw new UnsupportedException("local function with [EnumeratorCancellation]", "[EnumeratorCancellation] のあるローカル関数");
                }

                CheckReturnType(function);

                _slotTypes.Add("");
                _slots.Add(function, _slotTypes.Count - 1);
            }
        }
    }

    /// <summary>ラムダとローカル関数の戻り値は object に入れて受け渡すので、入れられない型のものは解釈実行できない。</summary>
    private static void CheckReturnType(IMethodSymbol function)
    {
        if (function.ReturnType.IsRefLikeType || ShellBuilder.IsPointer(function.ReturnType))
        {
            string type = function.ReturnType.ToDisplayString();
            throw new UnsupportedException($"lambda or local function that returns {type}", $"{type} を返すラムダまたはローカル関数");
        }
    }

    private int NewSlot(ITypeSymbol type)
    {
        if (type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            throw new UnsupportedException($"variable of type {type.ToDisplayString()}", $"{type.ToDisplayString()} 型の変数");
        }

        return NewSlot(Names.GetType(type));
    }

    private int NewSlot(string type)
    {
        _slotTypes.Add(type);
        return _slotTypes.Count - 1;
    }

    /// <summary>変数のスロット。外側の関数の変数なら、捕捉してこの関数のスロットに割り当てる。</summary>
    private int GetSlot(ISymbol symbol)
    {
        if (_slots.TryGetValue(symbol, out int slot))
        {
            return slot;
        }

        if (_parent is null)
        {
            throw new UnsupportedException($"declaration of variable {symbol.Name} not found", $"変数 {symbol.Name} の宣言が見つかりません");
        }

        int outer = _parent.GetSlot(symbol);
        _parent._boxed.Add(outer);
        slot = NewSlot(_parent._slotTypes[outer]);
        _boxed.Add(slot);
        _captured.Add((outer, slot, symbol.Name));
        _slots.Add(symbol, slot);
        return slot;
    }

    private int GetThisSlot()
    {
        if (_thisSlot < 0)
        {
            // this は書き換えられないので、箱に入れずに値をそのまま引き継ぐ
            int outer = _parent!.GetThisSlot();
            _thisSlot = NewSlot(_parent._slotTypes[outer]);
            _captured.Add((outer, _thisSlot, FunctionInfo.CapturedThis));
        }

        return _thisSlot;
    }

    // ---- 領域 ----

    private static IEnumerable<ControlFlowRegion> GetRegions(ControlFlowRegion region)
        => region.NestedRegions.SelectMany(GetRegions).Prepend(region);

    private void AddRegions(ControlFlowRegion region, int parent)
    {
        if (region.Kind == ControlFlowRegionKind.Root)
        {
            _regions.Add(new RegionBuilder(RegionKind.Root, -1, -1));
        }

        switch (region.Kind)
        {
            case ControlFlowRegionKind.TryAndCatch:
                int body = AddRegion(region.NestedRegions[0], RegionKind.Try, parent, -1);
                foreach (ControlFlowRegion handler in region.NestedRegions.Skip(1))
                {
                    int slot = NewSlot(ExceptionType);
                    string type = Names.GetType(handler.ExceptionType!);
                    if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
                    {
                        _regions.Add(new RegionBuilder(RegionKind.Filter, parent, body) { ExceptionType = type, Slots = [slot] });
                        _regions.Add(new RegionBuilder(RegionKind.Catch, parent, body) { ExceptionType = type, Slots = [slot] });
                        int filter = _regions.Count - 2;
                        Map(handler.NestedRegions[0], filter);
                        Map(handler.NestedRegions[1], filter + 1);
                    }
                    else
                    {
                        _regions.Add(new RegionBuilder(RegionKind.Catch, parent, body) { ExceptionType = type, Slots = [slot] });
                        Map(handler, _regions.Count - 1);
                    }
                }

                break;
            case ControlFlowRegionKind.TryAndFinally when IsArrayEnumeratorDisposal(region.NestedRegions[1]):
                // 配列の foreach には、後始末が必要なものがない
                Map(region.NestedRegions[0], parent);
                _mergedRegions.Add(region.NestedRegions[0]);
                _droppedRegions.Add(region.NestedRegions[1]);
                break;
            case ControlFlowRegionKind.TryAndFinally:
                int target = AddRegion(region.NestedRegions[0], RegionKind.Try, parent, -1);
                ControlFlowRegion final = region.NestedRegions[1];
                bool isAsync = _symbol.IsAsync && GetBlocks(final).Any(x => GetOperations(x).Any(y => y is IAwaitOperation));
                _regions.Add(new RegionBuilder(isAsync ? RegionKind.AsyncFinally : RegionKind.Finally, parent, target)
                {
                    Slots = isAsync ? [NewSlot(ExceptionType), NewSlot(Int32Type)] : [],
                });
                Map(final, _regions.Count - 1);
                break;
            case ControlFlowRegionKind.ErroneousBody or ControlFlowRegionKind.StaticLocalInitializer:
                throw new UnsupportedException($"region {region.Kind}", $"領域 {region.Kind}");
            default:
                Map(region, parent);
                break;
        }

        int AddRegion(ControlFlowRegion source, RegionKind kind, int parentIndex, int tryIndex)
        {
            _regions.Add(new RegionBuilder(kind, parentIndex, tryIndex));
            int index = _regions.Count - 1;
            Map(source, index);
            return index;
        }

        void Map(ControlFlowRegion source, int index)
        {
            _regionIndices[source] = index;
            foreach (ControlFlowRegion nested in source.NestedRegions)
            {
                AddRegions(nested, index);
            }
        }
    }

    private bool IsDropped(ControlFlowRegion region)
    {
        for (ControlFlowRegion? current = region; current is not null; current = current.EnclosingRegion)
        {
            if (_droppedRegions.Contains(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>例外処理の領域の先頭なら、領域に入るときの準備を行うブロックを前に置く。</summary>
    private void AppendHandlerEntry(BasicBlock block, BlockBuilder builder)
    {
        BlockBuilder first = builder;
        List<ControlFlowRegion> entered = [];
        for (ControlFlowRegion? region = block.EnclosingRegion; region is not null && region.FirstBlockOrdinal == block.Ordinal; region = region.EnclosingRegion)
        {
            entered.Add(region);
            bool isEntry = region.Kind is ControlFlowRegionKind.Filter or ControlFlowRegionKind.Finally
                || (region.Kind == ControlFlowRegionKind.Catch && region.EnclosingRegion!.Kind != ControlFlowRegionKind.FilterAndHandler);
            if (isEntry)
            {
                if (region.Kind == ControlFlowRegionKind.Filter)
                {
                    entered.Add(region.EnclosingRegion!);
                }

                entered.Reverse();
                if (NeedsEntry(entered))
                {
                    first = new BlockBuilder(_regionIndices[region]);
                    Append(first);
                    EnterRegions(entered);
                    End(Op.Jump, builder);
                }

                _regions[_regionIndices[region]].First = first;
                return;
            }

            if (region.Kind == ControlFlowRegionKind.Try && !_mergedRegions.Contains(region))
            {
                _regions[_regionIndices[region]].First = first;
            }
        }

        // フィルター付きの catch の先頭。フィルターから分岐して入ってくるので、準備はその分岐が行う
        for (ControlFlowRegion? region = block.EnclosingRegion; region is not null && region.FirstBlockOrdinal == block.Ordinal; region = region.EnclosingRegion)
        {
            if (region.Kind == ControlFlowRegionKind.Catch)
            {
                _regions[_regionIndices[region]].First = first;
            }
        }
    }

    private bool NeedsEntry(IEnumerable<ControlFlowRegion> entered)
        => entered.Any(x => (_hasClosures && (!x.Locals.IsEmpty || !x.LocalFunctions.IsEmpty)) || GetPartiallyAssigned(x).Any());

    /// <summary>
    /// 初期値なしで宣言され、`p.X = 1; p.Y = 2;` のようにフィールドごとに代入されうる構造体の変数。
    /// 値の入っていない変数のフィールドには代入できないので、先に既定値を入れておく必要がある。
    /// </summary>
    private IEnumerable<ISymbol> GetPartiallyAssigned(ControlFlowRegion region)
    {
        IEnumerable<ISymbol> locals = region.Locals.Where(x => IsStruct(x.Type) && x.DeclaringSyntaxReferences is [var declaration]
            && declaration.GetSyntax() is VariableDeclaratorSyntax { Initializer: null });
        return region.Kind == ControlFlowRegionKind.Root
            ? locals.Concat(_symbol.Parameters.Where(x => x.RefKind == Microsoft.CodeAnalysis.RefKind.Out && IsStruct(x.Type)))
            : locals;

        static bool IsStruct(ITypeSymbol type) => type is { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None, OriginalDefinition.SpecialType: SpecialType.None };
    }

    /// <summary>領域に入るときに、捕捉される変数の新しい箱と、ローカル関数を用意する。</summary>
    private void EnterRegions(IEnumerable<ControlFlowRegion> entered)
    {
        foreach (ControlFlowRegion region in entered)
        {
            if (_hasClosures && !(region.Locals.IsEmpty && region.LocalFunctions.IsEmpty))
            {
                var boxes = new IrNode(Op.Box, (object?)null);
                _pendingBoxes.Add((boxes, region));
                _current.Statements.Add(boxes);
            }

            foreach (ISymbol symbol in GetPartiallyAssigned(region))
            {
                int slot = GetSlot(symbol);
                _current.Statements.Add(new IrNode(Op.Assign, new IrNode(Op.Local, slot), new IrNode(Op.Default, _slotTypes[slot])));
            }

            foreach (IMethodSymbol function in region.LocalFunctions)
            {
                ControlFlowGraph graph = _graph.GetLocalFunctionControlFlowGraph(function);
                SyntaxNode syntax = function.DeclaringSyntaxReferences[0].GetSyntax();
                var inner = new FunctionLowerer(_context, _model, this, function, graph, $"{_name}.{function.Name}", ContainsYield(syntax));
                _current.Statements.Add(new IrNode(Op.LocalFunction, GetSlot(function), inner.Lower()));
            }
        }
    }

    // ---- ブロック ----

    private void Append(BlockBuilder block)
    {
        _blocks.Add(block);
        _current = block;
    }

    private void Emit(IrNode statement)
    {
        CheckEmittable();
        statement.Line = _line;
        _current.Statements.Add(statement);
    }

    /// <summary>`a &amp;&amp; b` の b のように、条件によっては評価されない式の中では、文を挟めない。</summary>
    private void CheckEmittable()
    {
        if (_conditionalDepth > 0)
        {
            throw new UnsupportedException("complex operation inside a conditionally evaluated expression", "条件付きで評価される式の中の複雑な処理");
        }
    }

    private void End(Op op, params object?[] operands) => _current.End = new IrNode(op, operands) { Line = _line };

    /// <summary>分岐の行き先。領域に入るときに準備が必要なら、間にブロックを挟む。</summary>
    private BlockBuilder GetEdge(ControlFlowBranch branch)
    {
        BlockBuilder source = _current;
        if (branch.Destination is not { Kind: BasicBlockKind.Block } destination)
        {
            // 関数や finally の終わりなど、続きのブロックがないもの
            Append(new BlockBuilder(source.Region));
            EndWithoutSuccessor(branch.Semantics);
            (BlockBuilder last, _current) = (_current, source);
            return last;
        }

        if (!_blockByOrdinal.TryGetValue(destination.Ordinal, out BlockBuilder? target))
        {
            // finally が必ず例外を投げるなどの理由で、実際には到達しない行き先
            Append(new BlockBuilder(source.Region));
            End(Op.Throw, new IrNode(Op.Const, ExceptionType, null));
            (BlockBuilder unreachable, _current) = (_current, source);
            return unreachable;
        }

        List<ControlFlowRegion> entered = [];
        for (ControlFlowRegion? region = destination.EnclosingRegion;
            region is not null && !(region.FirstBlockOrdinal <= branch.Source.Ordinal && branch.Source.Ordinal <= region.LastBlockOrdinal);
            region = region.EnclosingRegion)
        {
            entered.Add(region);
        }

        if (!NeedsEntry(entered))
        {
            return target;
        }

        entered.Reverse();
        Append(new BlockBuilder(source.Region));
        EnterRegions(entered);
        End(Op.Jump, target);
        (BlockBuilder entry, _current) = (_current, source);
        return entry;
    }

    private void LowerBranch(BasicBlock block)
    {
        if (block.BranchValue is { } branchValue)
        {
            SetLine(branchValue.Syntax);
        }

        ControlFlowBranch next = block.FallThroughSuccessor!;
        if (block.ConditionalSuccessor is { } conditional)
        {
            IOperation condition = block.BranchValue!;
            bool jumpsWhenTrue = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            if (condition.ConstantValue is { HasValue: true, Value: bool constant })
            {
                End(Op.Jump, GetEdge(constant == jumpsWhenTrue ? conditional : next));
                return;
            }

            IrNode test = Lower(condition);
            BlockBuilder jump = GetEdge(conditional);
            BlockBuilder fall = GetEdge(next);
            End(Op.Branch, test, jumpsWhenTrue ? jump : fall, jumpsWhenTrue ? fall : jump);
            return;
        }

        if (block.BranchValue is { } value)
        {
            End(next.Semantics == ControlFlowBranchSemantics.Throw ? Op.Throw : Op.Return, Lower(value));
        }
        else if (next.Destination is { Kind: BasicBlockKind.Block })
        {
            End(Op.Jump, GetEdge(next));
        }
        else
        {
            EndWithoutSuccessor(next.Semantics);
        }
    }

    private void EndWithoutSuccessor(ControlFlowBranchSemantics semantics)
    {
        switch (semantics)
        {
            case ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return:
                End(Op.Return, (object?)null);
                break;
            case ControlFlowBranchSemantics.Rethrow:
                End(Op.Rethrow, GetExceptionSlot());
                break;
            case ControlFlowBranchSemantics.StructuredExceptionHandling:
                End(_regions[_current.Region].Kind == RegionKind.Filter ? Op.EndFilter : Op.EndFinally);
                break;
            default:
                throw new UnsupportedException($"branch {semantics}", $"分岐 {semantics}");
        }
    }

    private int GetExceptionSlot()
    {
        int region = _current.Region;
        while (_regions[region].Kind is not (RegionKind.Catch or RegionKind.Filter))
        {
            region = _regions[region].Parent;
        }

        return _regions[region].Slots[0];
    }

    private void SetLine(SyntaxNode syntax)
        => _line = syntax.SyntaxTree.GetLineSpan(syntax.Span).StartLinePosition.Line + 1;

    // ---- 走査 ----

    private IEnumerable<BasicBlock> GetBlocks(ControlFlowRegion region)
        => _graph.Blocks.Skip(region.FirstBlockOrdinal).Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1);

    private IEnumerable<IOperation> GetOperations() => _graph.Blocks.SelectMany(GetOperations);

    private static IEnumerable<IOperation> GetOperations(BasicBlock block)
        => (block.BranchValue is null ? block.Operations : block.Operations.Add(block.BranchValue)).SelectMany(x => x.DescendantsAndSelf());

    /// <summary>
    /// 中間の値 (フローキャプチャ) のうち、後で書き込まれるものを探す。それらは値ではなく「場所」を覚えておく必要がある。
    /// </summary>
    private void FindCaptureUses()
    {
        HashSet<CaptureId> written = [];
        HashSet<CaptureId> receivers = [];
        Dictionary<CaptureId, IFlowCaptureOperation> captures = [];
        HashSet<CaptureId> merged = [];
        foreach (IOperation operation in GetOperations())
        {
            switch (operation)
            {
                case IFlowCaptureOperation capture:
                    if (!captures.TryAdd(capture.Id, capture))
                    {
                        merged.Add(capture.Id);
                    }

                    if (TryGetArrayEnumeration(capture.Value) is { } array)
                    {
                        _arrayEnumerators.Add(capture.Id, new ArrayEnumerator(NewSlot(array.Type!), NewSlot(Int32Type), (IArrayTypeSymbol)array.Type!));
                    }

                    break;
                case IFlowCaptureReferenceOperation reference when IsWritten(reference):
                    written.Add(reference.Id);
                    break;
                case IFlowCaptureReferenceOperation reference when IsValueReceiver(reference) || IsReadOnlyArgument(reference):
                    receivers.Add(reference.Id);
                    break;
            }
        }

        foreach ((CaptureId id, IFlowCaptureOperation capture) in captures)
        {
            // 条件式のように、どの式の結果になるかが実行時に決まる。場所は 1 つに決まらないので、値として覚えるしかない
            if (merged.Contains(id))
            {
                if (written.Contains(id) || capture.Value.Syntax.Parent is RefExpressionSyntax)
                {
                    throw new UnsupportedException("ref conditional expression", "ref の条件式");
                }

                continue;
            }

            if (written.Contains(id) && capture.Value is IInvocationOperation && ReturnsReference(capture.Value))
            {
                throw new UnsupportedException("assignment to a returned reference", "返された参照への代入");
            }

            if (receivers.Contains(id))
            {
                CheckReturnedReference(capture.Value);
            }

            if ((written.Contains(id) ? IsVariable(capture.Value) : receivers.Contains(id) && IsMutableReceiver(capture.Value)) && !IsWithOperand(capture))
            {
                _locationCaptures.Add(id);
            }
        }
    }

    private static bool IsWritten(IFlowCaptureReferenceOperation reference)
    {
        IOperation child = reference;
        IOperation? parent = reference.Parent;
        while (parent is ITupleOperation or IParenthesizedOperation or IDeclarationExpressionOperation)
        {
            (child, parent) = (parent, parent.Parent);
        }

        return parent switch
        {
            IAssignmentOperation assignment => assignment.Target == child,
            IIncrementOrDecrementOperation => true,
            IArgumentOperation argument => argument.Parameter?.RefKind is Microsoft.CodeAnalysis.RefKind.Ref or Microsoft.CodeAnalysis.RefKind.Out,
            _ => false,
        };
    }

    /// <summary>`in` や `ref readonly` の引数。渡すのは値ではなく、変数への参照になる。</summary>
    private static bool IsReadOnlyArgument(IFlowCaptureReferenceOperation reference)
        => reference.Parent is IArgumentOperation { Parameter.RefKind: Microsoft.CodeAnalysis.RefKind.In or Microsoft.CodeAnalysis.RefKind.RefReadOnlyParameter };

    /// <summary>値型のメンバーの呼び出し対象。</summary>
    private static bool IsValueReceiver(IFlowCaptureReferenceOperation reference)
        => reference.Type is { IsReferenceType: false } && reference.Parent switch
        {
            IInvocationOperation invocation => invocation.Instance == reference,
            IMemberReferenceOperation member => member.Instance == reference,
            _ => false,
        };

    /// <summary>
    /// 値型のメソッドが自分自身を書き換えたときに、結果が残る場所。変数に対しては、写しではなくそのものに対して呼び出す。
    /// プロパティの値は写しなので、一度だけ読み出す。Nullable のメンバーは自分自身を書き換えない。
    /// </summary>
    private static bool IsMutableReceiver(IOperation operation) => operation.Type?.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && operation switch
    {
        IPropertyReferenceOperation x => ReturnsReference(x.Property),
        IImplicitIndexerReferenceOperation x => x.IndexerSymbol is IPropertySymbol property && ReturnsReference(property),
        IEventReferenceOperation => false,
        _ => IsVariable(operation),
    };

    private static bool ReturnsReference(IPropertySymbol property) => property.ReturnsByRef || property.ReturnsByRefReadonly;

    private static bool IsVariable(IOperation operation) => operation
        is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IArrayElementReferenceOperation
        or IPropertyReferenceOperation or IInstanceReferenceOperation or IEventReferenceOperation or IImplicitIndexerReferenceOperation or IFlowCaptureReferenceOperation;

    /// <summary>`s with { ... }` の s。構造体の場合は、変数そのものではなく写しを書き換える。</summary>
    private static bool IsWithOperand(IFlowCaptureOperation capture)
    {
        SyntaxNode syntax = capture.Syntax;
        while (syntax.Parent is ParenthesizedExpressionSyntax parent)
        {
            syntax = parent;
        }

        return syntax.Parent is WithExpressionSyntax with && with.Expression == syntax;
    }

    /// <summary>配列に対する foreach なら、その配列。IEnumerator を経由せずに添字で回す。</summary>
    private static IOperation? TryGetArrayEnumeration(IOperation value)
        => value is IInvocationOperation { TargetMethod.Name: "GetEnumerator", Instance: IConversionOperation { Operand: { Type: IArrayTypeSymbol { Rank: 1 } } array, IsImplicit: true } }
            && value.Syntax.Parent is CommonForEachStatementSyntax
            ? array : null;

    private bool IsArrayEnumeratorDisposal(ControlFlowRegion region)
        => GetBlocks(region).First().Operations is [IFlowCaptureOperation { Value: IConversionOperation { IsTryCast: true, Operand: IFlowCaptureReferenceOperation reference } }, ..]
            && _arrayEnumerators.ContainsKey(reference.Id);

    private sealed class BlockBuilder(int region)
    {
        public int Region { get; } = region;

        public int Index { get; set; }

        public List<IrNode> Statements { get; } = [];

        public IrNode? End { get; set; }
    }

    private sealed class RegionBuilder(RegionKind kind, int parent, int tryRegion)
    {
        public RegionKind Kind { get; } = kind;

        public int Parent { get; } = parent;

        public int Try { get; } = tryRegion;

        public BlockBuilder? First { get; set; }

        public string? ExceptionType { get; init; }

        public int[] Slots { get; init; } = [];
    }

    /// <summary>配列を添字で回すための変数。</summary>
    private sealed record ArrayEnumerator(int Array, int Index, IArrayTypeSymbol Type);
}
