using Cslive.Ir;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Cslive.Interpretation;

// 型変換と演算子
internal sealed partial class FunctionLowerer
{
    private IrNode LowerConversion(IConversionOperation operation)
    {
        IOperation operand = operation.Operand;
        ITypeSymbol type = operation.Type!;
        Conversion conversion = operation.GetConversion();
        if (type.IsRefLikeType)
        {
            return LowerSpanConversion(operand, type);
        }

        if (conversion.IsInterpolatedString)
        {
            return LowerFormattableString((IInterpolatedStringOperation)operand, type);
        }

        if (operand is IFlowAnonymousFunctionOperation or IMethodReferenceOperation)
        {
            throw new UnsupportedException("expression tree", "式ツリー");
        }

        if (conversion.IsCollectionExpression)
        {
            return Lower(operand);
        }

        if (operand.Type is null)
        {
            // 型のない式 (`(1, null)` など) は、変換先の型の式としてそのまま扱われる
            return operand is ITupleOperation tuple && GetUnderlying(type) is INamedTypeSymbol { IsTupleType: true } target
                ? ConvertTo(CreateTuple(target, LowerInOrder([.. tuple.Elements.Select(Value)])), target, type)
                : throw new UnsupportedException($"{operand.Kind} without a type", $"型のない {operand.Kind}");
        }

        if (operand.Type is IDynamicTypeSymbol && type is not IDynamicTypeSymbol && type.SpecialType != SpecialType.System_Object)
        {
            throw new UnsupportedException("conversion from dynamic", "dynamic からの変換");
        }

        if (operand.Type.TypeKind == TypeKind.Delegate
            && (type.SpecialType is SpecialType.System_Delegate or SpecialType.System_MulticastDelegate || operand is IDelegateCreationOperation))
        {
            return LowerDelegateConversion(operand, type);
        }

        if (operand is IPropertyReferenceOperation { Instance: IFlowCaptureReferenceOperation capture }
            && _arrayEnumerators.TryGetValue(capture.Id, out ArrayEnumerator? enumerator))
        {
            // 配列の foreach。要素を object を経由せずに取り出す
            return ConvertTo(GetCurrentElement(enumerator), enumerator.Type.ElementType, type, IsChecked(operation));
        }

        IrNode value = Lower(operand);
        if (operation.IsTryCast)
        {
            return new IrNode(Op.TypeAs, value, Names.GetType(type));
        }

        if (conversion.IsUserDefined && operation.OperatorMethod is { } method)
        {
            return ApplyUserConversion(value, operand.Type, type, method, operation.ConstrainedToType, IsChecked(operation));
        }

        return ApplyBuiltInConversion(value, operand.Type, type, conversion, IsChecked(operation));
    }

    /// <summary>
    /// 桁あふれを例外にする変換か。IConversionOperation.IsChecked は数値型同士の変換でしか true にならないので、
    /// 列挙型や null 許容型の変換では、`checked` の中にあるかどうかを構文から調べる。
    /// </summary>
    private bool IsChecked(IConversionOperation operation)
    {
        if (operation.IsChecked || operation.GetConversion().IsNumeric)
        {
            return operation.IsChecked;
        }

        SyntaxNode? context = operation.Syntax.AncestorsAndSelf().FirstOrDefault(x => x is CheckedExpressionSyntax or CheckedStatementSyntax);
        return context is null
            ? _context.Compilation.Options.CheckOverflow
            : context.IsKind(SyntaxKind.CheckedExpression) || context.IsKind(SyntaxKind.CheckedStatement);
    }

    private IrNode LowerSpanConversion(IOperation operand, ITypeSymbol type)
    {
        if (operand.Type is IArrayTypeSymbol { Rank: 1 } or { SpecialType: SpecialType.System_String } && type.Name is "Span" or "ReadOnlySpan")
        {
            IrNode value = Lower(operand);
            return new IrNode(Op.SpanArgument, value, Names.GetType(type));
        }

        if (operand.Type is { IsRefLikeType: true })
        {
            // Span から ReadOnlySpan への変換は、通常の変換演算子で行える
            INamedTypeSymbol source = (INamedTypeSymbol)operand.Type;
            IMethodSymbol? conversion = source.GetMembers("op_Implicit").OfType<IMethodSymbol>()
                .FirstOrDefault(x => SymbolEqualityComparer.Default.Equals(x.ReturnType, type) && SymbolEqualityComparer.Default.Equals(x.Parameters[0].Type, source));
            if (SymbolEqualityComparer.Default.Equals(source, type))
            {
                return Lower(operand);
            }

            if (conversion is not null)
            {
                return CreateCall(conversion, null, [Lower(operand)], isBase: false, null);
            }
        }

        throw new UnsupportedException($"conversion from {operand.Type?.ToDisplayString()} to {type.ToDisplayString()}", $"{operand.Type?.ToDisplayString()} から {type.ToDisplayString()} への変換");
    }

