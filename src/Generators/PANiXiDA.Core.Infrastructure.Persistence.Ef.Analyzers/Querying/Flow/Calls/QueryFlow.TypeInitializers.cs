using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyTypeInitializer(INamedTypeSymbol type, QueryState state, QueryState? exceptional, bool staticFieldAccess = false)
    {
        type = evaluator.ResolveBoundNamedType(type);
        var definition = type.OriginalDefinition;
        var marker = new InitializedType(type);
        if (definition.DeclaringSyntaxReferences.IsEmpty || state.Get(marker) == QueryGuarantees.Both)
        {
            return;
        }

        var (Explicit, _, Graphs) = TypeInitializer(definition);
        if ((!Explicit && !staticFieldAccess) || Graphs.IsEmpty)
        {
            return;
        }

        state.Assign(marker, QueryGuarantees.Both, []);
        var bound = evaluator.WithMethodBinding(type.StaticConstructors.FirstOrDefault());
        if (AnalyzeInitializers(Graphs, bound, state.Copy(), exceptional) is { } completed)
        {
            state.ReplaceWith(completed);
        }
    }

    private (bool Explicit, bool MayThrow, ImmutableArray<ControlFlowGraph> Graphs) TypeInitializer(INamedTypeSymbol definition)
    {
        if (!functions.TypeInitializers.TryGetValue(definition, out var initializer))
        {
            var constructor = evaluator.SourceHelper(definition.StaticConstructors.FirstOrDefault(method => !method.IsImplicitlyDeclared));
            var graphs = evaluator.MemberInitializers(definition, isStatic: true, cancellationToken).ToImmutableArray();
            if (constructor is not null && SourceHelperGraph(constructor) is { } body)
            {
                graphs = graphs.Add(body);
            }

            var mayThrow = graphs.Any(initializerGraph => initializerGraph.Blocks.Any(block => CanThrowBlock(block,
                field => !SymbolEqualityComparer.Default.Equals(field.ContainingType.OriginalDefinition, definition)
                    && !field.ContainingType.StaticConstructors.IsEmpty)));
            initializer = (constructor is not null, mayThrow, graphs);
            functions.TypeInitializers.Add(definition, initializer);
        }

        return initializer;
    }
}
