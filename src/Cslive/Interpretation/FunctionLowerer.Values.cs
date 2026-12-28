using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

// 評価順の管理と、変数・フィールド・プロパティなどの読み書き
internal sealed partial class FunctionLowerer
{
    // ノードの静的な型。値を変数に退避するときに必要になる
    private readonly Dictionary<IrNode, ITypeSymbol> _types = new(ReferenceEqualityComparer.Instance);

    // 一度しか代入されない、作業用のスロット
    private readonly HashSet<int> _temporaries = [];

    /// <summary>左から順に評価される値の 1 つ。</summary>
    private readonly record struct Operand(Func<IrNode> Lower, OperandKind Kind = OperandKind.Value);

    private enum OperandKind
    {
        Value,

        /// <summary>メソッドを呼び出す対象。値型なら、写しではなく元の場所に対して呼び出す。</summary>
        Receiver,

        /// <summary>参照渡しの引数。型によらず、元の場所を渡す。</summary>
        Reference,
    }

    /// <summary>
    /// 値を順に変換する。途中の値が文を必要とした場合 (await など) は、それより前の値を先に変数へ退避して評価順を保つ。
    /// </summary>
    private IrNode[] LowerInOrder(params ReadOnlySpan<Operand> operands)
    {
        var nodes = new IrNode[operands.Length];
        for (int i = 0; i < operands.Length; i++)
        {
            (BlockBuilder block, int count) = (_current, _current.Statements.Count);
            nodes[i] = operands[i].Lower();
            if (_current == block && _current.Statements.Count == count)
            {
                continue;
            }

            List<IrNode> spills = [];
            for (int j = 0; j < i; j++)
            {
                nodes[j] = Hold(operands[j].Kind, nodes[j], spills);
            }

            EmitAt(block, count, () => spills.ForEach(Emit));
        }

        return nodes;
    }

    /// <summary>後の値を評価する間に変わらないように、今の値や場所を固定する。</summary>
    private IrNode Hold(OperandKind kind, IrNode node, List<IrNode> statements) => kind switch
    {
        OperandKind.Receiver => StabilizeReceiver(node, statements),
        OperandKind.Reference => Stabilize(node, statements),
        _ => Spill(node, statements),
    };

    /// <summary>すでに変換した文の途中に、別の文を挟む。</summary>
    private void EmitAt(BlockBuilder block, int position, Action emit)
    {
        List<IrNode> rest = block.Statements[position..];
        block.Statements.RemoveRange(position, rest.Count);
        BlockBuilder last = _current;
        _current = block;
        emit();
        block.Statements.AddRange(rest);
        _current = last;
    }

    private Operand Value(IOperation operation) => new(() => Lower(operation));

    /// <summary>値を変数に退避する。以後は何度評価しても同じ結果になる。</summary>
    private IrNode Spill(IrNode node, List<IrNode> statements)
    {
        if (node.Op is Op.Const or Op.Default or Op.TypeOf || (node.Op == Op.Local && _temporaries.Contains((int)node.Operands[0]!)))
        {
            return node;
        }

        if (!_types.TryGetValue(node, out ITypeSymbol? type))
        {
            throw new UnsupportedException($"value of unknown type {node.Op}", $"型の分からない値 {node.Op}");
        }

        IrNode local = NewTemporary(type);
        statements.Add(new IrNode(Op.Assign, local, node));
        return local;
    }

    private IrNode Spill(IrNode node)
    {
        List<IrNode> statements = [];
        node = Spill(node, statements);
        statements.ForEach(Emit);
        return node;
    }

    /// <summary>対象や添字だけを変数に退避し、何度評価しても同じ場所を指すようにする。</summary>
    private IrNode Stabilize(IrNode location, List<IrNode> statements)
    {
        switch (location.Op)
        {
            case Op.Local:
                return location;
            case Op.Field when location.Operands[0] is null:
                return location;
            case Op.Field:
                var instance = (IrNode)location.Operands[0]!;
                return Typed(
                    new IrNode(Op.Field, StabilizeReceiver(instance, statements), location.Operands[1], location.Operands[2]), _types[location]);
            case Op.Element:
                return Typed(
                    new IrNode(
                        Op.Element,
                        Spill((IrNode)location.Operands[0]!, statements),
                        ((IrNode[])location.Operands[1]!).Select(x => Spill(x, statements)).ToArray()),
                    _types[location]);
            default:
                return Spill(location, statements);
        }
    }

