using System.Diagnostics;
using System.Reflection;
using Cslive.Ir;

namespace Cslive.Runtime;

/// <summary>IR から、型引数が確定した実行用のノードを組み立てる。</summary>
[StackTraceHidden]
internal sealed class NodeBuilder
{
    private readonly FunctionCode _code;

    private Region[] _regions = [];

    // 組み立てている途中のブロックを含む領域
    private Region? _region;

    // 変数ごとの、使っている場所の領域
    private ILookup<int, Region>? _uses;

    private NodeBuilder(FunctionCode code) => _code = code;

    /// <summary>関数の中身を組み立てる。実際に呼ばれるまで待つことで、起動時の仕事を減らす。</summary>
    public static (Region[] Regions, Block[] Blocks) Build(FunctionCode code)
    {
        var builder = new NodeBuilder(code);
        var blocks = (IrNode[])code.Node.Operands[1]!;
        var regions = (IrNode[])code.Node.Operands[2]!;
        builder.DeclareLocalFunctions(blocks);
        Region[] builtRegions = builder._regions = builder.BuildRegions(regions);
        var builtBlocks = new Block[blocks.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            object?[] operands = blocks[i].Operands;
            var statements = (IrNode[])operands[0]!;
            builder._region = builtRegions[(int)operands[2]!];
            builtBlocks[i] = new Block(
                i,
                Array.ConvertAll(statements, builder.BuildStatement),
                Array.ConvertAll(statements, x => x.Line),
                builder.BuildTerminator((IrNode)operands[1]!),
                builder._region);
        }

        foreach (IrNode end in blocks.Select(x => (IrNode)x.Operands[1]!))
        {
            // どちらも、再開する位置と手放すスロットが最後に並ぶ
            if (end.Op is Op.Await or Op.YieldReturn)
            {
                builtBlocks[(int)end.Operands[^2]!].Released = (int[])end.Operands[^1]!;
            }
        }

        return (builtRegions, builtBlocks);
    }

    /// <summary>ローカル関数は互いに呼び合うことがあるので、中身より先に入れ物だけを作っておく。</summary>
    private void DeclareLocalFunctions(IrNode[] blocks)
    {
        List<FunctionCode> declared = [];
        foreach (IrNode block in blocks)
        {
            foreach (IrNode statement in (IrNode[])block.Operands[0]!)
            {
                if (statement.Op == Op.LocalFunction)
                {
                    var function = new FunctionCode((IrNode)statement.Operands[1]!, _code.Context, owner: null, _code);
                    _code.LocalFunctions[(int)statement.Operands[0]!] = function;
                    declared.Add(function);
                }
            }
        }

        foreach (FunctionCode function in declared)
        {
            function.InheritLocalFunctions(_code);
        }
    }

    private Region[] BuildRegions(IrNode[] nodes)
    {
        var regions = new Region[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            object?[] operands = nodes[i].Operands;
            var kind = (RegionKind)operands[0]!;
            int parent = (int)operands[1]!;
            regions[i] = new Region(
                kind,
                parent < 0 ? null : regions[parent],
                (int)operands[2]!,
                operands[4] is string type ? _code.Context.GetType(type) : null,
                (int[])operands[5]!);
            if (kind is RegionKind.Root or RegionKind.Try)
            {
                continue;
            }

            Region body = regions[(int)operands[3]!];
            switch (kind)
            {
                case RegionKind.Catch:
                    regions[i].Filter = regions[i - 1].Kind == RegionKind.Filter ? regions[i - 1] : null;
                    body.Catches.Add(regions[i]);
                    break;
                case RegionKind.Finally or RegionKind.AsyncFinally:
                    body.Finally = regions[i];
                    break;
            }
        }

        return regions;
    }

