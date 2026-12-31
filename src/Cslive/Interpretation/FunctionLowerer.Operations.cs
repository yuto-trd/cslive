using System.Collections.Immutable;
using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

// 文と式の変換
internal sealed partial class FunctionLowerer
{
    private const string BooleanType = "[System.Runtime]System.Boolean";
    private const string ObjectType = "[System.Runtime]System.Object";
    private const string IndexType = "[System.Runtime]System.Index";
    private const string RangeType = "[System.Runtime]System.Range";

    private void LowerStatement(IOperation operation)
    {
        SetLine(operation.Syntax);
        switch (operation)
        {
            case IExpressionStatementOperation x:
                LowerEffect(x.Operation);
                break;
            case IFlowCaptureOperation x:
                LowerCapture(x);
                break;
            case IReturnOperation { Kind: OperationKind.YieldReturn } x:
                IrNode value = Lower(x.ReturnedValue!);
                var resume = new BlockBuilder(_current.Region);
                End(Op.YieldReturn, value, resume, null);
                Append(resume);
                break;
            default:
                LowerEffect(operation);
                break;
        }
    }

    /// <summary>結果を使わない式。</summary>
    private void LowerEffect(IOperation operation)
    {
        IrNode? node = null;
        switch (operation)
        {
            case IParenthesizedOperation x:
                LowerEffect(x.Operand);
                return;
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation { Local.HasConstantValue: true } }:
                // const の宣言。使う側に値が埋め込まれるので、変数としては存在しない
                return;
            case ISimpleAssignmentOperation x:
                node = LowerAssignment(x, needsResult: false);
                break;
            case ICompoundAssignmentOperation x:
                node = LowerCompoundAssignment(x, needsResult: false);
                break;
            case IIncrementOrDecrementOperation x:
                node = LowerIncrement(x, needsResult: false);
                break;
            case IDeconstructionAssignmentOperation x:
                LowerDeconstruction(x);
                return;
            case IAwaitOperation x:
                LowerAwait(x);
                return;
            case IInvocationOperation x when IsOmitted(x):
                return;
            case IDeclarationExpressionOperation or IDiscardOperation or ILocalReferenceOperation or IFlowCaptureReferenceOperation:
                return;
            case IPropertyReferenceOperation or IFieldReferenceOperation or IConversionOperation or IInvocationOperation or IObjectCreationOperation:
            default:
                node = Lower(operation);
                break;
        }

        if (node is null or { Op: Op.Const or Op.Default or Op.Local })
        {
            return;
        }

        if (operation.Type is { IsRefLikeType: true })
        {
            throw new UnsupportedException("unused Span", "使われない Span");
        }

