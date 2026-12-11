using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ChunkMember = "Chunk";
    private const string IndexMember = "Index";

    private const string KeyValuePairType = "System.Collections.Generic.KeyValuePair`2";

    internal static int TupleElementIndex(IFieldSymbol field)
    {
        var elements = field.ContainingType.TupleElements;
        var target = (field.CorrespondingTupleField ?? field).Name;
        for (var index = 0; index < elements.Length; index++)
        {
            if (elements[index].CorrespondingTupleField!.Name == target)
            {
                return index;
            }
        }

        return -1;
    }

    internal static int TupleRestOffset(IFieldSymbol field) =>
        field is { Name: nameof(ValueTuple<,,,,,,,>.Rest), CorrespondingTupleField: null, ContainingType.IsTupleType: true, Type: INamedTypeSymbol { IsTupleType: true } tail }
            ? field.ContainingType.TupleElements.Length - tail.TupleElements.Length : -1;

    internal static (IOperation? Root, int Offset) TupleRoot(IOperation? tuple)
    {
        var offset = 0;
        while (tuple is IFieldReferenceOperation field && TupleRestOffset(field.Field) is var position && position >= 0)
        {
            offset += position;
            tuple = field.Instance;
        }

        return (tuple, offset);
    }

    private bool IsTupleZip(IMethodSymbol method) => method.Name == nameof(Enumerable.Zip) && IsLinq(method.ContainingType)
        && method.Parameters.All(parameter => parameter.Name != ResultSelectorParameter);

    internal bool IsTupleIndex(IMethodSymbol method) => method.IsStatic && method.Name == IndexMember && method.Arity == 1 && method.Parameters.Length == 1
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)) || IsAsyncLinq(method.ContainingType));

    internal bool ProducesTupleElements(IMethodSymbol method) => IsTupleZip(method) || IsTupleIndex(method);

    internal bool ProducesTupleElements(IOperation operation, QueryState state) => operation is IInvocationOperation call
        && (ProducesTupleElements(call.TargetMethod) || state.HasValue((operation, 1)));

    internal bool IsChunk(IMethodSymbol method) => method.Name == ChunkMember && IsLinq(method.ContainingType);

    internal IOperation? ChunkRetrievalSource(InvocationTarget call, QueryState state) => IsCollectionElementOperator(call.Method)
        && call.Source is { } source && InputOrigins(source, state).Any(origin => origin is IInvocationOperation invocation && IsChunk(invocation.TargetMethod))
        ? source : null;

    internal static object? TupleVariable(IOperation? operation) => PersistenceOperations.UnwrapBuiltInConversions(operation) switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFlowCaptureReferenceOperation capture => capture.Id,
        _ => null
    };

    internal void CaptureTupleInputs(InvocationTarget call, QueryState state)
    {
        if (IsTupleIndex(call.Method))
        {
            CaptureTupleInput(call.Operation, 1, call.Source, state);
            return;
        }

        var parameters = call.Method.Parameters;
        for (var index = 0; index < parameters.Length; index++)
        {
            CaptureTupleInput(call.Operation, index, index == 0 ? call.Source : call.Argument(parameters[index].Name), state);
        }
    }

    private void CaptureTupleInput(IOperation call, int index, IOperation? input, QueryState state)
    {
        if (input is not null)
        {
            var origins = CollectionElementSources(InputOrigins(input, state), state).ToImmutableHashSet();
            state.Assign((call, index), InputEvidence(input, state) & QueryGuarantees.Mapped, origins);
        }
    }

    internal bool TryTupleElement(IOperation? tuple, int index, QueryState state, out QueryGuarantees evidence, out ImmutableHashSet<IOperation> origins)
    {
        if (TupleVariable(tuple) is { } variable && state.TryGetTupleElement(variable, index, out evidence, out origins))
        {
            return true;
        }

        if (tuple is not null && state.HasValue((tuple, index)))
        {
            evidence = state.Get((tuple, index));
            origins = state.GetOrigins((tuple, index));
            return true;
        }

        return ResolveTupleElement(tuple, index, state, out evidence, out origins);
    }

    private bool ResolveTupleElement(IOperation? tuple, int index, QueryState state, out QueryGuarantees evidence, out ImmutableHashSet<IOperation> origins)
    {
        var pending = new Queue<IOperation>(InputOrigins(tuple, state));
        var visited = new HashSet<IOperation>();
        var sources = ImmutableHashSet.CreateBuilder<IOperation>();
        evidence = QueryGuarantees.Both;
        var found = false;
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            if (origin.Kind == OperationKind.Tuple || ProducesTupleElements(origin, state))
            {
                var input = (origin, index);
                evidence &= state.Get(input);
                sources.UnionWith(state.GetOrigins(input));
                found = true;
            }
            else if (TupleOriginInputs(origin, state) is { } inputs)
            {
                foreach (var input in inputs)
                {
                    pending.Enqueue(input);
                }
            }
            else if (origin is not IInvocationOperation operation || !IsDeferredCallbackApi(operation.TargetMethod)
                || IsDeferredProjection(operation.TargetMethod) || IsDeferredGrouping(operation.TargetMethod))
            {
                evidence = QueryGuarantees.None;
            }
        }

        origins = sources.ToImmutable();
        return found;
    }

    private IEnumerable<IOperation>? TupleOriginInputs(IOperation origin, QueryState state)
    {
        if (origin is IFieldReferenceOperation field && field.Field.ContainingType.IsTupleType && state.HasValue(field))
        {
            return state.GetOrigins(field);
        }

        var buffered = GetBufferedInput(origin, state);
        if (!buffered.IsEmpty)
        {
            return buffered;
        }

        if (ElementSource(origin) is { } source)
        {
            return InputOrigins(source, state);
        }

        if (origin is IArgumentOperation argument)
        {
            return InputOrigins(argument, state);
        }

        if (PersistenceOperations.LiteralCollectionElements(origin) is { } elements)
        {
            return elements;
        }

        return state.HasCopiedElements(origin) ? state.CopiedElementOrigins(origin) : null;
    }

    internal DeconstructionInfo Deconstruction(IDeconstructionAssignmentOperation operation)
    {
        var syntax = operation.Syntax;
        var semanticModel = module.Compilation.GetSemanticModel(syntax.SyntaxTree);
        return syntax is AssignmentExpressionSyntax assignment
            ? semanticModel.GetDeconstructionInfo(assignment)
            : semanticModel.GetDeconstructionInfo((ForEachVariableStatementSyntax)syntax.Parent!);
    }
}