    private Terminator BuildTerminator(IrNode node)
    {
        object?[] operands = node.Operands;
        return node.Op switch
        {
            Op.Jump => new JumpEnd((int)operands[0]!) { Line = node.Line },
            Op.Branch => new BranchEnd(Build(operands[0]), (int)operands[1]!, (int)operands[2]!) { Line = node.Line },
            Op.Return => new ReturnEnd(BuildOptional(operands[0])) { Line = node.Line },
            Op.Throw => new ThrowEnd(Build(operands[0])) { Line = node.Line },
            Op.Rethrow => new RethrowEnd((int)operands[0]!) { Line = node.Line },
            Op.EndFinally => new EndFinallyEnd(),
            Op.EndFilter => new EndFilterEnd(),
            Op.Await => BuildAwait(operands, node.Line),
            Op.YieldReturn => new YieldEnd(Build(operands[0]), (int)operands[1]!) { Line = node.Line },
            _ => throw new InvalidDataException($"Instruction cannot end a block: {node.Op}"),
        };
    }

    private AwaitEnd BuildAwait(object?[] operands, int line)
    {
        Expr value = Build(operands[0]);
        MethodInfo? getAwaiter = operands[1] is MethodRef method ? (MethodInfo)MemberResolver.GetMethod(method, _code.Context) : null;
        return new AwaitEnd(value, Awaitable.For(value.Type, getAwaiter), (int)operands[2]!) { Line = line };
    }

    private Expr BuildStatement(IrNode node) => node.Op switch
    {
        Op.Box => new BoxExpr((int[])node.Operands[0]!),
        Op.LocalFunction => new LocalFunctionExpr(GetLocal((int)node.Operands[0]!), _code.LocalFunctions[(int)node.Operands[0]!]),
        _ => Build(node),
    };

    private Expr? BuildOptional(object? operand) => operand is null ? null : Build(operand);

    private Expr[] BuildAll(object? operand) => Array.ConvertAll((IrNode[])operand!, x => Build(x));

