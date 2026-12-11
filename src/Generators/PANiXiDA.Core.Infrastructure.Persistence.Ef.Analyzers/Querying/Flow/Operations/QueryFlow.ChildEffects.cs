using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyChildEffects(IOperation operation, QueryState state, QueryState? exceptional, QueryState? observed,
        ICollectionExpressionOperation? comparerCollection, ICollectionExpressionOperation? construction)
    {
        var receiver = CapturedReceiver(operation);
        foreach (var child in operation.ChildOperations)
        {
            if (operation is IIsPatternOperation && child is IPatternOperation)
            {
                continue;
            }

            ApplyEffects(child, state, exceptional, observed);
            if (child == receiver || operation is ITupleOperation
                || (operation is IArrayInitializerOperation or ICollectionExpressionOperation
                    && (evaluator.IsTaskExpression(child) || PersistenceSymbols.IsReferenceType(child.Type))))
            {
                evaluator.CaptureEvaluation(child, state);
            }

            if (comparerCollection is not null && comparerCollection.Elements.Contains(child))
            {
                ApplyCollectionExpressionInsertion(comparerCollection, child, state, exceptional);
            }
            else if (construction is not null && construction.Elements.Contains(child))
            {
                ApplySourceCollectionInsertion(construction, child, state, exceptional);
            }
        }
    }
}
