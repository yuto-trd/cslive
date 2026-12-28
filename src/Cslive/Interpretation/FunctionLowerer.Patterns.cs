using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

// パターンマッチ。左から順に調べる条件式に展開する
internal sealed partial class FunctionLowerer
{
    // プロパティパターンの中で、調べている対象を指す
    private IrNode? _patternInput;

    private IrNode LowerIsPattern(IIsPatternOperation operation)
    {
        IrNode input = Spill(Lower(operation.Value));
        ITypeSymbol type = operation.Value.Type!;
        CheckRefLike(type);
        if (operation.Syntax is SwitchExpressionArmSyntax { Parent: SwitchExpressionSyntax parent })
        {
            _switchInputs.TryAdd(parent, input);
        }

        // 途中で一致しないと分かった時点で残りは評価されないので、この中では文を挟めない
        _conditionalDepth++;
        try
        {
            return LowerPattern(operation.Pattern, input, type);
        }
        finally
        {
            _conditionalDepth--;
        }
    }

    /// <summary>C# 15 の共用体。参照している Roslyn には、これを調べる API がまだない。</summary>
    private static bool IsUnion(ITypeSymbol type)
        => type is INamedTypeSymbol { SpecialType: SpecialType.None, TypeKind: TypeKind.Struct or TypeKind.Class }
            && (type.AllInterfaces.Any(x => x.Name == "IUnion" && x.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices")
                || type.GetAttributes().Any(x => x.AttributeClass is { Name: "UnionAttribute" } attribute && attribute.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices"));

    /// <param name="input">何度評価しても同じ結果になる値。</param>
    private IrNode LowerPattern(IPatternOperation pattern, IrNode input, ITypeSymbol type)
    {
        if (IsUnion(GetUnderlying(type)))
        {
            // 共用体そのものではなく、中に入っている値を調べる
            throw new UnsupportedException("pattern matching on a union", "共用体のパターンマッチ");
        }

        switch (pattern)
        {
            case IDiscardPatternOperation:
                return Boolean(true);
            case INegatedPatternOperation x:
                return new IrNode(Op.Unary, UnaryOp.Not, LowerPattern(x.Pattern, input, type), false);
            case IBinaryPatternOperation x:
                IrNode left = LowerPattern(x.LeftPattern, input, type);
                ITypeSymbol narrowed = x.RightPattern.InputType;
                if (x.OperatorKind == BinaryOperatorKind.And && !SymbolEqualityComparer.Default.Equals(type, narrowed))
                {
                    // `int[] and [1, ..]` のように、左側で型が分かった後は、右側をその型として調べる
                    IrNode target = NewTemporary(narrowed);
                    var assignment = new IrNode(Op.Assign, target, Narrow(input, type, narrowed));
                    return new IrNode(Op.AndAlso, left, Then(assignment, LowerPattern(x.RightPattern, target, narrowed)));
                }

                IrNode right = LowerPattern(x.RightPattern, input, type);
                return new IrNode(x.OperatorKind == BinaryOperatorKind.And ? Op.AndAlso : Op.OrElse, left, right);
            case ITypePatternOperation x:
                return TestType(input, type, x.MatchedType);
            case IDeclarationPatternOperation { MatchesNull: true } x:
                // var x は常に一致する
                return x.DeclaredSymbol is null
                    ? Boolean(true)
                    : Then(Assign(x.DeclaredSymbol, input, type), Boolean(true));
            case IDeclarationPatternOperation x:
                IrNode test = TestType(input, type, x.MatchedType!);
                return x.DeclaredSymbol is null
                    ? test
                    : new IrNode(Op.AndAlso, test, Then(Assign(x.DeclaredSymbol, input, type), Boolean(true)));
            case IConstantPatternOperation x:
                return TestConstant(input, type, x.Value, BinaryOperatorKind.Equals);
            case IRelationalPatternOperation x:
                return TestConstant(input, type, x.Value, x.OperatorKind);
            case IRecursivePatternOperation x:
                return LowerRecursivePattern(x, input, type);
            case IListPatternOperation x:
                return LowerListPattern(x, input, type);
            default:
                throw new UnsupportedException($"pattern {pattern.Kind}", $"パターン {pattern.Kind}");
        }
    }

    private static IrNode Then(IrNode effect, IrNode result) => new(Op.Sequence, new[] { effect }, result);

    private static IrNode And(IEnumerable<IrNode> conditions)
        => conditions.Aggregate((IrNode?)null, (x, y) => x is null ? y : new IrNode(Op.AndAlso, x, y))!;

    private IrNode Assign(ISymbol symbol, IrNode value, ITypeSymbol from)
    {
        ITypeSymbol to = symbol switch
        {
            ILocalSymbol x => x.Type,
            IFieldSymbol x => x.Type,
            _ => throw new UnsupportedException("pattern variable", "パターンの変数"),
        };
        if (symbol is IFieldSymbol)
        {
            throw new UnsupportedException("pattern variable declared as a field", "フィールドへのパターン変数の宣言");
        }

        return new IrNode(Op.Assign, new IrNode(Op.Local, GetSlot(symbol)), Narrow(value, from, to));
    }

    /// <summary>一致することを確かめた後の変換。</summary>
    private IrNode Narrow(IrNode value, ITypeSymbol from, ITypeSymbol to)
        => IsNullable(from) && !IsNullable(to) && SymbolEqualityComparer.Default.Equals(GetUnderlying(from), to)
            ? Typed(new IrNode(Op.NullableValue, value), to)
            : IsOpen(from) || IsOpen(to) ? ConvertTo(ConvertTo(value, from, _context.Object), _context.Object, to) : ConvertTo(value, from, to);

    // 型引数同士の変換は、実行時の型が分からないので object を経由する
    private static bool IsOpen(ITypeSymbol type) => type.TypeKind == TypeKind.TypeParameter;

    private IrNode TestType(IrNode input, ITypeSymbol from, ITypeSymbol to)
        => new(Op.TypeIs, input, Names.GetType(to));

    private IrNode TestConstant(IrNode input, ITypeSymbol type, IOperation constant, BinaryOperatorKind kind)
    {
        if (!constant.ConstantValue.HasValue)
        {
            throw new UnsupportedException("pattern that is not a constant", "定数でないパターン");
        }

        object? value = constant.ConstantValue.Value;
        if (value is null)
        {
            return new IrNode(Op.IsNull, input);
        }

        // object などを調べる場合は、まず型が一致するかどうかを確かめる
        ITypeSymbol constantType = constant.Type!;
        ITypeSymbol core = GetUnderlying(constantType);
        IrNode operand = input;
        List<IrNode> conditions = [];
        if (!SymbolEqualityComparer.Default.Equals(type, core))
        {
            conditions.Add(TestType(input, type, core));
            operand = Narrow(input, type, core);
        }

        var literal = new IrNode(Op.Const, Names.GetType(core), value);
        conditions.Add(value is double.NaN or float.NaN
            ? new IrNode(Op.Unary, UnaryOp.Not, new IrNode(Op.Binary, BinaryOp.Equal, operand, operand, false), false)
            : ComputeBinary(kind, operand, core, literal, core, _context.Boolean, isChecked: false));
        return And(conditions);
    }

    private IrNode LowerRecursivePattern(IRecursivePatternOperation pattern, IrNode input, ITypeSymbol type)
    {
        ITypeSymbol matched = pattern.MatchedType;
        List<IrNode> conditions = [];
        IrNode target = input;
        if (!SymbolEqualityComparer.Default.Equals(type, matched) || !type.IsValueType)
        {
            conditions.Add(SymbolEqualityComparer.Default.Equals(type, matched)
                ? new IrNode(Op.Unary, UnaryOp.Not, new IrNode(Op.IsNull, input), false)
                : TestType(input, type, matched));
            if (!SymbolEqualityComparer.Default.Equals(type, matched))
            {
                target = NewTemporary(matched);
                conditions.Add(Then(new IrNode(Op.Assign, target, Narrow(input, type, matched)), Boolean(true)));
            }
        }

        if (!pattern.DeconstructionSubpatterns.IsEmpty)
        {
            AddDeconstruction(pattern, target, matched, conditions);
        }

        foreach (IPropertySubpatternOperation property in pattern.PropertySubpatterns)
        {
            IrNode? previous = _patternInput;
            _patternInput = target;
            IrNode member = Lower(property.Member);
            _patternInput = previous;
            ITypeSymbol memberType = property.Member.Type!;
            IrNode value = NewTemporary(memberType);
            conditions.Add(Then(new IrNode(Op.Assign, value, member), LowerPattern(property.Pattern, value, memberType)));
        }

        if (pattern.DeclaredSymbol is not null)
        {
            conditions.Add(Then(Assign(pattern.DeclaredSymbol, target, matched), Boolean(true)));
        }

        return conditions.Count == 0 ? Boolean(true) : And(conditions);
    }

    private void AddDeconstruction(IRecursivePatternOperation pattern, IrNode target, ITypeSymbol matched, List<IrNode> conditions)
    {
        int count = pattern.DeconstructionSubpatterns.Length;
        switch (pattern.DeconstructSymbol)
        {
            case IMethodSymbol { Name: "Deconstruct" } method:
                IParameterSymbol[] outputs = [.. method.Parameters.Skip(method.IsStatic ? 1 : 0)];
                IrNode[] results = [.. outputs.Select(x => NewTemporary(x.Type))];
                IEnumerable<IrNode> arguments = results.Select(x => new IrNode(Op.RefArgument, x, Cslive.Ir.RefKind.Out));
                IrNode self = method.IsStatic ? ConvertTo(target, matched, method.Parameters[0].Type) : target;
                IrNode call = CreateCall(method, method.IsStatic ? null : self, method.IsStatic ? [self, .. arguments] : [.. arguments], isBase: false, null);
                conditions.Add(Then(call, Boolean(true)));
                for (int i = 0; i < count; i++)
                {
                    conditions.Add(LowerPattern(pattern.DeconstructionSubpatterns[i], results[i], outputs[i].Type));
                }

                break;
            case null when matched is INamedTypeSymbol { IsTupleType: true } tuple:
                for (int i = 0; i < count; i++)
                {
                    ITypeSymbol elementType = tuple.TupleElements[i].Type;
                    conditions.Add(LowerPattern(pattern.DeconstructionSubpatterns[i], GetTupleElement(target, tuple, i), elementType));
                }

                break;
            default:
                throw new UnsupportedException("positional pattern on ITuple", "ITuple の分解パターン");
        }
    }

    private IrNode LowerListPattern(IListPatternOperation pattern, IrNode input, ITypeSymbol type)
    {
        ITypeSymbol matched = pattern.NarrowedType;
        CheckRefLike(matched);
        List<IrNode> conditions = [];
        IrNode target = input;
        if (!type.IsValueType)
        {
            conditions.Add(new IrNode(Op.Unary, UnaryOp.Not, new IrNode(Op.IsNull, input), false));
        }

        if (!SymbolEqualityComparer.Default.Equals(type, matched))
        {
            throw new UnsupportedException("list pattern with a type conversion", "型の変換を伴うリストパターン");
        }

        int count = pattern.Patterns.Length;
        int sliceIndex = -1;
        for (int i = 0; i < count; i++)
        {
            if (pattern.Patterns[i] is ISlicePatternOperation)
            {
                sliceIndex = i;
            }
        }

        IrNode length = NewTemporary(_context.Int32);
        IrNode getLength = matched is IArrayTypeSymbol
            ? new IrNode(Op.Length, target)
            : CreateCall(FindGetter((IPropertySymbol)pattern.LengthSymbol!)!, target, [], isBase: false, null);
        int required = sliceIndex < 0 ? count : count - 1;
        conditions.Add(Then(
            new IrNode(Op.Assign, length, getLength),
            new IrNode(Op.Binary, sliceIndex < 0 ? BinaryOp.Equal : BinaryOp.GreaterThanOrEqual, length, Int32(required), false)));

        for (int i = 0; i < count; i++)
        {
            if (pattern.Patterns[i] is ISlicePatternOperation slice)
            {
                if (slice.Pattern is not null)
                {
                    conditions.Add(LowerSlice(slice, target, matched, i, required, length));
                }

                continue;
            }

            // スライスより後ろの要素は、末尾から数えた位置にある
            IrNode index = sliceIndex < 0 || i < sliceIndex
                ? Int32(i)
                : new IrNode(Op.Binary, BinaryOp.Subtract, length, Int32(count - i), false);
            (IrNode element, ITypeSymbol elementType) = GetListElement(pattern, target, matched, index);
            IrNode value = NewTemporary(elementType);
            conditions.Add(Then(new IrNode(Op.Assign, value, element), LowerPattern(pattern.Patterns[i], value, elementType)));
        }

        if (pattern.DeclaredSymbol is not null)
        {
            conditions.Add(Then(Assign(pattern.DeclaredSymbol, target, matched), Boolean(true)));
        }

        return And(conditions);
    }

    private (IrNode Element, ITypeSymbol Type) GetListElement(IListPatternOperation pattern, IrNode target, ITypeSymbol type, IrNode index)
    {
        if (type is IArrayTypeSymbol array)
        {
            return (new IrNode(Op.Element, target, new[] { index }), array.ElementType);
        }

        if (pattern.IndexerSymbol is not IPropertySymbol { ReturnsByRef: false, ReturnsByRefReadonly: false } indexer)
        {
            throw new UnsupportedException("list pattern index", "リストパターンの添字");
        }

        IrNode argument = indexer.Parameters[0].Type.SpecialType == SpecialType.System_Int32
            ? index
            : CreateIndex(index, fromEnd: false, _context.GetType("System.Index"));
        return (CreateCall(FindGetter(indexer)!, target, [argument], isBase: false, null), indexer.Type);
    }

    private IrNode LowerSlice(ISlicePatternOperation slice, IrNode target, ITypeSymbol type, int start, int required, IrNode length)
    {
        var count = new IrNode(Op.Binary, BinaryOp.Subtract, length, Int32(required), false);
        IrNode part;
        ITypeSymbol partType;
        if (type is IArrayTypeSymbol array)
        {
            // RuntimeHelpers.GetSubArray(array, new Range(start, start + count))
            INamedTypeSymbol index = _context.GetType("System.Index");
            var range = new IrNode(
                Op.New,
                new MethodRef { DeclaringType = RangeType, Name = ".ctor", ParameterTypes = [IndexType, IndexType] },
                new[]
                {
                    CreateIndex(Int32(start), fromEnd: false, index),
                    CreateIndex(new IrNode(Op.Binary, BinaryOp.Add, count, Int32(start), false), fromEnd: false, index),
                });
            part = CreateStaticCall(
                "[System.Runtime]System.Runtime.CompilerServices.RuntimeHelpers", "GetSubArray", ["!!0[]", RangeType], [target, range], [Names.GetType(array.ElementType)]);
            partType = type;
        }
        else if (slice.SliceSymbol is IMethodSymbol { Parameters.Length: 2 } method)
        {
            part = CreateCall(method, target, [Int32(start), count], isBase: false, null);
            partType = method.ReturnType;
        }
        else
        {
            throw new UnsupportedException("slice pattern", "スライスパターン");
        }

        IrNode value = NewTemporary(partType);
        return Then(new IrNode(Op.Assign, value, part), LowerPattern(slice.Pattern!, value, partType));
    }
}