    private Expr Build(object? operand)
    {
        var node = (IrNode)operand!;
        object?[] operands = node.Operands;
        switch (node.Op)
        {
            case Op.Const:
                Type constantType = GetType(operands[0]);
                return new ConstExpr(ConvertConstant(operands[1], constantType), constantType);
            case Op.Default:
                return new DefaultExpr(GetType(operands[0]));
            case Op.TypeOf:
                return new ConstExpr(GetType(operands[0]), typeof(Type));
            case Op.Local:
                return GetLocal((int)operands[0]!);
            case Op.Field:
                return new FieldExpr(BuildOptional(operands[0]), MemberResolver.GetField(GetType(operands[1]), (string)operands[2]!));
            case Op.Element:
                return new ElementExpr(Build(operands[0]), BuildAll(operands[1]));
            case Op.Length:
                return new LengthExpr(Build(operands[0]));
            case Op.Call:
                return BuildCall(operands);
            case Op.DelegateInvoke:
                var invocation = new DelegateInvokeExpr(Build(operands[0]), BuildAll(operands[1]));
                return invocation.IsNative ? new NativeExpr(_code, invocation) : invocation;
            case Op.LocalFunctionCall:
                var localCall = new LocalFunctionCallExpr(GetLocal((int)operands[0]!), _code.LocalFunctions[(int)operands[0]!], BuildAll(operands[1]));
                return localCall.IsNative ? new NativeExpr(_code, localCall) : localCall;
            case Op.New:
                var creation = new NewExpr((ConstructorInfo)MemberResolver.GetMethod((MethodRef)operands[0]!, _code.Context), BuildAll(operands[1]));
                return creation.IsNative ? new NativeExpr(_code, creation) : creation;
            case Op.NewArray:
                return new NewArrayExpr(GetType(operands[0]), BuildAll(operands[1]));
            case Op.ArrayInit:
                return new ArrayInitExpr(GetType(operands[0]), BuildAll(operands[1]));
            case Op.Unary:
                return new UnaryExpr((UnaryOp)operands[0]!, Build(operands[1]), (bool)operands[2]!);
            case Op.Binary:
                return new BinaryExpr((BinaryOp)operands[0]!, Build(operands[1]), Build(operands[2]), (bool)operands[3]!);
            case Op.AndAlso:
                return new LogicalExpr(true, Build(operands[0]), Build(operands[1]));
            case Op.OrElse:
                return new LogicalExpr(false, Build(operands[0]), Build(operands[1]));
            case Op.Conditional:
                return new ConditionalExpr(Build(operands[0]), Build(operands[1]), Build(operands[2]));
            case Op.Convert:
                Expr converted = Build(operands[0]);
                Type targetType = GetType(operands[1]);
                return converted.Type == targetType ? converted : new ConvertExpr(converted, targetType, (bool)operands[2]!);
            case Op.TypeIs:
                return new TypeIsExpr(Build(operands[0]), GetType(operands[1]));
            case Op.TypeAs:
                return new TypeAsExpr(Build(operands[0]), GetType(operands[1]));
            case Op.IsNull:
                return new IsNullExpr(Build(operands[0]));
            case Op.Assign:
                return new AssignExpr(BuildLocation(operands[0]), Build(operands[1]));
            case Op.Update:
                return new UpdateExpr(BuildLocation(operands[0]), GetLocal((int)operands[1]!), Build(operands[2]), (bool)operands[3]!);
            case Op.Sequence:
                return new SequenceExpr(BuildAll(operands[0]), BuildOptional(operands[1]));
            case Op.Lambda:
                var lambda = new FunctionCode((IrNode)operands[1]!, _code.Context, owner: null, _code);
                lambda.InheritLocalFunctions(_code);
                return new LambdaExpr(lambda, GetType(operands[0]), BuildFacade(operands[2]));
            case Op.MethodDelegate:
                return BuildMethodDelegate(operands);
            case Op.LocalFunctionDelegate:
                return new LocalFunctionDelegateExpr(GetLocal((int)operands[1]!), GetType(operands[0]), BuildFacade(operands[2]));
            case Op.Concat:
                return new ConcatExpr(BuildAll(operands[0]));
            case Op.Interpolate:
                return BuildInterpolation((IrNode[])operands[0]!);
            case Op.Anonymous:
                return new NewExpr(GetType(operands[0]).GetConstructors()[0], BuildAll(operands[1]));
            case Op.AnonymousMember:
                Expr anonymous = Build(operands[0]);
                return new FieldExpr(anonymous, AnonymousTypes.GetFields(anonymous.Type)[(int)operands[1]!]);
            case Op.NullableValue:
                return new NullableValueExpr(Build(operands[0]));
            case Op.RefArgument:
                Expr target = Build(operands[0]);
                var refKind = (RefKind)operands[1]!;
                return new RefArgumentExpr(target, refKind, refKind is RefKind.Ref or RefKind.Out && IsObservedAfterFailure(target, refKind));
            case Op.SpanArgument:
                return new SpanArgumentExpr(Build(operands[0]), GetType(operands[1]));
            case Op.AwaitResult:
                return new AwaitResultExpr(GetType(operands[0]));
            default:
                throw new InvalidDataException($"Instruction cannot be used as an expression: {node.Op}");
        }
    }

    /// <summary>
    /// 参照を渡した呼び出しが例外で終わった後に、渡した変数の値が使われうるか。
    /// ローカル変数なら、呼び出しを囲む最も内側の try の外でも使っている場合に限られる。
    /// </summary>
    private bool IsObservedAfterFailure(Expr target, RefKind kind)
    {
        if (target is not LocalExpr local)
        {
            return target is Location;
        }

        // 呼び出し元から渡された out 引数や、構造体の this
        if (kind == RefKind.Ref && local.Slot < _code.FirstParameter + _code.Info.ParameterCount && (_code.HasReferenceParameters || _code.IsMutatingStruct))
        {
            return true;
        }

        Region? body = _region;
        while (body is not null && body.Kind != RegionKind.Try)
        {
            body = body.Parent;
        }

        return body is not null && (_uses ??= FindUses())[local.Slot].Any(x => !body.Contains(x));
    }