    /// <summary>コンパイラが分類した変換を適用する。IConversionOperation を経由しない場所 (分解代入など) で使う。</summary>
    private IrNode ApplyConversion(IrNode value, ITypeSymbol from, ITypeSymbol to, Conversion? conversion)
        => conversion is { IsUserDefined: true, MethodSymbol: { } method }
            ? ApplyUserConversion(value, from, to, method, null, isChecked: false)
            : ApplyBuiltInConversion(value, from, to, conversion ?? _context.Compilation.ClassifyConversion(from, to), isChecked: false);

    private IrNode ApplyBuiltInConversion(IrNode value, ITypeSymbol from, ITypeSymbol to, Conversion conversion, bool isChecked)
    {
        if (conversion.IsTupleConversion || (conversion.IsNullable && GetUnderlying(from) is INamedTypeSymbol { IsTupleType: true } && !SymbolEqualityComparer.Default.Equals(GetUnderlying(from), GetUnderlying(to))))
        {
            return ConvertTuple(value, from, to, isChecked);
        }

        bool isKnown = conversion.IsIdentity || conversion.IsNumeric || conversion.IsEnumeration || conversion.IsNullable || conversion.IsReference
            || conversion.IsBoxing || conversion.IsUnboxing || conversion.IsConstantExpression || conversion.IsNullLiteral || conversion.IsDefaultLiteral
            || conversion.IsIntPtr || conversion.IsConditionalExpression || conversion.IsSwitchExpression || conversion.IsObjectCreation
            || conversion.IsTupleLiteralConversion;
        return isKnown
            ? ConvertTo(value, from, to, isChecked)
            : throw new UnsupportedException($"conversion from {from.ToDisplayString()} to {to.ToDisplayString()}", $"{from.ToDisplayString()} から {to.ToDisplayString()} への変換");
    }

    /// <summary>`(int, int)` から `(long, long)` のような、要素ごとの変換。</summary>
    private IrNode ConvertTuple(IrNode value, ITypeSymbol from, ITypeSymbol to, bool isChecked)
    {
        ITypeSymbol core = GetUnderlying(to);
        if (Names.GetType(GetUnderlying(from)) == Names.GetType(core))
        {
            // 要素の名前が違うだけで、実行時には同じ型になる
            return ConvertTo(value, from, to, isChecked);
        }

        if (from is not INamedTypeSymbol { IsTupleType: true } source || core is not INamedTypeSymbol { IsTupleType: true } target)
        {
            throw new UnsupportedException("element-wise conversion of a nullable tuple", "null 許容のタプルの要素ごとの変換");
        }

        value = Spill(_types.ContainsKey(value) ? value : Typed(value, from));
        var elements = new IrNode[source.TupleElements.Length];
        for (int i = 0; i < elements.Length; i++)
        {
            ITypeSymbol elementFrom = source.TupleElements[i].Type;
            ITypeSymbol elementTo = target.TupleElements[i].Type;
            Conversion conversion = _context.Compilation.ClassifyConversion(elementFrom, elementTo);
            IrNode element = GetTupleElement(value, source, i);
            elements[i] = conversion.IsUserDefined
                ? ApplyUserConversion(element, elementFrom, elementTo, conversion.MethodSymbol!, null, isChecked)
                : ApplyBuiltInConversion(element, elementFrom, elementTo, conversion, isChecked);
        }

        return ConvertTo(CreateTuple(target, elements), target, to);
    }