    /// <summary>メソッドやフィールドの対象。参照型なら値を、値型なら場所を固定する。</summary>
    private IrNode StabilizeReceiver(IrNode instance, List<IrNode> statements)
        => _types[instance].IsReferenceType ? Spill(instance, statements) : Stabilize(instance, statements);

    private IrNode StabilizeReceiver(IrNode instance)
    {
        List<IrNode> statements = [];
        instance = StabilizeReceiver(instance, statements);
        statements.ForEach(Emit);
        return instance;
    }

    private IrNode NewTemporary(ITypeSymbol type)
    {
        int slot = NewSlot(type);
        _temporaries.Add(slot);
        return Typed(new IrNode(Op.Local, slot), type);
    }

    private IrNode Typed(IrNode node, ITypeSymbol type)
    {
        _types[node] = type;
        return node;
    }

    private IrNode Local(int slot, ITypeSymbol type) => Typed(new IrNode(Op.Local, slot), type);

    private IrNode Int32(int value) => Typed(new IrNode(Op.Const, Int32Type, value), _context.Int32);

    private IrNode Boolean(bool value) => Typed(new IrNode(Op.Const, "[System.Runtime]System.Boolean", value), _context.Boolean);

    private IrNode Null(ITypeSymbol type) => Typed(new IrNode(Op.Const, Names.GetType(type), null), type);

    // ---- 格納先 ----

    private abstract record LValue(ITypeSymbol Type);

    /// <summary>変数、フィールド、配列の要素。</summary>
    private sealed record Variable(IrNode Node, ITypeSymbol Type) : LValue(Type);

    private sealed record PropertyTarget(IPropertySymbol Property, IrNode? Instance, IrNode[] Arguments, bool IsBase, ITypeSymbol? ConstrainedTo, ITypeSymbol Type)
        : LValue(Type);

    private sealed record DiscardTarget(ITypeSymbol Type) : LValue(Type);

    private LValue GetTarget(IOperation operation)
    {
        switch (operation)
        {
            case IParenthesizedOperation x:
                return GetTarget(x.Operand);
            case IDeclarationExpressionOperation x:
                return GetTarget(x.Expression);
            case IDiscardOperation x:
                return new DiscardTarget(x.Type!);
            case IFlowCaptureReferenceOperation x when _captureLocations.TryGetValue(x.Id, out LValue? location):
                return location;
            case IFlowCaptureReferenceOperation x:
                return new Variable(LowerCaptureReference(x), GetCaptureType(x));
            case ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation
                or IFieldReferenceOperation or IArrayElementReferenceOperation or IEventReferenceOperation:
                CheckReturnedReference((operation as IFieldReferenceOperation)?.Instance);
                IrNode node = Lower(operation);
                return node.Op is Op.Local or Op.Field or Op.Element
                    ? new Variable(node, operation.Type!)
                    : throw new UnsupportedException($"assignment to {operation.Kind}", $"{operation.Kind} への代入");
            case IPropertyReferenceOperation x:
                return GetPropertyTarget(x);
            case IImplicitIndexerReferenceOperation x:
                return GetImplicitIndexerTarget(x);
            default:
                throw new UnsupportedException($"assignment to {operation.Kind}", $"{operation.Kind} への代入");
        }
    }

    private LValue GetPropertyTarget(IPropertyReferenceOperation operation)
    {
        IPropertySymbol property = operation.Property;
        if (ReturnsReference(property))
        {
            throw new UnsupportedException("assignment to a ref-returning property", "参照を返すプロパティへの代入");
        }

        if (FindSetter(property) is null)
        {
            // get だけの自動実装プロパティへの代入は、コンストラクターの中でだけ許される。実体は隠れたフィールドにある
            string name = $"<{property.OriginalDefinition.MetadataName}>k__BackingField";
            if (property.ContainingType.GetMembers(name).IsEmpty)
            {
                throw new UnsupportedException("assignment to a property without a setter", "set のないプロパティへの代入");
            }

            var field = new IrNode(Op.Field, property.IsStatic ? null : Lower(operation.Instance!), Names.GetType(property.ContainingType), name);
            return new Variable(Typed(field, property.Type), property.Type);
        }

        IrNode[] operands = LowerCallOperands(operation.Instance, operation.Arguments, property.Parameters, out IrNode? instance, ExtensionMembers.Contains(property));
        return new PropertyTarget(property, instance, operands, IsBaseReference(operation.Instance), operation.ConstrainedToType, property.Type);
    }