        Emit(node);
    }

    private IrNode Lower(IOperation operation)
    {
        IrNode node = LowerCore(operation);
        return operation.Type is { } type ? Typed(node, type) : node;
    }

    private IrNode LowerCore(IOperation operation)
    {
        if (operation is { ConstantValue: { HasValue: true, Value: var constant }, Type: { } constantType })
        {
            return new IrNode(Op.Const, Names.GetType(constantType), constant);
        }

        switch (operation)
        {
            case IParenthesizedOperation x:
                return Lower(x.Operand);
            case ITranslatedQueryOperation x:
                return Lower(x.Operation);
            case IDeclarationExpressionOperation x:
                return Lower(x.Expression);
            case ILocalReferenceOperation x:
                return new IrNode(Op.Local, GetSlot(x.Local));
            case IParameterReferenceOperation x:
                return LowerParameter(x.Parameter);
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                return new IrNode(Op.Local, GetThisSlot());
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput }:
                return _patternInput ?? throw new UnsupportedException("pattern input", "パターンの入力");
            case IFlowCaptureReferenceOperation x:
                return LowerCaptureReference(x);
            case ICaughtExceptionOperation x:
                return ConvertTo(new IrNode(Op.Local, GetExceptionSlot()), _context.GetType("System.Exception"), x.Type!);
            case IFieldReferenceOperation x:
                return LowerField(x);
            case IPropertyReferenceOperation x:
                return LowerProperty(x);
            case IEventReferenceOperation x:
                // イベントそのものを値として使えるのは宣言した型の中だけで、実体は同じ名前のフィールドになる
                return new IrNode(Op.Field, x.Instance is null ? null : Lower(x.Instance), Names.GetType(x.Event.ContainingType), x.Event.Name);
            case IArrayElementReferenceOperation x:
                return LowerElement(x);
            case IImplicitIndexerReferenceOperation x:
                return LowerImplicitIndexer(x);
            case IInvocationOperation x:
                return LowerInvocation(x);
            case IObjectCreationOperation x:
                return LowerObjectCreation(x);
            case ITypeParameterObjectCreationOperation x:
                return new IrNode(
                    Op.Call,
                    new MethodRef
                    {
                        DeclaringType = "[System.Runtime]System.Activator",
                        Name = "CreateInstance",
                        ParameterTypes = [],
                        TypeArguments = [Names.GetType(x.Type!)],
                    },
                    null,
                    Array.Empty<IrNode>(),
                    CallKind.Normal,
                    null);
            case IDelegateCreationOperation x:
                return LowerDelegateCreation(x, IsNaturallyTyped(x.Syntax) ? x.Type : null);
            case IArrayCreationOperation x:
                return LowerArrayCreation(x);
            case IAnonymousObjectCreationOperation x:
                return new IrNode(
                    Op.Anonymous,
                    Names.GetType(x.Type!),
                    LowerInOrder([.. x.Initializers.Select(y => Value(((ISimpleAssignmentOperation)y).Value))]));
            case ITupleOperation x:
                return LowerTuple(x);
            case ICollectionExpressionOperation x:
                return LowerCollectionExpression(x);
            case ISimpleAssignmentOperation x:
                return LowerAssignment(x, needsResult: true);
            case ICompoundAssignmentOperation x:
                return LowerCompoundAssignment(x, needsResult: true);
            case IIncrementOrDecrementOperation x:
                return LowerIncrement(x, needsResult: true);
            case IEventAssignmentOperation x:
                return LowerEventAssignment(x);
            case IBinaryOperation x:
                return LowerBinary(x);
            case ITupleBinaryOperation x:
                return LowerTupleBinary(x);
            case IUnaryOperation x:
                return LowerUnary(x);
            case IConversionOperation x:
                return LowerConversion(x);
            case IIsNullOperation x:
                return new IrNode(Op.IsNull, Lower(x.Operand));
            case IIsTypeOperation x:
                IrNode test = new(Op.TypeIs, Lower(x.ValueOperand), Names.GetType(x.TypeOperand));
                return x.IsNegated ? new IrNode(Op.Unary, UnaryOp.Not, test, false) : test;
            case IIsPatternOperation x:
                return LowerIsPattern(x);
            case ITypeOfOperation x:
                return new IrNode(Op.TypeOf, Names.GetType(x.TypeOperand));
            case ISizeOfOperation x:
                return CreateStaticCall("[System.Runtime.CompilerServices.Unsafe]System.Runtime.CompilerServices.Unsafe", "SizeOf", [], [], [Names.GetType(x.TypeOperand)]);
            case IDefaultValueOperation x:
                CheckRefLike(x.Type!);
                return new IrNode(Op.Default, Names.GetType(x.Type!));
            case IInterpolatedStringOperation x:
                return LowerInterpolatedString(x);
            case IAwaitOperation x:
                return LowerAwait(x) ?? throw new UnsupportedException("value of an await without a result", "結果のない await の値");
            case IRangeOperation x:
                return LowerRange(x);
            case IUtf8StringOperation:
                throw new UnsupportedException("UTF-8 string literal", "UTF-8 の文字列リテラル");
            default:
                string kind = $"{operation.Kind}{(operation.Kind == OperationKind.None ? $" ({operation.Syntax.Kind()})" : "")}";
                throw new UnsupportedException(kind, kind);
        }
    }

    private static void CheckRefLike(ITypeSymbol type)
    {
        if (type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            throw new UnsupportedException($"value of type {type.ToDisplayString()}", $"{type.ToDisplayString()} 型の値");
        }
    }

    // ---- 変数とメンバー ----

    private IrNode LowerParameter(IParameterSymbol parameter)
    {
        // プライマリコンストラクターの引数は、メソッドから使うと隠れたフィールドになる
        if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
            && !SymbolEqualityComparer.Default.Equals(constructor, GetRoot()._symbol))
        {
            return new IrNode(Op.Field, Local(GetThisSlot(), constructor.ContainingType), Names.GetType(constructor.ContainingType), $"<{parameter.Name}>P");
        }

        return new IrNode(Op.Local, GetSlot(parameter));
    }

    private FunctionLowerer GetRoot() => _parent is null ? this : _parent.GetRoot();

    private IrNode LowerField(IFieldReferenceOperation operation)
    {
        IFieldSymbol field = operation.Field;
        if (field.IsFixedSizeBuffer || field.RefKind != Microsoft.CodeAnalysis.RefKind.None)
        {
            throw new UnsupportedException("fixed-size buffer or ref field", "固定長バッファーまたは ref フィールド");
        }

        if (operation.Instance is { Type: INamedTypeSymbol { IsTupleType: true } tuple })
        {
            string name = field.CorrespondingTupleField?.Name ?? field.Name;
            if (name.StartsWith("Item", StringComparison.Ordinal) && int.TryParse(name.AsSpan(4), out int number))
            {
                return GetTupleElement(Lower(operation.Instance), tuple, number - 1);
            }
        }

        return new IrNode(Op.Field, operation.Instance is null ? null : Lower(operation.Instance), Names.GetType(field.ContainingType), field.MetadataName);
    }

    private IrNode LowerProperty(IPropertyReferenceOperation operation)
    {
        IPropertySymbol property = operation.Property;
        if (property.ContainingType.IsAnonymousType)
        {
            int index = property.ContainingType.GetMembers().OfType<IPropertySymbol>().TakeWhile(x => x.Name != property.Name).Count();
            return new IrNode(Op.AnonymousMember, Lower(operation.Instance!), index);
        }

        if (operation.Instance is IFlowCaptureReferenceOperation capture && _arrayEnumerators.TryGetValue(capture.Id, out ArrayEnumerator? enumerator))
        {
            IrNode element = GetCurrentElement(enumerator);
            return ConvertTo(element, enumerator.Type.ElementType, operation.Type!);
        }

        if (property.Name == "Length" && operation.Instance is { Type: IArrayTypeSymbol { Rank: 1 } })
        {
            return new IrNode(Op.Length, Lower(operation.Instance));
        }

        IMethodSymbol getter = FindGetter(property) ?? throw new UnsupportedException("property without a getter", "get のないプロパティ");
        IrNode[] arguments = LowerCallOperands(operation.Instance, operation.Arguments, property.Parameters, out IrNode? instance, ExtensionMembers.Contains(property));
        return CreateCall(getter, instance, arguments, IsBaseReference(operation.Instance), operation.ConstrainedToType);
    }

    private IrNode GetCurrentElement(ArrayEnumerator enumerator)
        => Typed(
            new IrNode(Op.Element, Local(enumerator.Array, enumerator.Type), new[] { Local(enumerator.Index, _context.Int32) }),
            enumerator.Type.ElementType);

    private IrNode LowerElement(IArrayElementReferenceOperation operation)
    {
        var array = (IArrayTypeSymbol)operation.ArrayReference.Type!;
        string indexType = operation.Indices[0].Type!.ToDisplayString();
        if (indexType == "System.Range")
        {
            IrNode[] operands = LowerInOrder(Value(operation.ArrayReference), Value(operation.Indices[0]));
            return CreateStaticCall(
                "[System.Runtime]System.Runtime.CompilerServices.RuntimeHelpers", "GetSubArray", ["!!0[]", RangeType], operands, [Names.GetType(array.ElementType)]);
        }

        if (indexType == "System.Index")
        {
            IrNode[] operands = LowerInOrder(Value(operation.ArrayReference), Value(operation.Indices[0]));
            IrNode target = Spill(operands[0]);
            var length = new IrNode(Op.Length, target);
            return new IrNode(Op.Element, target, new[] { GetOffset(operands[1], length) });
        }

        IrNode[] all = LowerInOrder([Value(operation.ArrayReference), .. operation.Indices.Select(Value)]);
        return new IrNode(Op.Element, all[0], all[1..]);
    }

    private IrNode GetOffset(IrNode index, IrNode length)
        => Typed(
            new IrNode(
                Op.Call,
                new MethodRef { DeclaringType = IndexType, Name = "GetOffset", ParameterTypes = [Int32Type] },
                index,
                new[] { length },
                CallKind.Normal,
                null),
            _context.Int32);

    /// <summary>`list[^1]` や `text[1..]` のように、Length と通常の添字に読み替えられるもの。</summary>
    private IrNode LowerImplicitIndexer(IImplicitIndexerReferenceOperation operation)
    {
        if (operation.IndexerSymbol is IPropertySymbol)
        {
            return Read(GetImplicitIndexerTarget(operation));
        }

        var slice = (IMethodSymbol)operation.IndexerSymbol;
        CheckRefLike(operation.Instance.Type!);
        IrNode[] operands = LowerInOrder(Value(operation.Instance), Value(operation.Argument));
        IrNode instance = StabilizeReceiver(operands[0]);
        IrNode range = Spill(operands[1]);
        IrNode length = Spill(GetLength(operation, instance));
        IrNode start = Spill(GetOffset(GetRangeEnd(range, "get_Start"), length));
        var count = new IrNode(Op.Binary, BinaryOp.Subtract, GetOffset(GetRangeEnd(range, "get_End"), length), start, false);
        return CreateCall(slice, instance, [start, count], isBase: false, null);
    }

    private PropertyTarget GetImplicitIndexerTarget(IImplicitIndexerReferenceOperation operation)
    {
        if (operation.IndexerSymbol is not IPropertySymbol indexer || indexer.ReturnsByRef || indexer.ReturnsByRefReadonly)
        {
            throw new UnsupportedException("indexer that returns a reference", "参照を返すインデクサー");
        }

        IrNode[] operands = LowerInOrder(Value(operation.Instance), Value(operation.Argument));
        IrNode instance = StabilizeReceiver(operands[0]);
        return new PropertyTarget(indexer, instance, [Spill(GetOffset(operands[1], GetLength(operation, instance)))], false, null, indexer.Type);
    }

    private IrNode GetLength(IImplicitIndexerReferenceOperation operation, IrNode instance)
        => Typed(CreateCall(FindGetter((IPropertySymbol)operation.LengthSymbol)!, instance, [], isBase: false, null), _context.Int32);

    private static IrNode GetRangeEnd(IrNode range, string getter)
        => new(Op.Call, new MethodRef { DeclaringType = RangeType, Name = getter, ParameterTypes = [] }, range, Array.Empty<IrNode>(), CallKind.Normal, null);

    private IrNode LowerRange(IRangeOperation operation)
    {
        if (operation.IsLifted)
        {
            throw new UnsupportedException("nullable range", "null 許容の範囲");
        }

        // 省略した側は、先頭 (0) と末尾 (^0) になる
        INamedTypeSymbol index = _context.GetType("System.Index");
        IrNode[] operands = LowerInOrder(
            new Operand(() => operation.LeftOperand is { } left ? Lower(left) : CreateIndex(Int32(0), fromEnd: false, index)),
            new Operand(() => operation.RightOperand is { } right ? Lower(right) : CreateIndex(Int32(0), fromEnd: true, index)));
        return new IrNode(Op.New, new MethodRef { DeclaringType = RangeType, Name = ".ctor", ParameterTypes = [IndexType, IndexType] }, operands);
    }

    private IrNode CreateIndex(IrNode value, bool fromEnd, ITypeSymbol type)
        => Typed(
            new IrNode(
                Op.New,
                new MethodRef { DeclaringType = IndexType, Name = ".ctor", ParameterTypes = [Int32Type, BooleanType] },
                new[] { value, Boolean(fromEnd) }),
            type);

    // ---- 呼び出し ----

    private IrNode LowerInvocation(IInvocationOperation operation)
    {
        IMethodSymbol method = operation.TargetMethod;
        if (IsOmitted(operation))
        {
            throw new UnsupportedException("value of an omitted call", "省略される呼び出しの値");
        }

        if (operation.Instance is IFlowCaptureReferenceOperation capture && _arrayEnumerators.TryGetValue(capture.Id, out ArrayEnumerator? enumerator))
        {
            // MoveNext: ++index < array.Length
            IrNode old = NewTemporary(_context.Int32);
            var next = new IrNode(
                Op.Update, Local(enumerator.Index, _context.Int32), old.Operands[0], new IrNode(Op.Binary, BinaryOp.Add, old, Int32(1), false), false);
            return new IrNode(Op.Binary, BinaryOp.LessThan, next, new IrNode(Op.Length, Local(enumerator.Array, enumerator.Type)), false);
        }

        if (operation.ConstrainedToType is null)
        {
            CheckCallerSensitive(method);
        }

        if (method.MethodKind == MethodKind.DelegateInvoke)
        {
            IrNode[] operands = LowerCallOperands(operation.Instance, operation.Arguments, method.Parameters, out IrNode? target);
            return new IrNode(Op.DelegateInvoke, target, operands);
        }

        if (method.MethodKind == MethodKind.LocalFunction)
        {
            IrNode[] operands = LowerCallOperands(null, operation.Arguments, method.Parameters, out _);
            return new IrNode(Op.LocalFunctionCall, GetSlot(method.OriginalDefinition), operands);
        }

        if (operation.Instance is IFlowCaptureReferenceOperation scope && _lockCaptures.TryGetValue(scope.Id, out var lockObject))
        {
            return CreateLockCall(lockObject, "Exit");
        }

        if (operation.Instance is IFlowCaptureReferenceOperation handler && _stringHandlers.TryGetValue(handler.Id, out StringHandler? building))
        {
            IrNode[] operands = LowerCallOperands(null, operation.Arguments, method.Parameters, out _);
            return CreateCall(building.GetMethod(method), building.Value, operands, isBase: false, null);
        }

        if (method is { ContainingType.SpecialType: SpecialType.System_String, Name: "Create" }
            && operation.Arguments is [_, { Value: IFlowCaptureReferenceOperation source }] && _stringHandlers.TryGetValue(source.Id, out StringHandler? completed))
        {
            return CreateCall(completed.ToStringMethod, completed.Builder, [], isBase: false, null);
        }

        if (operation is { IsImplicit: true, Arguments: [_, { Value: ILocalReferenceOperation { Type.SpecialType: SpecialType.System_Boolean } taken }] }
            && method is { Name: "Enter", ContainingType: { Name: "Monitor", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } })
        {
            // `lock` の展開で使われる、ロックを取ったかどうかの印。ループの中では、前の回の値が残っている
            Emit(new IrNode(Op.Assign, Lower(taken), new IrNode(Op.Const, Names.GetType(_context.Boolean), false)));
        }

        IrNode[] arguments = LowerCallOperands(operation.Instance, operation.Arguments, method.Parameters, out IrNode? instance, ExtensionMembers.Contains(method));
        return CreateCall(method, instance, arguments, IsBaseReference(operation.Instance), operation.ConstrainedToType);
    }

    /// <summary>
    /// `string.Create(書式, $"...")` の組み立てに使われる DefaultInterpolatedStringHandler は、ref struct なので変数に入れられない。
    /// 同じメソッドを持つ StringBuilder 用の構造体に読み替える。
    /// </summary>
    private bool TryLowerStringHandler(IFlowCaptureOperation operation)
    {
        if (operation.Value is not IObjectCreationOperation { Type.Name: "DefaultInterpolatedStringHandler", Constructor: { } constructor } creation
            || constructor.Parameters.Length > 3 || constructor.Parameters.Any(x => x.Type.IsRefLikeType))
        {
            return false;
        }

        INamedTypeSymbol builderType = _context.GetType("System.Text.StringBuilder");
        INamedTypeSymbol type = builderType.GetTypeMembers("AppendInterpolatedStringHandler")[0];
        IrNode[] arguments = LowerCallOperands(null, creation.Arguments, constructor.Parameters, out _);
        IrNode builder = Spill(Typed(new IrNode(Op.New, Names.GetMethod(builderType.InstanceConstructors.First(x => x.Parameters.IsEmpty)), Array.Empty<IrNode>()), builderType));
        IrNode value = NewTemporary(type);
        arguments = [.. arguments[..2], builder, .. arguments[2..]];
        IMethodSymbol target = type.InstanceConstructors.First(x => x.Parameters.Length == arguments.Length);
        Emit(new IrNode(Op.Assign, value, new IrNode(Op.New, Names.GetMethod(target), arguments)));
        _stringHandlers.Add(operation.Id, new StringHandler(builder, builderType, value, type));
        return true;
    }

    /// <summary>組み立て途中の補間文字列。</summary>
    private sealed record StringHandler(IrNode Builder, INamedTypeSymbol BuilderType, IrNode Value, INamedTypeSymbol Type)
    {
        public IMethodSymbol ToStringMethod => BuilderType.GetMembers("ToString").OfType<IMethodSymbol>().First(x => x.Parameters.IsEmpty);

        public IMethodSymbol GetMethod(IMethodSymbol method)
        {
            string[] parameters = GetParameters(method);
            IMethodSymbol target = Type.GetMembers(method.Name).OfType<IMethodSymbol>().FirstOrDefault(x => x.Arity == method.Arity && GetParameters(x).SequenceEqual(parameters))
                ?? throw new UnsupportedException($"{method.Name} in an interpolated string", $"補間文字列の {method.Name}");
            return method.Arity == 0 ? target : target.Construct([.. method.TypeArguments]);
        }

        private static string[] GetParameters(IMethodSymbol method) => [.. method.OriginalDefinition.Parameters.Select(x => x.Type.ToDisplayString())];
    }

    /// <summary>
    /// `lock` に System.Threading.Lock を渡すと、EnterScope が返す ref struct を使う形に展開される。
    /// ref struct は変数に入れられないので、同じ意味の Enter と Exit に読み替える。
    /// </summary>
    private static bool IsLockScope(IOperation value)
        => value is IInvocationOperation
        {
            TargetMethod: { Name: "EnterScope", ContainingType: { Name: "Lock", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } } },
        };

    private IrNode CreateLockCall((IrNode Target, ITypeSymbol Type) lockObject, string name)
        => new(
            Op.Call,
            new MethodRef { DeclaringType = Names.GetType(lockObject.Type), Name = name, ParameterTypes = [] },
            lockObject.Target,
            Array.Empty<IrNode>(),
            CallKind.Normal,
            null);

    private static bool IsBaseReference(IOperation? instance)
        => instance is IInstanceReferenceOperation { Syntax: BaseExpressionSyntax };

    /// <summary>
    /// 対象と引数を、書かれた順に評価する。結果は宣言された順の引数になる。
    /// </summary>
    /// <param name="passesInstanceByValue">対象が変数そのものではなく、ただの引数として渡される (拡張ブロックのメンバー)。</param>
    private IrNode[] LowerCallOperands(
        IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments,
        ImmutableArray<IParameterSymbol> parameters,
        out IrNode? loweredInstance,
        bool passesInstanceByValue = false)
    {
        int offset = instance is null ? 0 : 1;
        var operands = new Operand[arguments.Length + offset];
        if (instance is not null)
        {
            if (!passesInstanceByValue)
            {
                CheckReturnedReference(instance);
            }

            // 値型のメソッドは変数そのものに対して呼び出すので、写しを作らない
            operands[0] = new Operand(() => Lower(instance), passesInstanceByValue ? OperandKind.Value : OperandKind.Receiver);
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            IArgumentOperation argument = arguments[i];
            operands[i + offset] = new Operand(
                () => LowerArgument(argument), argument.Parameter!.RefKind == Microsoft.CodeAnalysis.RefKind.None ? OperandKind.Value : OperandKind.Reference);
        }

        IrNode[] nodes = LowerInOrder(operands);
        bool isInOrder = !arguments.Where((x, i) => x.Parameter!.Ordinal != i).Any();
        loweredInstance = instance is null ? null : nodes[0];
        if (!isInOrder)
        {
            // 名前付き引数で順番が入れ替わっている。評価する順番は変えられないので、先に変数へ入れてから並べ替える
            if (loweredInstance is not null)
            {
                loweredInstance = StabilizeReceiver(loweredInstance);
            }

            for (int i = offset; i < nodes.Length; i++)
            {
                List<IrNode> statements = [];
                nodes[i] = Hold(operands[i].Kind, nodes[i], statements);
                statements.ForEach(Emit);
            }
        }

        var result = new IrNode[parameters.Length];
        for (int i = 0; i < arguments.Length; i++)
        {
            IParameterSymbol parameter = arguments[i].Parameter!;
            IrNode node = nodes[i + offset];
            result[parameter.Ordinal] = parameter.RefKind switch
            {
                Microsoft.CodeAnalysis.RefKind.None => node,
                Microsoft.CodeAnalysis.RefKind.Ref => new IrNode(Op.RefArgument, node, Cslive.Ir.RefKind.Ref),
                Microsoft.CodeAnalysis.RefKind.Out => new IrNode(Op.RefArgument, node, Cslive.Ir.RefKind.Out),
                _ => new IrNode(Op.RefArgument, node, NeedsVariable(arguments[i]) ? Cslive.Ir.RefKind.ReadOnlyRef : Cslive.Ir.RefKind.In),
            };
        }

        return Array.IndexOf(result, null) < 0 ? result : throw new UnsupportedException("missing argument", "足りない引数");
    }

    /// <summary>`ref readonly` の引数と、`in items[0]` のように、配列の要素や別の参照を明示的に参照で渡しているもの。</summary>
    private static bool NeedsVariable(IArgumentOperation argument)
        => argument.Parameter!.RefKind == Microsoft.CodeAnalysis.RefKind.RefReadOnlyParameter
            || (argument.Syntax is ArgumentSyntax syntax && !syntax.RefKindKeyword.IsKind(SyntaxKind.None)
                && (argument.Value is IArrayElementReferenceOperation || ReturnsReference(argument.Value)));

    /// <summary>
    /// `GetItem().Add(1)` や `span[0].Value = 1` のように、返された参照を通して構造体を書き換えるコードは扱えない。
    /// 値を読み出してから書き換えることになり、結果が残らない。
    /// </summary>
    private static void CheckReturnedReference(IOperation? instance)
    {
        if (instance is { Type: { IsReferenceType: false, IsReadOnly: false, SpecialType: SpecialType.None, TypeKind: not TypeKind.Enum } type } && !IsNullable(type) && IsReturned(instance))
        {
            throw new UnsupportedException("change through a returned reference", "返された参照を通した変更");
        }

        static bool IsReturned(IOperation operation) => operation switch
        {
            IFieldReferenceOperation { Instance: { Type.IsReferenceType: false } x } => IsReturned(x),
            IParenthesizedOperation x => IsReturned(x.Operand),
            _ => ReturnsReference(operation),
        };
    }

    private static bool ReturnsReference(IOperation operation) => operation switch
    {
        IInvocationOperation x => x.TargetMethod.ReturnsByRef || x.TargetMethod.ReturnsByRefReadonly,
        IPropertyReferenceOperation x => ReturnsReference(x.Property),
        IImplicitIndexerReferenceOperation x => x.IndexerSymbol is IPropertySymbol property && ReturnsReference(property),
        _ => false,
    };

    private IrNode LowerArgument(IArgumentOperation argument)
    {
        IParameterSymbol parameter = argument.Parameter!;
        if (parameter.RefKind is Microsoft.CodeAnalysis.RefKind.Ref or Microsoft.CodeAnalysis.RefKind.Out)
        {
            return GetTarget(argument.Value) switch
            {
                Variable x => x.Node,
                DiscardTarget x => NewTemporary(x.Type),
                _ => throw new UnsupportedException("passing a ref-returning property by reference", "参照を返すプロパティの参照渡し"),
            };
        }

        // 受け取ったのは写しなので、これを通して書き換えても、呼び出し元の変数には届かない
        if (NeedsVariable(argument) && argument.Value is IParameterReferenceOperation { Parameter.RefKind: not Microsoft.CodeAnalysis.RefKind.None })
        {
            throw new UnsupportedException("reference to an in parameter", "in 引数への参照");
        }

        if (NeedsVariable(argument) && ReturnsReference(argument.Value))
        {
            throw new UnsupportedException("passing a returned reference", "返された参照の受け渡し");
        }

        return Lower(argument.Value);
    }

    /// <param name="arguments">宣言された順の引数。参照渡しは RefArgument で包んである。</param>
    private IrNode CreateCall(IMethodSymbol method, IrNode? instance, IrNode[] arguments, bool isBase, ITypeSymbol? constrainedTo)
    {
        if (ExtensionMembers.GetImplementation(method) is { } implementation)
        {
            if (instance is not null && implementation.Parameters[0].RefKind == Microsoft.CodeAnalysis.RefKind.Ref)
            {
                throw new UnsupportedException("extension block with a ref receiver", "参照渡しの拡張ブロック");
            }

            return CreateCall(
                implementation, null, instance is null ? arguments : [WrapIn(implementation.Parameters[0], instance), .. arguments], isBase: false, constrainedTo: null);
        }

        CallKind kind = constrainedTo is not null && method.IsStatic ? CallKind.Constrained : isBase ? CallKind.NonVirtual : CallKind.Normal;
        MethodRef reference = Names.GetMethod(RebindParams(method, arguments));
        var call = new IrNode(
            Op.Call, reference, method.IsStatic ? null : instance, arguments, kind, kind == CallKind.Constrained ? Names.GetType(constrainedTo!) : null);
        return method.ReturnsVoid ? call : Typed(call, method.ReturnType);
    }

    private static IrNode CreateStaticCall(string type, string name, string[] parameterTypes, IrNode[] arguments, string[]? typeArguments = null)
        => new(
            Op.Call,
            new MethodRef { DeclaringType = type, Name = name, ParameterTypes = parameterTypes, TypeArguments = typeArguments ?? [] },
            null,
            arguments,
            CallKind.Normal,
            null);

    /// <summary>
    /// 標準ライブラリの `params ReadOnlySpan&lt;T&gt;` の可変長引数を、同じ意味の `params T[]` のオーバーロードに置き換える。
    /// Span を使う呼び出しはその場でコンパイルが必要になるため、避けられるなら避ける。
    /// ほかのライブラリでは、2 つのオーバーロードの動作が同じとは限らない。
    /// </summary>
    private static IMethodSymbol RebindParams(IMethodSymbol method, IrNode[] arguments)
    {
        if (arguments.Length == 0 || arguments[^1].Op != Op.SpanArgument || ((IrNode)arguments[^1].Operands[0]!).Op != Op.ArrayInit
            || method.OriginalDefinition.Parameters is not [.., { IsParams: true, Type: INamedTypeSymbol { TypeArguments: [var element] } }]
            || method.IsVirtual || method.IsOverride || method.IsAbstract
            || !method.ContainingAssembly.Name.StartsWith("System.", StringComparison.Ordinal))
        {
            return method;
        }

        foreach (IMethodSymbol candidate in method.OriginalDefinition.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>())
        {
            if (candidate.Parameters.Length == method.Parameters.Length
                && candidate.Arity == 0 && method.Arity == 0
                && candidate.IsStatic == method.IsStatic
                && candidate.Parameters[^1] is { IsParams: true, Type: IArrayTypeSymbol { Rank: 1 } array }
                && SymbolEqualityComparer.Default.Equals(array.ElementType, element)
                && candidate.Parameters.SkipLast(1).Select(x => x.Type).SequenceEqual(method.OriginalDefinition.Parameters.SkipLast(1).Select(x => x.Type), SymbolEqualityComparer.Default))
            {
                arguments[^1] = (IrNode)arguments[^1].Operands[0]!;
                return method.ContainingType.IsGenericType
                    ? method.ContainingType.GetMembers(method.Name).OfType<IMethodSymbol>().First(x => SymbolEqualityComparer.Default.Equals(x.OriginalDefinition, candidate))
                    : candidate;
            }
        }

        return method;
    }

    /// <summary>[Conditional("DEBUG")] や、実装のない部分メソッドの呼び出しは、引数の評価ごとなくなる。</summary>
    private bool IsOmitted(IInvocationOperation operation)
    {
        IMethodSymbol method = operation.TargetMethod;
        if (method.IsPartialDefinition && method.PartialImplementationPart is null)
        {
            return true;
        }

        if (!method.ReturnsVoid)
        {
            return false;
        }

        string[] conditions = [.. method.GetAttributes()
            .Where(x => x.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute")
            .Select(x => (string)x.ConstructorArguments[0].Value!)];
        return conditions.Length > 0 && !conditions.Any(x => IsDefined(x, operation.Syntax));
    }

    private static bool IsDefined(string symbol, SyntaxNode syntax)
    {
        // ファイルの先頭の #define / #undef は、プロジェクトの設定より優先される
        bool isDefined = syntax.SyntaxTree.Options.PreprocessorSymbolNames.Contains(symbol);
        foreach (DirectiveTriviaSyntax directive in syntax.SyntaxTree.GetCompilationUnitRoot().GetFirstToken(includeDirectives: true).LeadingTrivia
            .Select(x => x.GetStructure()).OfType<DirectiveTriviaSyntax>())
        {
            isDefined = directive switch
            {
                DefineDirectiveTriviaSyntax x when x.Name.ValueText == symbol => true,
                UndefDirectiveTriviaSyntax x when x.Name.ValueText == symbol => false,
                _ => isDefined,
            };
        }

        return isDefined;
    }

    /// <summary>呼び出し元のメソッドを調べる API。解釈実行では、呼び出し元がエンジンになってしまう。</summary>
    private static void CheckCallerSensitive(IMethodSymbol method)
    {
        bool isSensitive = method.ContainingType?.ToDisplayString() switch
        {
            "System.Reflection.Assembly" => method.Name is "GetCallingAssembly" or "GetExecutingAssembly" or "Load",
            "System.Reflection.MethodBase" => method.Name == "GetCurrentMethod",
            "System.Type" => method.Name == "GetType" && method.IsStatic,
            "System.Diagnostics.StackTrace" or "System.Diagnostics.StackFrame" => method.MethodKind == MethodKind.Constructor,
            "System.Activator" => method.Name is "CreateInstance" or "CreateInstanceFrom" && method.Parameters is [{ Type.SpecialType: SpecialType.System_String }, ..],

            // Avalonia の XAML コンパイラは、この呼び出しをコンパイル後の IL から探して書き換える
            "Avalonia.Markup.Xaml.AvaloniaXamlLoader" => true,
            _ => false,
        };
        if (isSensitive)
        {
            throw new UnsupportedException($"{method.ContainingType!.Name}.{method.Name}, which depends on its caller", $"呼び出し元に依存する {method.ContainingType!.Name}.{method.Name}");
        }
    }

    private IrNode LowerObjectCreation(IObjectCreationOperation operation)
    {
        IMethodSymbol? constructor = operation.Constructor;
        CheckRefLike(operation.Type!);
        if (constructor is null || operation.Initializer is not null || operation.Type!.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            throw new UnsupportedException("special object creation", "特殊なオブジェクトの作成");
        }

        CheckCallerSensitive(constructor);
        if (constructor.IsImplicitlyDeclared && operation.Type.IsValueType && constructor.Parameters.IsEmpty)
        {
            return new IrNode(Op.Default, Names.GetType(operation.Type));
        }

        if (operation.IsImplicit && operation.Type.Name == "SwitchExpressionException" && operation.Syntax is SwitchExpressionSyntax switchSyntax
            && _switchInputs.TryGetValue(switchSyntax, out IrNode? input))
        {
            // どの値が一致しなかったのかを、通常のコンパイル結果と同じように知らせる
            return new IrNode(
                Op.New,
                new MethodRef { DeclaringType = Names.GetType(operation.Type), Name = ".ctor", ParameterTypes = [ObjectType] },
                new[] { ConvertTo(input, _types[input], _context.Object) });
        }

        IrNode[] arguments = LowerCallOperands(null, operation.Arguments, constructor.Parameters, out _);
        return new IrNode(Op.New, Names.GetMethod(constructor), arguments);
    }

    private readonly Dictionary<SwitchExpressionSyntax, IrNode> _switchInputs = [];

    /// <param name="exposedType">中のメソッドを調べられうる場合の、作るデリゲートの型。それ以外では null。</param>
    private IrNode LowerDelegateCreation(IDelegateCreationOperation operation, ITypeSymbol? exposedType = null)
    {
        ITypeSymbol type = exposedType ?? operation.Type!;
        if (type.TypeKind != TypeKind.Delegate || type.IsAnonymousType)
        {
            throw new UnsupportedException($"conversion to {type.ToDisplayString()}", $"{type.ToDisplayString()} への変換");
        }

        string typeName = Names.GetType(type);
        switch (operation.Target)
        {
            case IFlowAnonymousFunctionOperation lambda:
                foreach (IParameterSymbol parameter in lambda.Symbol.Parameters)
                {
                    if (parameter.RefKind == Microsoft.CodeAnalysis.RefKind.Ref || parameter.Type.IsRefLikeType)
                    {
                        throw new UnsupportedException("lambda that takes a ref parameter or a Span", "ref 引数または Span を受け取るラムダ");
                    }
                }

                CheckReturnType(lambda.Symbol);
                var inner = new FunctionLowerer(
                    _context, _model, this, lambda.Symbol, _graph.GetAnonymousFunctionControlFlowGraph(lambda), _name + FunctionInfo.LambdaSuffix, isIterator: false);
                return new IrNode(Op.Lambda, typeName, inner.Lower(), exposedType is null ? null : CreateFacade(lambda.Symbol, lambda.Syntax));
            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference:
                return new IrNode(
                    Op.LocalFunctionDelegate,
                    typeName,
                    GetSlot(reference.Method.OriginalDefinition),
                    exposedType is null ? null : CreateFacade(reference.Method, reference.Method.DeclaringSyntaxReferences[0].GetSyntax()));
            case IMethodReferenceOperation reference:
                CheckCallerSensitive(reference.Method);
                if (reference.ConstrainedToType is not null)
                {
                    throw new UnsupportedException("delegate to a static abstract method", "静的抽象メソッドのデリゲート");
                }

                // `items.Contains` のように拡張メソッドを渡す場合、Roslyn は対象の式を教えてくれない
                if (reference.Instance is null && type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke }
                    && (invoke.Parameters.Length < reference.Method.Parameters.Length || ExtensionMembers.Contains(reference.Method)))
                {
                    throw new UnsupportedException("delegate to an extension method", "拡張メソッドのデリゲート");
                }

                return new IrNode(
                    Op.MethodDelegate,
                    typeName,
                    Names.GetMethod(reference.Method),
                    reference.Method.IsStatic && !reference.Method.IsExtensionMethod || reference.Instance is null ? null : Lower(reference.Instance),
                    IsBaseReference(reference.Instance) ? CallKind.NonVirtual : CallKind.Normal);
            case { Type.TypeKind: TypeKind.Delegate } source:
                return new IrNode(
                    Op.MethodDelegate, typeName, Names.GetMethod(((INamedTypeSymbol)source.Type).DelegateInvokeMethod!), Lower(source), CallKind.Normal);
            default:
                throw new UnsupportedException($"delegate creation from {operation.Target.Kind}", $"デリゲートの作成 {operation.Target.Kind}");
        }
    }

    private IrNode LowerEventAssignment(IEventAssignmentOperation operation)
    {
        IOperation current = operation.EventReference;
        while (current is IParenthesizedOperation parenthesized)
        {
            current = parenthesized.Operand;
        }

        var reference = (IEventReferenceOperation)current;
        IMethodSymbol accessor = (operation.Adds ? reference.Event.AddMethod : reference.Event.RemoveMethod) ?? throw new UnsupportedException("event", "イベント");
        if (reference.Instance is null)
        {
            return CreateCall(accessor, null, [Lower(operation.HandlerValue)], isBase: false, reference.ConstrainedToType);
        }

        IrNode[] operands = LowerInOrder(new Operand(() => Lower(reference.Instance), OperandKind.Receiver), Value(operation.HandlerValue));
        return CreateCall(accessor, operands[0], [operands[1]], IsBaseReference(reference.Instance), null);
    }

    // ---- await ----

    /// <returns>結果。void なら null。</returns>
    private IrNode? LowerAwait(IAwaitOperation operation)
    {
        if (operation.Operation.Type is null or IDynamicTypeSymbol)
        {
            throw new UnsupportedException("await on dynamic", "dynamic の await");
        }

        IrNode value = Lower(operation.Operation);
        IMethodSymbol? pattern = operation.Syntax is AwaitExpressionSyntax syntax ? _model.GetAwaitExpressionInfo(syntax).GetAwaiterMethod : null;
        MethodRef? getAwaiter = pattern is null ? null
            : ExtensionMembers.GetImplementation(pattern) is { } implementation ? Names.GetMethod(implementation)
            : pattern.IsExtensionMethod ? Names.GetMethod(pattern) : null;
        CheckEmittable();
        var resume = new BlockBuilder(_current.Region);
        End(Op.Await, value, getAwaiter, resume, null);
        Append(resume);
        if (operation.Type is null or { SpecialType: SpecialType.System_Void })
        {
            Emit(new IrNode(Op.AwaitResult, "[System.Runtime]System.Void"));
            return null;
        }

        IrNode result = NewTemporary(operation.Type);
        Emit(new IrNode(Op.Assign, result, new IrNode(Op.AwaitResult, Names.GetType(operation.Type))));
        return result;
    }

    // ---- 配列、タプル、文字列 ----

    private IrNode LowerArrayCreation(IArrayCreationOperation operation)
    {
        var type = (IArrayTypeSymbol)operation.Type!;
        string element = Names.GetType(type.ElementType);
        if (operation.Initializer is not { } initializer)
        {
            return new IrNode(Op.NewArray, element, LowerInOrder([.. operation.DimensionSizes.Select(Value)]));
        }

        if (type.Rank == 1)
        {
            // 何も渡されなかった可変長引数
            if (operation.IsImplicit && initializer.ElementValues.IsEmpty)
            {
                return CreateEmptyArray(type.ElementType);
            }

            return new IrNode(Op.ArrayInit, element, LowerInOrder([.. initializer.ElementValues.Select(Value)]));
        }

        // 多次元配列は、作ってから 1 つずつ代入する
        IrNode array = Spill(Typed(new IrNode(Op.NewArray, element, LowerInOrder([.. operation.DimensionSizes.Select(Value)])), type));
        Fill(initializer, []);
        return array;

        void Fill(IArrayInitializerOperation values, ImmutableArray<int> indices)
        {
            for (int i = 0; i < values.ElementValues.Length; i++)
            {
                ImmutableArray<int> position = indices.Add(i);
                if (values.ElementValues[i] is IArrayInitializerOperation nested)
                {
                    Fill(nested, position);
                }
                else
                {
                    IrNode value = Lower(values.ElementValues[i]);
                    Emit(new IrNode(Op.Assign, new IrNode(Op.Element, array, position.Select(Int32).ToArray()), value));
                }
            }
        }
    }

    private IrNode LowerTuple(ITupleOperation operation)
    {
        var type = (INamedTypeSymbol)(operation.Type ?? operation.NaturalType ?? throw new UnsupportedException("tuple without a type", "型のないタプル"));
        return CreateTuple(type, LowerInOrder([.. operation.Elements.Select(Value)]));
    }

    private IrNode CreateTuple(INamedTypeSymbol type, IrNode[] elements)
    {
        INamedTypeSymbol underlying = type.TupleUnderlyingType ?? type;
        if (elements.Length > 7)
        {
            elements = [.. elements[..7], CreateTuple((INamedTypeSymbol)underlying.TypeArguments[7], elements[7..])];
        }

        return Typed(
            new IrNode(
                Op.New,
                new MethodRef
                {
                    DeclaringType = Names.GetType(underlying),
                    Name = ".ctor",
                    ParameterTypes = [.. Enumerable.Range(0, elements.Length).Select(x => $"!{x}")],
                },
                elements),
            type);
    }

    private IrNode LowerInterpolatedString(IInterpolatedStringOperation operation)
    {
        IInterpolationOperation[] holes = [.. operation.Parts.OfType<IInterpolationOperation>()];
        IrNode[] values = LowerInOrder([.. holes.Select(x => Value(StripBoxing(x.Expression)))]);
        List<IrNode> parts = [];
        int index = 0;
        foreach (IInterpolatedStringContentOperation part in operation.Parts)
        {
            if (part is IInterpolatedStringTextOperation text)
            {
                parts.Add(new IrNode(Op.Const, "[System.Runtime]System.String", (string)text.Text.ConstantValue.Value!));
            }
            else if (part is IInterpolationOperation hole)
            {
                CheckRefLike(StripBoxing(hole.Expression).Type!);
                parts.Add(new IrNode(
                    Op.Hole, values[index++], hole.Alignment is null ? 0 : Convert.ToInt32(hole.Alignment.ConstantValue.Value), (string?)hole.FormatString?.ConstantValue.Value));
            }
            else
            {
                throw new UnsupportedException($"interpolated string part {part.Kind}", $"補間文字列の部品 {part.Kind}");
            }
        }

        return new IrNode(Op.Interpolate, parts.ToArray());
    }

    /// <summary>FormattableString に変換される補間文字列。</summary>
    private IrNode LowerFormattableString(IInterpolatedStringOperation operation, ITypeSymbol type)
    {
        var format = new System.Text.StringBuilder();
        List<IOperation> holes = [];
        foreach (IInterpolatedStringContentOperation part in operation.Parts)
        {
            if (part is IInterpolatedStringTextOperation text)
            {
                format.Append(((string)text.Text.ConstantValue.Value!).Replace("{", "{{").Replace("}", "}}"));
                continue;
            }

            var hole = (IInterpolationOperation)part;
            format.Append('{').Append(holes.Count);
            if (hole.Alignment is not null)
            {
                format.Append(',').Append(hole.Alignment.ConstantValue.Value);
            }

            if (hole.FormatString is not null)
            {
                format.Append(':').Append(hole.FormatString.ConstantValue.Value);
            }

            format.Append('}');
            holes.Add(StripBoxing(hole.Expression));
        }

        IrNode[] values = LowerInOrder([.. holes.Select(x => new Operand(() => ConvertTo(Lower(x), x.Type!, _context.Object)))]);
        IrNode result = CreateStaticCall(
            "[System.Runtime]System.Runtime.CompilerServices.FormattableStringFactory",
            "Create",
            ["[System.Runtime]System.String", $"{ObjectType}[]"],
            [new IrNode(Op.Const, "[System.Runtime]System.String", format.ToString()), new IrNode(Op.ArrayInit, ObjectType, values)]);
        return ConvertTo(result, _context.GetType("System.FormattableString"), type);
    }

    /// <summary>文字列にするだけの値に付いた object への変換を外す。</summary>
    private static IOperation StripBoxing(IOperation operation)
        => operation is IConversionOperation { IsImplicit: true, Type.SpecialType: SpecialType.System_Object, OperatorMethod: null, ConstantValue.HasValue: false, Operand: { Type: not null and not IDynamicTypeSymbol } operand }
            ? operand : operation;

    // ---- コレクション式 ----

    private IrNode LowerCollectionExpression(ICollectionExpressionOperation operation)
    {
        // C# 15 の [with(capacity), ...]。知らない要素を無視すると、黙って違う結果になる
        if (operation.Syntax is CollectionExpressionSyntax syntax && syntax.Elements.Any(x => x is not (ExpressionElementSyntax or SpreadElementSyntax)))
        {
            throw new UnsupportedException("collection expression with arguments", "引数のあるコレクション式");
        }

        ITypeSymbol type = operation.Type!;
        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return CreateArray(operation, array.ElementType);
        }

        if (type is not INamedTypeSymbol named)
        {
            throw new UnsupportedException("collection expression", "コレクション式");
        }

        if (named.IsRefLikeType)
        {
            if (named.ContainingNamespace.ToDisplayString() != "System" || named.Name is not ("Span" or "ReadOnlySpan"))
            {
                throw new UnsupportedException("collection expression", "コレクション式");
            }

            // Span は配列そのものを見せないので、空でも共有のものにする必要はない
            IrNode items = operation.Elements.IsEmpty
                ? new IrNode(Op.ArrayInit, Names.GetType(named.TypeArguments[0]), Array.Empty<IrNode>())
                : CreateArray(operation, named.TypeArguments[0]);
            return new IrNode(Op.SpanArgument, items, Names.GetType(named));
        }

        string definition = named.OriginalDefinition.ToDisplayString();
        switch (definition)
        {
            case "System.Collections.Generic.List<T>" or "System.Collections.Generic.IList<T>" or "System.Collections.Generic.ICollection<T>":
                INamedTypeSymbol list = _context.GetType("System.Collections.Generic.List`1").Construct(named.TypeArguments[0]);
                return ConvertTo(CreateList(operation, list, named.TypeArguments[0]), list, named);
            case "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.IReadOnlyList<T>"
                when operation.Elements.IsEmpty:
                return ConvertTo(CreateEmptyArray(named.TypeArguments[0]), _context.Compilation.CreateArrayTypeSymbol(named.TypeArguments[0]), named);
            case "System.Collections.Generic.IEnumerable<T>" or "System.Collections.Generic.IReadOnlyCollection<T>" or "System.Collections.Generic.IReadOnlyList<T>":
                // 書き換えられない一覧として見せる
                INamedTypeSymbol readOnly = _context.GetType("System.Collections.ObjectModel.ReadOnlyCollection`1").Construct(named.TypeArguments[0]);
                IrNode wrapped = new(
                    Op.New,
                    new MethodRef
                    {
                        DeclaringType = Names.GetType(readOnly),
                        Name = ".ctor",
                        ParameterTypes = ["[System.Runtime]System.Collections.Generic.IList`1⟨!0⟩"],
                    },
                    new[] { CreateArray(operation, named.TypeArguments[0]) });
                return ConvertTo(Typed(wrapped, readOnly), readOnly, named);
        }

        if (operation.ConstructMethod is { IsStatic: true, Parameters: [{ Type: INamedTypeSymbol { Name: "ReadOnlySpan" } span }] } builder)
        {
            // [CollectionBuilder] の付いた型。要素をまとめて受け取る作成用のメソッドが決まっている
            var elements = new IrNode(Op.SpanArgument, CreateArray(operation, span.TypeArguments[0]), Names.GetType(span));
            return CreateCall(builder, null, [elements], isBase: false, null);
        }

        if (operation.ConstructMethod is { MethodKind: MethodKind.Constructor } constructor)
        {
            return CreateWithAdd(operation, named, constructor);
        }

        throw new UnsupportedException($"collection expression of {definition}", $"{definition} のコレクション式");
    }

    /// <summary>空の配列。C# のコンパイラと同じように共有のものを使い、何度評価しても同じオブジェクトになるようにする。</summary>
    private IrNode CreateEmptyArray(ITypeSymbol elementType)
        => Typed(
            CreateStaticCall("[System.Runtime]System.Array", "Empty", [], [], [Names.GetType(elementType)]),
            _context.Compilation.CreateArrayTypeSymbol(elementType));

    private IrNode CreateArray(ICollectionExpressionOperation operation, ITypeSymbol elementType)
    {
        string element = Names.GetType(elementType);
        if (operation.Elements.IsEmpty)
        {
            return CreateEmptyArray(elementType);
        }

        if (!operation.Elements.Any(x => x is ISpreadOperation))
        {
            return Typed(
                new IrNode(Op.ArrayInit, element, LowerInOrder([.. operation.Elements.Select(Value)])),
                _context.Compilation.CreateArrayTypeSymbol(elementType));
        }

        INamedTypeSymbol list = _context.GetType("System.Collections.Generic.List`1").Construct(elementType);
        IrNode values = CreateList(operation, list, elementType);
        return Typed(
            new IrNode(
                Op.Call, new MethodRef { DeclaringType = Names.GetType(list), Name = "ToArray", ParameterTypes = [] }, values, Array.Empty<IrNode>(), CallKind.Normal, null),
            _context.Compilation.CreateArrayTypeSymbol(elementType));
    }

    private IrNode CreateList(ICollectionExpressionOperation operation, INamedTypeSymbol list, ITypeSymbol elementType)
    {
        string type = Names.GetType(list);
        IrNode target = Spill(Typed(new IrNode(Op.New, new MethodRef { DeclaringType = type, Name = ".ctor", ParameterTypes = [] }, Array.Empty<IrNode>()), list));
        foreach (IOperation element in operation.Elements)
        {
            if (element is not ISpreadOperation spread)
            {
                Emit(new IrNode(
                    Op.Call, new MethodRef { DeclaringType = type, Name = "Add", ParameterTypes = ["!0"] }, target, new[] { Lower(element) }, CallKind.Normal, null));
                continue;
            }

            INamedTypeSymbol enumerable = GetEnumerable(elementType);
            if ((spread.ElementConversion.IsIdentity || spread.ElementConversion.IsReference)
                && _context.Compilation.ClassifyConversion(spread.Operand.Type!, enumerable).IsImplicit)
            {
                Emit(new IrNode(
                    Op.Call,
                    new MethodRef { DeclaringType = type, Name = "AddRange", ParameterTypes = ["[System.Runtime]System.Collections.Generic.IEnumerable`1⟨!0⟩"] },
                    target,
                    new[] { ConvertTo(Lower(spread.Operand), spread.Operand.Type!, enumerable) },
                    CallKind.Normal,
                    null));
                continue;
            }

            ForEach(spread, value => Emit(new IrNode(
                Op.Call,
                new MethodRef { DeclaringType = type, Name = "Add", ParameterTypes = ["!0"] },
                target,
                new[] { ApplyConversion(value, spread.ElementType!, elementType, spread.GetElementConversion()) },
                CallKind.Normal,
                null)));
        }

        return target;
    }

    /// <summary>`new T()` のように、省略された引数。</summary>
    private IrNode CreateOmittedArgument(IParameterSymbol parameter)
    {
        string type = Names.GetType(parameter.Type);
        if (parameter.IsParams)
        {
            ITypeSymbol element = parameter.Type switch
            {
                IArrayTypeSymbol array => array.ElementType,
                INamedTypeSymbol { IsRefLikeType: true, TypeArguments: [var argument] } => argument,
                _ => throw new UnsupportedException("omitted params argument", "可変長引数の省略"),
            };
            var empty = new IrNode(Op.ArrayInit, Names.GetType(element), Array.Empty<IrNode>());
            return parameter.Type.IsRefLikeType ? new IrNode(Op.SpanArgument, empty, type) : empty;
        }

        return !parameter.HasExplicitDefaultValue ? throw new UnsupportedException("argument that cannot be omitted", "省略できない引数")
            : parameter.ExplicitDefaultValue is { } value ? new IrNode(Op.Const, type, value)
            : new IrNode(Op.Default, type);
    }

    /// <summary>引数なしで作れるコンストラクターと、Add を持つ型。</summary>
    private IrNode CreateWithAdd(ICollectionExpressionOperation operation, INamedTypeSymbol type, IMethodSymbol constructor)
    {
        IrNode[] arguments = [.. constructor.Parameters.Select(CreateOmittedArgument)];
        IrNode target = Spill(Typed(new IrNode(Op.New, Names.GetMethod(constructor), arguments), type));
        foreach (IOperation element in operation.Elements)
        {
            if (element is not ISpreadOperation spread)
            {
                Add(Lower(element), element.Type ?? throw new UnsupportedException("collection expression element", "コレクション式の要素"));
            }
            else if (spread.ElementConversion.IsIdentity)
            {
                ForEach(spread, value => Add(value, spread.ElementType!));
            }
            else
            {
                throw new UnsupportedException("spread element with a conversion", "変換を伴うスプレッド要素");
            }
        }

        return target;

        void Add(IrNode value, ITypeSymbol elementType)
        {
            IMethodSymbol add = GetAllMembers(type, "Add").OfType<IMethodSymbol>().FirstOrDefault(
                    x => !x.IsStatic && x.Parameters is [{ RefKind: Microsoft.CodeAnalysis.RefKind.None } parameter] && SymbolEqualityComparer.Default.Equals(parameter.Type, elementType))
                ?? throw new UnsupportedException($"collection expression of {type.ToDisplayString()}", $"{type.ToDisplayString()} のコレクション式");
            Emit(CreateCall(add, target, [value], isBase: false, null));
        }
    }

    /// <summary>スプレッド要素 (`.. source`) の中身を 1 つずつ処理する。</summary>
    private void ForEach(ISpreadOperation spread, Action<IrNode> body)
    {
        ITypeSymbol elementType = spread.ElementType ?? throw new UnsupportedException("spread element", "スプレッド要素");
        ITypeSymbol type = spread.Operand.Type!;
        IrNode array = Lower(spread.Operand);
        if (type is not IArrayTypeSymbol { Rank: 1 })
        {
            INamedTypeSymbol enumerable = GetEnumerable(elementType);
            if (!_context.Compilation.ClassifyConversion(type, enumerable).IsImplicit)
            {
                throw new UnsupportedException("spread element that is not an IEnumerable<T>", "IEnumerable<T> ではないもののスプレッド要素");
            }

            array = CreateStaticCall(
                "[System.Linq]System.Linq.Enumerable",
                "ToArray",
                ["[System.Runtime]System.Collections.Generic.IEnumerable`1⟨!!0⟩"],
                [ConvertTo(array, type, enumerable)],
                [Names.GetType(elementType)]);
        }

        array = Spill(Typed(array, _context.Compilation.CreateArrayTypeSymbol(elementType)));
        IrNode index = NewTemporary(_context.Int32);
        Emit(new IrNode(Op.Assign, index, Int32(0)));
        CheckEmittable();
        var head = new BlockBuilder(_current.Region);
        var item = new BlockBuilder(_current.Region);
        var exit = new BlockBuilder(_current.Region);
        End(Op.Jump, head);
        Append(head);
        End(Op.Branch, new IrNode(Op.Binary, BinaryOp.LessThan, index, new IrNode(Op.Length, array), false), item, exit);
        Append(item);
        body(Typed(new IrNode(Op.Element, array, new[] { index }), elementType));
        Emit(new IrNode(Op.Assign, index, new IrNode(Op.Binary, BinaryOp.Add, index, Int32(1), false)));
        End(Op.Jump, head);
        Append(exit);
    }

    private INamedTypeSymbol GetEnumerable(ITypeSymbol elementType)
        => _context.Compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T).Construct(elementType);

    private static IEnumerable<ISymbol> GetAllMembers(INamedTypeSymbol? type, string name)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            foreach (ISymbol member in current.GetMembers(name))
            {
                yield return member;
            }
        }
    }
}