    /// <summary>ユーザー定義の変換演算子。演算子の引数と戻り値の型に合わせるための、組み込みの変換も補う。</summary>
    private IrNode ApplyUserConversion(
        IrNode value, ITypeSymbol from, ITypeSymbol to, IMethodSymbol method, ITypeSymbol? constrainedTo, bool isChecked)
    {
        ITypeSymbol parameter = method.Parameters[0].Type;
        bool isLifted = IsNullable(from) && !IsNullable(parameter) && parameter.IsValueType && IsNullable(to) && !IsNullable(method.ReturnType);
        if (!isLifted)
        {
            IrNode result = CreateCall(method, null, [WrapIn(method.Parameters[0], ConvertTo(value, from, parameter, isChecked))], isBase: false, constrainedTo);
            return ConvertTo(result, method.ReturnType, to, isChecked);
        }

        // null なら null のまま、値があれば中身を変換する
        IrNode operand = Spill(_types.ContainsKey(value) ? value : Typed(value, from));
        ITypeSymbol underlying = GetUnderlying(from);
        IrNode converted = CreateCall(
            method, null, [WrapIn(method.Parameters[0], ConvertTo(new IrNode(Op.NullableValue, operand), underlying, parameter, isChecked))], isBase: false, constrainedTo);
        return new IrNode(Op.Conditional, new IrNode(Op.IsNull, operand), Null(to), ConvertTo(converted, method.ReturnType, to, isChecked));
    }

    private static IrNode WrapIn(IParameterSymbol parameter, IrNode value)
        => parameter.RefKind == Microsoft.CodeAnalysis.RefKind.None ? value : new IrNode(Op.RefArgument, value, Cslive.Ir.RefKind.In);

    /// <summary>組み込みの変換。どの変換になるかは、実行時に型の組み合わせから決まる。</summary>
    private IrNode ConvertTo(IrNode value, ITypeSymbol from, ITypeSymbol to, bool isChecked = false)
    {
        string target = Names.GetType(to);
        return Names.GetType(from) == target ? value : Typed(new IrNode(Op.Convert, value, target, isChecked), to);
    }

    private static bool IsNullable(ITypeSymbol type) => type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    private static ITypeSymbol GetUnderlying(ITypeSymbol type) => IsNullable(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;

    private ITypeSymbol MakeNullable(ITypeSymbol type)
        => _context.Compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(type);

    // ---- 二項演算 ----

    private IrNode LowerBinary(IBinaryOperation operation)
    {
        ITypeSymbol left = operation.LeftOperand.Type ?? _context.Object;
        ITypeSymbol right = operation.RightOperand.Type ?? _context.Object;
        ITypeSymbol type = operation.Type!;
        if (operation.OperatorKind == BinaryOperatorKind.Add && operation.OperatorMethod is null && type.SpecialType == SpecialType.System_String)
        {
            List<IOperation> parts = [];
            Flatten(operation, parts);
            return new IrNode(Op.Concat, LowerInOrder([.. parts.Select(x => Value(StripBoxing(x)))]));
        }

        // `x == null`。比べる型が決まらない null との比較は、演算子を呼ばずに null かどうかだけを調べる
        if (operation.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals && (IsUntypedNull(operation.LeftOperand) || IsUntypedNull(operation.RightOperand)))
        {
            var isNull = new IrNode(Op.IsNull, Lower(IsUntypedNull(operation.LeftOperand) ? operation.RightOperand : operation.LeftOperand));
            return operation.OperatorKind == BinaryOperatorKind.Equals ? isNull : new IrNode(Op.Unary, UnaryOp.Not, isNull, false);
        }

        if (operation.OperatorMethod is { } method && GetUnderlying(left).SpecialType != SpecialType.System_Decimal)
        {
            IrNode[] operands = LowerInOrder(Value(operation.LeftOperand), Value(operation.RightOperand));
            return CallOperator(method, operands, [left, right], operation.IsLifted, type, ToBinaryOp(operation.OperatorKind), operation.ConstrainedToType);
        }

        IrNode[] values = LowerInOrder(Value(operation.LeftOperand), Value(operation.RightOperand));
        return ComputeBinary(operation.OperatorKind, values[0], left, values[1], right, type, operation.IsChecked);

        static void Flatten(IOperation current, List<IOperation> parts)
        {
            if (current is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, Type.SpecialType: SpecialType.System_String, ConstantValue.HasValue: false } nested)
            {
                Flatten(nested.LeftOperand, parts);
                Flatten(nested.RightOperand, parts);
            }
            else
            {
                parts.Add(current);
            }
        }
    }

    private static bool IsUntypedNull(IOperation operation)
        => operation is { Type: null, ConstantValue: { HasValue: true, Value: null } }
            || (operation is IConversionOperation { Operand: { Type: null, ConstantValue: { HasValue: true, Value: null } }, Type: { } type } && IsNullable(type));