    /// <summary>何度読み書きしても、対象や添字を一度しか評価しないようにする。</summary>
    private LValue Stabilize(LValue target)
    {
        List<IrNode> statements = [];
        LValue result = target switch
        {
            Variable x => x with { Node = Stabilize(x.Node, statements) },
            PropertyTarget x => x with
            {
                Instance = x.Instance is null ? null : StabilizeReceiver(x.Instance, statements),
                Arguments = [.. x.Arguments.Select(y => Spill(y, statements))],
            },
            _ => target,
        };
        statements.ForEach(Emit);
        return result;
    }

    private IrNode Read(LValue target) => target switch
    {
        Variable x => x.Node,
        PropertyTarget x => Typed(
            CreateCall(FindGetter(x.Property) ?? throw new UnsupportedException("read of a set-only property", "set だけのプロパティの読み出し"), x.Instance, x.Arguments, x.IsBase, x.ConstrainedTo), x.Type),
        _ => throw new UnsupportedException("read of a discarded value", "破棄した値の読み出し"),
    };

    private IrNode Write(LValue target, IrNode value) => target switch
    {
        Variable x => Typed(new IrNode(Op.Assign, x.Node, value), x.Type),
        PropertyTarget x => CreateCall(FindSetter(x.Property)!, x.Instance, [.. x.Arguments, value], x.IsBase, x.ConstrainedTo),
        _ => value,
    };

    private static IMethodSymbol? FindGetter(IPropertySymbol property)
    {
        for (IPropertySymbol? current = property; current is not null; current = current.OverriddenProperty)
        {
            if (current.GetMethod is { } getter)
            {
                return getter;
            }
        }

        return null;
    }

    private static IMethodSymbol? FindSetter(IPropertySymbol property)
    {
        for (IPropertySymbol? current = property; current is not null; current = current.OverriddenProperty)
        {
            if (current.SetMethod is { } setter)
            {
                return setter;
            }
        }

        return null;
    }

    // ---- 代入 ----

    private IrNode LowerAssignment(ISimpleAssignmentOperation operation, bool needsResult)
    {
        if (operation.IsRef)
        {
            throw new UnsupportedException("ref assignment", "ref 代入");
        }

        if (operation.Target is IDiscardOperation)
        {
            return Lower(operation.Value);
        }

        LValue target = GetTarget(operation.Target);
        if (target is PropertyTarget && needsResult)
        {
            target = Stabilize(target);
            IrNode result = Spill(Lower(operation.Value));
            Emit(Write(target, result));
            return result;
        }

        (BlockBuilder block, int count) = (_current, _current.Statements.Count);
        IrNode value = Lower(operation.Value);
        if (_current != block || _current.Statements.Count != count)
        {
            // 値の評価が文を必要とした。格納先の対象や添字は、その前に評価しておかなければならない
            EmitAt(block, count, () => target = Stabilize(target));
        }

        return Write(target, value);
    }

    private IrNode LowerCompoundAssignment(ICompoundAssignmentOperation operation, bool needsResult)
        => LowerUpdate(operation.Target, returnsOld: false, needsResult, old => ComputeCompound(operation, old));

    private IrNode LowerIncrement(IIncrementOrDecrementOperation operation, bool needsResult)
        => LowerUpdate(operation.Target, operation.IsPostfix, needsResult, old => ComputeIncrement(operation, old));

    /// <summary>`x op= y` や `x++`。格納先を一度だけ評価し、読んでから書く。</summary>
    private IrNode LowerUpdate(IOperation targetOperation, bool returnsOld, bool needsResult, Func<IrNode, IrNode> compute)
    {
        LValue target = GetTarget(targetOperation);
        IrNode old = NewTemporary(target.Type);
        if (target is Variable variable)
        {
            (BlockBuilder block, int count) = (_current, _current.Statements.Count);
            IrNode value = compute(old);
            if (_current == block && _current.Statements.Count == count)
            {
                return Typed(new IrNode(Op.Update, variable.Node, old.Operands[0], value, returnsOld), target.Type);
            }

            // 値の計算が文を必要とした (`x += await y` など)。元の値はその前に読んでおく
            EmitAt(block, count, () =>
            {
                target = Stabilize(target);
                Emit(new IrNode(Op.Assign, old, Read(target)));
            });
            return FinishUpdate(target, old, value, returnsOld, needsResult);
        }

        target = Stabilize(target);
        Emit(new IrNode(Op.Assign, old, Read(target)));
        return FinishUpdate(target, old, compute(old), returnsOld, needsResult);
    }

