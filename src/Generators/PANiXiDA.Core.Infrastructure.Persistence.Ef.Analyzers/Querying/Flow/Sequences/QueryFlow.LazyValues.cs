using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyLazyValue(IPropertyReferenceOperation property, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        state.ForgetSourceResult(property);
        var origins = evaluator.InputOrigins(receiver, state);
        if (!origins.Any(origin => state.HasValue(new LazyFactory(origin))))
        {
            return;
        }

        state.ReplaceWith(Merge(origins.Select(Analyze)));
        state.StoreSourceResult(property, state.Get(property), state.GetOrigins(property));

        QueryState Analyze(IOperation origin)
        {
            var input = state.Copy();
            input.Forget(property);
            var factory = new LazyFactory(origin);
            var value = new LazyValue(origin);
            var initialized = new LazyInitialized(origin);
            if (input.Get(initialized) == QueryGuarantees.Both)
            {
                input.Assign(property, input.Get(value), input.GetOrigins(value));
                return input;
            }

            QueryState? evaluated = null;
            var targets = input.GetOrigins(factory);
            if (!targets.IsEmpty)
            {
                var callback = new Callback([], enumeratesResult: false, returnsResult: true);
                evaluated = Merge(targets.Select(target => AnalyzeDelegateTarget(target, property, input, bindArguments: false,
                    callback: callback, exceptional: exceptional) ?? UnknownCallback(property, input, callback)));
            }
            else if (input.HasValue(factory))
            {
                var creation = (IObjectCreationOperation)origin;
                if (evaluator.ResolveBoundNamedType(creation.Constructor!.ContainingType).TypeArguments[0] is INamedTypeSymbol activated)
                {
                    evaluated = AnalyzeDefaultConstruction(activated, property, input, exceptional);
                    evaluated?.Assign(property, QueryGuarantees.None, [property]);
                }
            }

            if (evaluated is null)
            {
                return input;
            }

            evaluated.Assign(value, evaluated.Get(property), evaluated.GetOrigins(property));
            evaluated.Assign(initialized, QueryGuarantees.Both, []);
            return evaluated;
        }
    }

    private readonly struct LazyFactory(IOperation instance)
    {
        internal IOperation Instance { get; } = instance;
    }

    private readonly struct LazyValue(IOperation instance)
    {
        internal IOperation Instance { get; } = instance;
    }

    private readonly struct LazyInitialized(IOperation instance)
    {
        internal IOperation Instance { get; } = instance;
    }
}