    /// <summary>タプル同士の比較。要素をすべて評価してから、前から順に比べる。</summary>
    private IrNode LowerTupleBinary(ITupleBinaryOperation operation)
    {
        List<(IrNode Node, ITypeSymbol Type)> left = [];
        List<(IrNode Node, ITypeSymbol Type)> right = [];
        AddElements(operation.LeftOperand, left);
        AddElements(operation.RightOperand, right);
        if (left.Count != right.Count)
        {
            throw new UnsupportedException("comparison of tuples with different nesting", "入れ子の異なるタプルの比較");
        }

        IrNode equal = And(left.Zip(right, (x, y) => CompareElements(x, y)));
        return operation.OperatorKind == BinaryOperatorKind.Equals ? equal : new IrNode(Op.Unary, UnaryOp.Not, equal, false);

        void AddElements(IOperation operand, List<(IrNode, ITypeSymbol)> elements)
        {
            while (operand is IParenthesizedOperation or IConversionOperation { IsImplicit: true, Operand: ITupleOperation })
            {
                operand = operand is IParenthesizedOperation parenthesized ? parenthesized.Operand : ((IConversionOperation)operand).Operand;
            }

            if (operand is ITupleOperation literal)
            {
                foreach (IOperation element in literal.Elements)
                {
                    AddElements(element, elements);
                }

                return;
            }

            ITypeSymbol type = operand.Type ?? throw new UnsupportedException("comparison of an element without a type", "型のない要素の比較");
            AddFields(Spill(Lower(operand)), type, elements);
        }

        void AddFields(IrNode value, ITypeSymbol type, List<(IrNode, ITypeSymbol)> elements)
        {
            if (type is not INamedTypeSymbol { IsTupleType: true } tuple)
            {
                elements.Add((value, type));
                return;
            }

            for (int i = 0; i < tuple.TupleElements.Length; i++)
            {
                AddFields(GetTupleElement(value, tuple, i), tuple.TupleElements[i].Type, elements);
            }
        }
    }

    private IrNode CompareElements((IrNode Node, ITypeSymbol Type) x, (IrNode Node, ITypeSymbol Type) y)
    {
        ITypeSymbol common = SymbolEqualityComparer.Default.Equals(x.Type, y.Type) || _context.Compilation.ClassifyConversion(y.Type, x.Type) is { IsImplicit: true, IsUserDefined: false }
            ? x.Type
            : _context.Compilation.ClassifyConversion(x.Type, y.Type) is { IsImplicit: true, IsUserDefined: false } ? y.Type
            : throw new UnsupportedException("comparison of tuple elements", "タプルの要素の比較");
        IrNode left = ConvertTo(x.Node, x.Type, common);
        IrNode right = ConvertTo(y.Node, y.Type, common);
        ITypeSymbol core = GetUnderlying(common);
        bool isBuiltIn = !common.IsValueType || core.TypeKind == TypeKind.Enum || core.SpecialType is (>= SpecialType.System_Boolean and <= SpecialType.System_Double)
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
        if (core.SpecialType != SpecialType.System_String && GetAllMembers((core as INamedTypeSymbol)!, "op_Equality").OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Parameters.All(p => SymbolEqualityComparer.Default.Equals(p.Type, core))) is { } method)
        {
            return IsNullable(common) ? throw new UnsupportedException("comparison of tuple elements", "タプルの要素の比較") : CreateCall(method, null, [left, right], isBase: false, null);
        }