    private IrNode FinishUpdate(LValue target, IrNode old, IrNode value, bool returnsOld, bool needsResult)
    {
        if (!needsResult)
        {
            return Write(target, value);
        }

        if (!_types.ContainsKey(value))
        {
            Typed(value, target.Type);
        }

        value = Spill(value);
        Emit(Write(target, value));
        return returnsOld ? old : value;
    }

    // ---- フローキャプチャ ----

    private void LowerCapture(IFlowCaptureOperation operation)
    {
        if (_arrayEnumerators.TryGetValue(operation.Id, out ArrayEnumerator? enumerator))
        {
            IOperation array = TryGetArrayEnumeration(operation.Value)!;
            Emit(new IrNode(Op.Assign, new IrNode(Op.Local, enumerator.Array), Lower(array)));
            Emit(new IrNode(Op.Assign, new IrNode(Op.Local, enumerator.Index), Int32(-1)));
            return;
        }

        if (IsLockScope(operation.Value))
        {
            IOperation instance = ((IInvocationOperation)operation.Value).Instance!;
            (IrNode Target, ITypeSymbol Type) lockObject = (Spill(Lower(instance)), instance.Type!);
            Emit(CreateLockCall(lockObject, "Enter"));
            _lockCaptures[operation.Id] = lockObject;
            return;
        }

        if (_locationCaptures.Contains(operation.Id))
        {
            _captureLocations[operation.Id] = Stabilize(GetTarget(operation.Value));
            return;
        }

        if (TryLowerStringHandler(operation))
        {
            return;
        }

        IrNode value = Lower(operation.Value);
        ITypeSymbol type = operation.Value.Type ?? throw new UnsupportedException("intermediate value without a type", "型のない中間の値");
        Emit(new IrNode(Op.Assign, Local(GetCaptureSlot(operation.Id, type), type), value));
    }

    private int GetCaptureSlot(CaptureId id, ITypeSymbol type)
    {
        if (!_captureSlots.TryGetValue(id, out int slot))
        {
            slot = NewSlot(type);
            _captureSlots.Add(id, slot);
        }

        return slot;
    }

    private IrNode LowerCaptureReference(IFlowCaptureReferenceOperation operation)
    {
        if (_captureLocations.TryGetValue(operation.Id, out LValue? location))
        {
            return Read(location);
        }

        if (_arrayEnumerators.ContainsKey(operation.Id))
        {
            throw new UnsupportedException("direct use of an array enumerator", "配列の列挙子の直接の使用");
        }

        ITypeSymbol type = GetCaptureType(operation);
        return Local(GetCaptureSlot(operation.Id, type), type);
    }

    // 補間文字列ハンドラーが「組み立てを続けるか」を返す out 引数にだけは、型の情報が付いていない
    private ITypeSymbol GetCaptureType(IFlowCaptureReferenceOperation operation) => operation.Type ?? _context.Boolean;

    // ---- 分解 ----