    private ILookup<int, Region> FindUses()
    {
        var blocks = (IrNode[])_code.Node.Operands[1]!;
        List<(int Slot, Region Region)> uses = [];
        foreach (IrNode block in blocks)
        {
            Region region = _regions[(int)block.Operands[2]!];
            Visit(block);

            void Visit(object? operand)
            {
                switch (operand)
                {
                    case IrNode { Op: Op.Local or Op.Update } local:
                        uses.Add(((int)local.Operands[local.Op == Op.Local ? 0 : 1]!, region));
                        break;
                    case IrNode { Operands: [FunctionInfo inner, ..] }:
                        uses.AddRange(inner.CapturedFrom.Select(x => (x, region)));
                        return;
                }

                foreach (object? child in operand as IEnumerable<object?> ?? (operand as IrNode)?.Operands ?? [])
                {
                    Visit(child);
                }
            }
        }

        return uses.Distinct().ToLookup(x => x.Slot, x => x.Region);
    }

    private Location BuildLocation(object? operand)
        => Build(operand) as Location ?? throw new InvalidDataException("Expression cannot be assigned to.");

    private Expr BuildCall(object?[] operands)
    {
        var reference = (MethodRef)operands[0]!;
        var method = (MethodInfo)MemberResolver.GetMethod(reference, _code.Context);
        Expr? instance = BuildOptional(operands[1]);
        Expr[] arguments = BuildAll(operands[2]);
        var kind = (CallKind)operands[3]!;
        int id = reference.Id;
        if (kind == CallKind.Constrained)
        {
            method = MemberResolver.GetImplementation(GetType(operands[4]), method);
            id = -1;
        }

        if (instance is not null && Nullable.GetUnderlyingType(instance.Type) is not null)
        {
            return new NullableMemberExpr(instance, method, arguments);
        }

        var call = new CallExpr(method, instance, arguments, kind, id, _code.IsConstructor);
        return call.IsNative ? new NativeExpr(_code, call) : call;
    }

    private Expr BuildMethodDelegate(object?[] operands)
    {
        var method = (MethodInfo)MemberResolver.GetMethod((MethodRef)operands[1]!, _code.Context);
        var creation = new MethodDelegateExpr(GetType(operands[0]), method, BuildOptional(operands[2]), (CallKind)operands[3]! == CallKind.NonVirtual);
        return creation.IsNative ? new NativeExpr(_code, creation) : creation;
    }

    private InterpolateExpr BuildInterpolation(IrNode[] parts)
    {
        var literals = new string?[parts.Length];
        var holes = new Expr?[parts.Length];
        var alignments = new int[parts.Length];
        var formats = new string?[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            object?[] operands = parts[i].Operands;
            if (parts[i].Op == Op.Const)
            {
                literals[i] = (string)operands[1]!;
            }
            else
            {
                holes[i] = Build(operands[0]);
                alignments[i] = (int)operands[1]!;
                formats[i] = (string?)operands[2];
            }
        }

        return new InterpolateExpr(literals, holes, alignments, formats);
    }

    private Facade? BuildFacade(object? operand) => operand is null ? null : new Facade(GetType(operand));

    private LocalExpr GetLocal(int slot) => new(slot, _code.SlotTypes[slot], _code.Boxed[slot]);

    private Type GetType(object? operand) => _code.Context.GetType((string)operand!);

    /// <summary>コンパイラは列挙型や nint の定数を基になる整数で表すので、本来の型に直す。</summary>
    private static object? ConvertConstant(object? value, Type type)
    {
        Type target = Nullable.GetUnderlyingType(type) ?? type;
        return value switch
        {
            null => null,
            int x when target == typeof(int) => Values.Box(x),
            bool x => Values.Box(x),
            _ when target.IsEnum => Enum.ToObject(target, value),
            _ when target.IsPrimitive && value.GetType() != target => Numeric.Convert(value, target, isChecked: false),
            _ => value,
        };
    }
}