        return isBuiltIn
            ? ComputeBinary(BinaryOperatorKind.Equals, left, common, right, common, _context.Boolean, isChecked: false)
            : throw new UnsupportedException($"comparison of {common.ToDisplayString()}", $"{common.ToDisplayString()} の比較");
    }

    /// <summary>組み込みの二項演算。</summary>
    private IrNode ComputeBinary(BinaryOperatorKind kind, IrNode x, ITypeSymbol left, IrNode y, ITypeSymbol right, ITypeSymbol type, bool isChecked)
    {
        BinaryOp op = ToBinaryOp(kind);
        ITypeSymbol leftCore = GetUnderlying(left);
        ITypeSymbol rightCore = GetUnderlying(right);
        if (leftCore.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer || left is IDynamicTypeSymbol || right is IDynamicTypeSymbol)
        {
            throw new UnsupportedException("operation on a pointer or dynamic", "ポインターまたは dynamic の演算");
        }

        if (leftCore.TypeKind == TypeKind.Delegate || rightCore.TypeKind == TypeKind.Delegate)
        {
            return ComputeDelegate(op, x, left, y, right, type);
        }

        bool isComparison = op >= BinaryOp.Equal;
        if (isComparison && !left.IsValueType && !right.IsValueType)
        {
            if (left.SpecialType == SpecialType.System_String && right.SpecialType == SpecialType.System_String)
            {
                return new IrNode(Op.Binary, op, x, y, false);
            }

            // 参照の比較。型引数の場合もあるので object に揃える
            return new IrNode(Op.Binary, op, ConvertTo(x, left, _context.Object), ConvertTo(y, right, _context.Object), false);
        }

        if (isComparison && !SymbolEqualityComparer.Default.Equals(leftCore, rightCore))
        {
            throw new UnsupportedException($"comparison of {left.ToDisplayString()} and {right.ToDisplayString()}", $"{left.ToDisplayString()} と {right.ToDisplayString()} の比較");
        }

        bool isLifted = IsNullable(left) || IsNullable(right);
        if (leftCore.TypeKind != TypeKind.Enum && rightCore.TypeKind != TypeKind.Enum)
        {
            if (isLifted)
            {
                x = ConvertTo(x, left, MakeNullable(leftCore));
                y = ConvertTo(y, right, MakeNullable(rightCore));
            }

            return new IrNode(Op.Binary, op, x, y, isChecked);
        }

        if (isComparison)
        {
            ITypeSymbol common = isLifted ? MakeNullable(leftCore) : leftCore;
            return new IrNode(Op.Binary, op, ConvertTo(x, left, common), ConvertTo(y, right, common), false);
        }

        // 列挙型の演算は、int 以上の幅の整数で計算してから戻す
        INamedTypeSymbol enumType = (INamedTypeSymbol)(leftCore.TypeKind == TypeKind.Enum ? leftCore : rightCore);
        ITypeSymbol promoted = Promote(enumType.EnumUnderlyingType!);
        ITypeSymbol operandType = isLifted ? MakeNullable(promoted) : promoted;
        var result = new IrNode(Op.Binary, op, ConvertTo(x, left, operandType), ConvertTo(y, right, operandType), isChecked);
        return ConvertTo(result, operandType, type, isChecked);
    }

    private IrNode ComputeDelegate(BinaryOp op, IrNode x, ITypeSymbol left, IrNode y, ITypeSymbol right, ITypeSymbol type)
    {
        INamedTypeSymbol @delegate = _context.Compilation.GetSpecialType(SpecialType.System_Delegate);
        string name = op switch
        {
            BinaryOp.Add => "Combine",
            BinaryOp.Subtract => "Remove",
            BinaryOp.Equal => "op_Equality",
            BinaryOp.NotEqual => "op_Inequality",
            _ => throw new UnsupportedException("delegate operation", "デリゲートの演算"),
        };
        string delegateType = Names.GetType(@delegate);
        IrNode result = CreateStaticCall(delegateType, name, [delegateType, delegateType], [ConvertTo(x, left, @delegate), ConvertTo(y, right, @delegate)]);
        return op >= BinaryOp.Equal ? result : ConvertTo(result, @delegate, type);
    }

    /// <summary>演算の前に、int より小さい整数を int に広げる。</summary>
    private ITypeSymbol Promote(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char => _context.Int32,
        _ => type,
    };

    /// <summary>ユーザー定義の演算子。null 許容型に持ち上げられている場合は、null の扱いを補う。</summary>
    private IrNode CallOperator(
        IMethodSymbol method, IrNode[] operands, ITypeSymbol[] types, bool isLifted, ITypeSymbol resultType, BinaryOp? comparison, ITypeSymbol? constrainedTo)
    {
        if (!method.IsStatic || method.ContainingType is null)
        {
            throw new UnsupportedException("instance operator", "インスタンスの演算子");
        }

        if (!isLifted)
        {
            IrNode[] arguments = [.. operands.Select((x, i) => WrapIn(method.Parameters[i], ConvertTo(x, types[i], method.Parameters[i].Type)))];
            return ConvertTo(CreateCall(method, null, arguments, isBase: false, constrainedTo), method.ReturnType, resultType);
        }

        IrNode[] values = [.. operands.Select((x, i) => Spill(_types.ContainsKey(x) ? x : Typed(x, types[i])))];
        IrNode[] unwrapped = [.. values.Select((x, i) => IsNullable(types[i])
            ? ConvertTo(new IrNode(Op.NullableValue, x), GetUnderlying(types[i]), method.Parameters[i].Type)
            : ConvertTo(x, types[i], method.Parameters[i].Type))];
        IrNode call = CreateCall(method, null, [.. unwrapped.Select((x, i) => WrapIn(method.Parameters[i], x))], isBase: false, constrainedTo);
        IrNode anyNull = values.Where((_, i) => IsNullable(types[i])).Select(x => new IrNode(Op.IsNull, x))
            .Aggregate((a, b) => new IrNode(Op.OrElse, a, b));
        IrNode whenNull = comparison switch
        {
            // 両方が null なら等しく、片方だけなら等しくない
            BinaryOp.Equal => BothNull(),
            BinaryOp.NotEqual => new IrNode(Op.Unary, UnaryOp.Not, BothNull(), false),
            >= BinaryOp.Equal => Boolean(false),
            _ => Null(resultType),
        };
        return new IrNode(Op.Conditional, anyNull, whenNull, ConvertTo(call, method.ReturnType, resultType));

        IrNode BothNull() => values.Select((x, i) => IsNullable(types[i]) ? new IrNode(Op.IsNull, x) : Boolean(false))
            .Aggregate((a, b) => new IrNode(Op.AndAlso, a, b));
    }

    private static BinaryOp ToBinaryOp(BinaryOperatorKind kind) => kind switch
    {
        BinaryOperatorKind.Add => BinaryOp.Add,
        BinaryOperatorKind.Subtract => BinaryOp.Subtract,
        BinaryOperatorKind.Multiply => BinaryOp.Multiply,
        BinaryOperatorKind.Divide => BinaryOp.Divide,
        BinaryOperatorKind.Remainder => BinaryOp.Remainder,
        BinaryOperatorKind.And => BinaryOp.And,
        BinaryOperatorKind.Or => BinaryOp.Or,
        BinaryOperatorKind.ExclusiveOr => BinaryOp.Xor,
        BinaryOperatorKind.LeftShift => BinaryOp.ShiftLeft,
        BinaryOperatorKind.RightShift => BinaryOp.ShiftRight,
        BinaryOperatorKind.UnsignedRightShift => BinaryOp.UnsignedShiftRight,
        BinaryOperatorKind.Equals => BinaryOp.Equal,
        BinaryOperatorKind.NotEquals => BinaryOp.NotEqual,
        BinaryOperatorKind.LessThan => BinaryOp.LessThan,
        BinaryOperatorKind.LessThanOrEqual => BinaryOp.LessThanOrEqual,
        BinaryOperatorKind.GreaterThan => BinaryOp.GreaterThan,
        BinaryOperatorKind.GreaterThanOrEqual => BinaryOp.GreaterThanOrEqual,
        _ => throw new UnsupportedException($"operator {kind}", $"演算子 {kind}"),
    };

    // ---- 単項演算 ----

    private IrNode LowerUnary(IUnaryOperation operation)
    {
        ITypeSymbol type = operation.Operand.Type ?? throw new UnsupportedException("operation on a value without a type", "型のない値の演算");
        if (operation.OperatorKind == UnaryOperatorKind.Hat)
        {
            return CreateIndex(Lower(operation.Operand), fromEnd: true, operation.Type!);
        }

        if (operation.OperatorMethod is { } method && GetUnderlying(type).SpecialType != SpecialType.System_Decimal)
        {
            return CallOperator(method, [Lower(operation.Operand)], [type], operation.IsLifted, operation.Type!, null, operation.ConstrainedToType);
        }

        IrNode value = Lower(operation.Operand);
        ITypeSymbol core = GetUnderlying(type);
        switch (operation.OperatorKind)
        {
            case UnaryOperatorKind.Plus:
                return value;
            case UnaryOperatorKind.Not:
                return new IrNode(Op.Unary, UnaryOp.Not, value, false);
            case UnaryOperatorKind.Minus:
                return new IrNode(Op.Unary, UnaryOp.Negate, value, operation.IsChecked);
            case UnaryOperatorKind.BitwiseNegation when core is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType:
                ITypeSymbol promoted = Promote(enumType.EnumUnderlyingType!);
                ITypeSymbol operandType = IsNullable(type) ? MakeNullable(promoted) : promoted;
                return ConvertTo(new IrNode(Op.Unary, UnaryOp.OnesComplement, ConvertTo(value, type, operandType), false), operandType, operation.Type!);
            case UnaryOperatorKind.BitwiseNegation:
                return new IrNode(Op.Unary, UnaryOp.OnesComplement, value, false);
            default:
                throw new UnsupportedException($"operator {operation.OperatorKind}", $"演算子 {operation.OperatorKind}");
        }
    }

    private IrNode ComputeIncrement(IIncrementOrDecrementOperation operation, IrNode old)
    {
        ITypeSymbol type = operation.Target.Type!;
        ITypeSymbol core = GetUnderlying(type);
        if (operation.OperatorMethod is { } method && core.SpecialType != SpecialType.System_Decimal)
        {
            return CallOperator(method, [old], [type], operation.IsLifted, type, null, operation.ConstrainedToType);
        }

        ITypeSymbol promoted = Promote(core is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType ? enumType.EnumUnderlyingType! : core);
        object one = promoted.SpecialType switch
        {
            SpecialType.System_Decimal => 1m,
            SpecialType.System_Double => 1d,
            SpecialType.System_Single => 1f,
            SpecialType.System_Int64 => 1L,
            SpecialType.System_UInt64 => 1UL,
            SpecialType.System_UInt32 => 1U,
            SpecialType.System_Int32 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr => 1,
            _ => throw new UnsupportedException($"increment or decrement of {type.ToDisplayString()}", $"{type.ToDisplayString()} の増減"),
        };
        ITypeSymbol operandType = IsNullable(type) ? MakeNullable(promoted) : promoted;
        BinaryOp op = operation.Kind == OperationKind.Increment ? BinaryOp.Add : BinaryOp.Subtract;
        var result = new IrNode(
            Op.Binary, op, ConvertTo(old, type, operandType), new IrNode(Op.Const, Names.GetType(operandType), one), operation.IsChecked);
        return ConvertTo(result, operandType, type, operation.IsChecked);
    }

    private IrNode ComputeCompound(ICompoundAssignmentOperation operation, IrNode old)
    {
        ITypeSymbol type = operation.Target.Type!;
        ITypeSymbol valueType = operation.Value.Type ?? _context.Object;
        IrNode[] operands;
        if (operation.OperatorKind == BinaryOperatorKind.Add && operation.OperatorMethod is null && type.SpecialType == SpecialType.System_String)
        {
            operands = LowerInOrder(new Operand(() => old), Value(StripBoxing(operation.Value)));
            return new IrNode(Op.Concat, operands);
        }

        operands = LowerInOrder(new Operand(() => old), Value(operation.Value));
        if (operation.GetInConversion().IsUserDefined || operation.GetOutConversion().IsUserDefined)
        {
            throw new UnsupportedException("compound assignment with a user-defined conversion", "ユーザー定義の変換を伴う複合代入");
        }

        if (operation.OperatorMethod is { } method && GetUnderlying(valueType).SpecialType != SpecialType.System_Decimal)
        {
            ITypeSymbol returnType = operation.IsLifted && !IsNullable(method.ReturnType) ? MakeNullable(method.ReturnType) : method.ReturnType;
            return ConvertTo(
                CallOperator(method, operands, [type, valueType], operation.IsLifted, returnType, ToBinaryOp(operation.OperatorKind), operation.ConstrainedToType),
                returnType,
                type,
                operation.IsChecked);
        }

        ITypeSymbol core = GetUnderlying(type);
        if (core.TypeKind is TypeKind.Enum or TypeKind.Delegate || core.SpecialType == SpecialType.System_Boolean)
        {
            return ComputeBinary(operation.OperatorKind, operands[0], type, operands[1], valueType, type, operation.IsChecked);
        }

        // 右辺は演算する型に変換済みなので、左辺をそれに合わせる。シフトだけは右辺が常に int になる
        bool isShift = operation.OperatorKind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift;
        ITypeSymbol operandCore = isShift ? Promote(core) : GetUnderlying(valueType);
        ITypeSymbol operandType = IsNullable(type) || IsNullable(valueType) ? MakeNullable(operandCore) : operandCore;
        IrNode result = ComputeBinary(
            operation.OperatorKind, ConvertTo(operands[0], type, operandType), operandType, operands[1], valueType, operandType, operation.IsChecked);
        return ConvertTo(result, operandType, type, operation.IsChecked);
    }
}