    private void LowerDeconstruction(IDeconstructionAssignmentOperation operation)
    {
        DeconstructionInfo info = operation.Syntax.FirstAncestorOrSelf<SyntaxNode>(x => x is AssignmentExpressionSyntax or ForEachVariableStatementSyntax) switch
        {
            AssignmentExpressionSyntax x => _model.GetDeconstructionInfo(x),
            ForEachVariableStatementSyntax x => _model.GetDeconstructionInfo(x),
            _ => throw new UnsupportedException("deconstructing assignment", "分解代入"),
        };

        // 格納先の対象や添字、右辺、代入の順に評価する。右辺をすべて変数に退避してから代入するので、`(a, b) = (b, a)` で値が入れ替わる
        List<(LValue Target, IrNode Value)> assignments = [];
        IOperation targets = operation.Target is IDeclarationExpressionOperation declaration ? declaration.Expression : operation.Target;
        LValue[] locations = [.. GetDeconstructionTargets(targets).Select(x => Stabilize(GetTarget(x)))];
        int index = 0;
        Deconstruct((ITupleOperation)targets, operation.Value, null, operation.Value.Type, info);
        foreach ((LValue target, IrNode value) in assignments)
        {
            if (target is not DiscardTarget)
            {
                Emit(Write(target, value));
            }
        }

        void Deconstruct(ITupleOperation target, IOperation? source, IrNode? value, ITypeSymbol? type, DeconstructionInfo info)
        {
            int count = target.Elements.Length;
            if (info.Method is null && source is not null && UnwrapTuple(source) is { } literal && literal.Elements.Length == count)
            {
                IrNode[] elements = [.. literal.Elements.Select(x => x.Type is null ? null! : Spill(Lower(x)))];
                for (int i = 0; i < count; i++)
                {
                    Add(target.Elements[i], literal.Elements[i], elements[i], literal.Elements[i].Type, info.Nested[i]);
                }

                return;
            }

            value = Spill(value ?? Lower(source!));
            if (info.Method is { } method)
            {
                // Deconstruct(out a, out b) を呼ぶ
                IParameterSymbol[] outputs = [.. method.Parameters.Skip(method.IsStatic ? 1 : 0)];
                IrNode[] results = [.. outputs.Select(x => NewTemporary(x.Type))];
                IEnumerable<IrNode> arguments = results.Select(x => new IrNode(Op.RefArgument, x, Cslive.Ir.RefKind.Out));
                IrNode self = method.IsStatic ? ConvertTo(value, type!, method.Parameters[0].Type) : value;
                Emit(CreateCall(method, method.IsStatic ? null : self, method.IsStatic ? [self, .. arguments] : [.. arguments], isBase: false, null));
                for (int i = 0; i < count; i++)
                {
                    Add(target.Elements[i], null, results[i], outputs[i].Type, info.Nested[i]);
                }

                return;
            }

            if (type is not INamedTypeSymbol { IsTupleType: true } tuple)
            {
                throw new UnsupportedException("deconstruction of something other than a tuple", "タプル以外の分解");
            }

            for (int i = 0; i < count; i++)
            {
                IFieldSymbol element = tuple.TupleElements[i];
                Add(target.Elements[i], null, GetTupleElement(value, tuple, i), element.Type, info.Nested[i]);
            }
        }

        void Add(IOperation target, IOperation? source, IrNode? value, ITypeSymbol? type, DeconstructionInfo info)
        {
            if (Unwrap(target) is ITupleOperation nested)
            {
                Deconstruct(nested, source, value, type, info);
                return;
            }

            LValue location = locations[index++];
            if (value is null)
            {
                value = Lower(source!);
                type = source!.Type;
            }

            assignments.Add((location, Spill(ApplyConversion(value, type!, location.Type, info.Conversion))));
        }

        static IOperation Unwrap(IOperation operation) => operation switch
        {
            IDeclarationExpressionOperation x => Unwrap(x.Expression),
            IParenthesizedOperation x => Unwrap(x.Operand),
            _ => operation,
        };

        static IEnumerable<IOperation> GetDeconstructionTargets(IOperation operation)
            => Unwrap(operation) is ITupleOperation tuple ? tuple.Elements.SelectMany(GetDeconstructionTargets) : [operation];

        static ITupleOperation? UnwrapTuple(IOperation operation) => operation switch
        {
            ITupleOperation x => x,
            IParenthesizedOperation x => UnwrapTuple(x.Operand),
            _ => null,
        };
    }

    /// <summary>タプルの要素。8 番目以降は、入れ子になった ValueTuple の中にある。</summary>
    private IrNode GetTupleElement(IrNode value, INamedTypeSymbol tuple, int index)
    {
        INamedTypeSymbol type = tuple.TupleUnderlyingType ?? tuple;
        while (index >= 7)
        {
            ITypeSymbol rest = type.TypeArguments[7];
            value = Typed(new IrNode(Op.Field, value, Names.GetType(type), "Rest"), rest);
            type = ((INamedTypeSymbol)rest).TupleUnderlyingType ?? (INamedTypeSymbol)rest;
            index -= 7;
        }

        return Typed(new IrNode(Op.Field, value, Names.GetType(type), $"Item{index + 1}"), type.TypeArguments[index]);
    }
}
