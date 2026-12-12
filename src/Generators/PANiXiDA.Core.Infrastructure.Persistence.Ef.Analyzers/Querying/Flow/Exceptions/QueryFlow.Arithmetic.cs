using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private static readonly ImmutableHashSet<SpecialType> s_throwingArithmeticTypes =
    [
        SpecialType.System_Char, SpecialType.System_SByte, SpecialType.System_Byte, SpecialType.System_Int16,
        SpecialType.System_UInt16, SpecialType.System_Int32, SpecialType.System_UInt32, SpecialType.System_Int64,
        SpecialType.System_UInt64, SpecialType.System_IntPtr, SpecialType.System_UIntPtr, SpecialType.System_Decimal
    ];

    private bool CanThrowConversion(IConversionOperation operation) =>
        operation.OperatorMethod is not null || CanOverflowConversion(operation) || CanFailCast(operation);

    private static bool CanThrowUnary(IUnaryOperation operation) =>
        !operation.ConstantValue.HasValue && (!operation.IsLifted || !PersistenceOperations.IsNullConstant(operation.Operand))
        && (operation.OperatorMethod is not null || IsDynamic(operation.Operand)
            || (operation.IsChecked && operation.OperatorKind == UnaryOperatorKind.Minus
                && ArithmeticType(operation.Type) is { SpecialType: not SpecialType.System_Decimal } type && HasThrowingArithmetic(type)));

    private static bool CanThrowBinary(IBinaryOperation operation) => CanThrowArithmetic(operation.OperatorKind, operation.OperatorMethod,
        operation.Type, (operation.LeftOperand, operation.RightOperand), operation.IsLifted,
        operation.IsChecked, operation.ConstantValue.HasValue);

    private static bool CanThrowCompoundAssignment(ICompoundAssignmentOperation operation) => CanThrowArithmetic(operation.OperatorKind, operation.OperatorMethod,
        operation.Type, (operation.Target, operation.Value), operation.IsLifted, operation.IsChecked, folded: false);

    private static bool CanThrowArithmetic(BinaryOperatorKind kind, IMethodSymbol? method, ITypeSymbol? result,
        (IOperation Left, IOperation Right) operands, bool lifted, bool checkedRange, bool folded)
    {
        var (left, right) = operands;
        if (folded || (lifted && (PersistenceOperations.IsNullConstant(left) || PersistenceOperations.IsNullConstant(right))))
        {
            return false;
        }

        if (method is not null || IsConcatenation(kind, result) || HasDynamicOperand(left, right))
        {
            return true;
        }

        var type = ArithmeticType(result);
        var decimalArithmetic = PersistenceSymbols.IsSpecialType(type, SpecialType.System_Decimal);
        return kind switch
        {
            BinaryOperatorKind.Add or BinaryOperatorKind.Subtract when decimalArithmetic => DecimalConstant(left) != 0m && DecimalConstant(right) != 0m,
            BinaryOperatorKind.Multiply when decimalArithmetic => CanIncreaseMagnitude(DecimalConstant(left)) && CanIncreaseMagnitude(DecimalConstant(right)),
            BinaryOperatorKind.Divide when decimalArithmetic => DecimalConstant(right) is not (<= -1m or >= 1m),
            BinaryOperatorKind.Remainder when decimalArithmetic => DecimalConstant(right) is null or 0m,
            BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder => CanFailIntegralDivision(left, right),
            _ => !decimalArithmetic && checkedRange && HasThrowingArithmetic(type)
        };

        static bool CanIncreaseMagnitude(decimal? multiplier) => multiplier is not (>= -1m and <= 1m);

        static decimal? DecimalConstant(IOperation operand) => operand.ConstantValue.Value as decimal?
            ?? (operand is IConversionOperation { Conversion.IsNullable: true, OperatorMethod: null } lift
                ? lift.Operand.ConstantValue.Value as decimal? : null);
    }

    private static bool CanThrowIncrement(IIncrementOrDecrementOperation operation)
    {
        var type = ArithmeticType(operation.Type);
        return operation.OperatorMethod is not null || IsDynamic(operation.Target) || PersistenceSymbols.IsSpecialType(type, SpecialType.System_Decimal)
            || (operation.IsChecked && HasThrowingArithmetic(type));
    }

    private static bool IsConcatenation(BinaryOperatorKind kind, ITypeSymbol? type) =>
        kind == BinaryOperatorKind.Add && PersistenceSymbols.IsSpecialType(type, SpecialType.System_String);

    private static bool CanFailIntegralDivision(IOperation left, IOperation right)
    {
        var divisorType = ArithmeticType(right.Type);
        if (!HasThrowingArithmetic(ArithmeticType(left.Type)) || !HasThrowingArithmetic(divisorType))
        {
            return false;
        }

        var divisor = right is IConversionOperation { Conversion.IsNullable: true, OperatorMethod: null } lift
            && PersistenceSymbols.Equal(divisorType, lift.Operand.Type) ? lift.Operand : right;
        return divisor.ConstantValue.Value switch
        {
            int value => value is 0 or -1,
            long value => value is 0L or -1L,
            uint value => value == 0U,
            ulong value => value == 0UL,
            _ => true
        };
    }

    private bool CanOverflowConversion(IConversionOperation conversion)
    {
        if (conversion.Conversion.IsImplicit || conversion.ConstantValue.HasValue
            || PersistenceOperations.IsNullConstant(conversion.Operand))
        {
            return false;
        }

        var source = ArithmeticType(conversion.Operand.Type);
        var type = ArithmeticType(conversion.Type);
        return CanOverflowDecimalConversion(source, type)
            || evaluator.CanOverflowLiftedOrEnumConversion(conversion, source, type)
            || (conversion.IsChecked && conversion.Conversion.IsNumeric && HasThrowingArithmetic(type));
    }

    private static bool CanOverflowDecimalConversion(ITypeSymbol? source, ITypeSymbol? target) =>
        PersistenceSymbols.IsSpecialType(target, SpecialType.System_Decimal)
            ? PersistenceSymbols.IsSpecialType(source, SpecialType.System_Single) || PersistenceSymbols.IsSpecialType(source, SpecialType.System_Double)
            : PersistenceSymbols.IsSpecialType(source, SpecialType.System_Decimal) && HasThrowingArithmetic(target);

    private static ITypeSymbol? ArithmeticType(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    private static bool HasThrowingArithmetic(ITypeSymbol? type) => type is not null
        && (type.TypeKind is TypeKind.Dynamic or TypeKind.Enum || s_throwingArithmeticTypes.Contains(type.SpecialType));
}
