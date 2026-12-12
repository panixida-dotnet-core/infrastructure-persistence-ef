using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

internal static class PersistenceOperations
{
    internal static IOperation ArgumentValue(IOperation operation) => operation is IArgumentOperation argument ? argument.Value : operation;

    internal static object? ConstantValue(IOperation? operation) => operation?.ConstantValue.Value;

    internal static int? IntConstant(IOperation? operation) => ConstantValue(operation) as int?;

    internal static bool IsNullConstant(IOperation? operation) => operation is { ConstantValue: { HasValue: true, Value: null } }
        || (operation is IDefaultValueOperation value && PersistenceSymbols.IsNullable(value.Type));

    internal static IEnumerable<IOperation>? LiteralCollectionElements(IOperation operation) => operation switch
    {
        IArrayCreationOperation { Initializer: { } initializer } => ArrayElements(initializer),
        ICollectionExpressionOperation collection => collection.Elements,
        ISpreadOperation spread => [spread.Operand],
        _ => null
    };

    private static IEnumerable<IOperation> ArrayElements(IArrayInitializerOperation initializer) =>
        initializer.ElementValues.SelectMany(element => element is IArrayInitializerOperation nested ? ArrayElements(nested) : [element]);

    internal static IOperation? UnwrapBuiltInConversions(IOperation? operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }
}
