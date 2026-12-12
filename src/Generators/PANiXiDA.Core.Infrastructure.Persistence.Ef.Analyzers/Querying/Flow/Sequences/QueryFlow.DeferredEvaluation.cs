using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private sealed class DeferredEvaluation(QueryFlow flow, QueryValue evaluator, Functions functions, QueryState state, QueryState? exceptional,
        IEnumerable<IOperation> origins)
    {
        private readonly Queue<IOperation> _pending = new(origins.Where(IsDeferredOrigin));
        private readonly HashSet<IOperation> _visited = [];
        private ITypeSymbol? _inputType;
        private bool _readsElements;
        private bool _singleAdvance;

        internal void Run(ITypeSymbol? inputType, bool readsElements, bool atMostOne, IMethodSymbol? terminal)
        {
            _inputType = inputType;
            _readsElements = readsElements || _pending.OfType<IInvocationOperation>()
                .Any(invocation => evaluator.DeferredReadsEnumeratedElements(invocation.TargetMethod));
            _singleAdvance = atMostOne && _pending.All(origin => origin is IObjectCreationOperation);
            while (_pending.Count > 0)
            {
                VisitOperation(_pending.Dequeue(), terminal);
            }
        }

        private static bool IsDeferredOrigin(IOperation origin) => origin is IInvocationOperation or IObjectCreationOperation;

        private void VisitOperation(IOperation origin, IMethodSymbol? consumer = null)
        {
            if (!_visited.Add(origin))
            {
                return;
            }

            if (origin is IObjectCreationOperation creation)
            {
                ConsumeEnumerable(creation);
                return;
            }

            var call = (IInvocationOperation)origin;
            VisitInvocation(new QueryValue.InvocationTarget(call), consumer);
            if (functions.DeferredMethods.TryGetValue(call, out var references))
            {
                foreach (var reference in references)
                {
                    VisitInvocation(flow.BindMethodGroup(call, reference), consumer);
                }
            }

            flow.ApplyIteratorEvidence(call, state, exceptional);
        }

        private void ConsumeEnumerable(IObjectCreationOperation creation)
        {
            if (evaluator.EnumerationImplementation(creation.Constructor!.ContainingType, _inputType) is not { } implementation
                || !flow.TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
            {
                return;
            }

            var iterator = IsIteratorBody(body.OriginalOperation.Syntax);
            var callback = new Callback([], enumeratesResult: false, returnsResult: !iterator);
            var token = body.OriginalOperation;
            if (flow.AnalyzeFunction(body, method, token, state,
                inputs: new FunctionInputs(receiver: creation, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional, enumerate: iterator)) is not { } effects)
            {
                return;
            }

            state.ReplaceWith(effects);
            foreach (var result in state.GetOrigins(token))
            {
                ConsumeEnumerationResult(result, implementation);
            }

            state.Forget(token);
        }

        private void ConsumeEnumerationResult(IOperation result, IMethodSymbol implementation)
        {
            if (result is IInvocationOperation)
            {
                VisitOperation(result);
            }
            else if (result is IObjectCreationOperation enumerator)
            {
                var type = enumerator.Constructor!.ContainingType;
                if (evaluator.EnumeratorAdvance(type) is { } advance)
                {
                    var current = _readsElements ? QueryValue.EnumeratorCurrent(type, implementation.ReturnType as INamedTypeSymbol) : null;
                    flow.ApplyEnumerationCursor(enumerator, type, advance, current, state, exceptional, _singleAdvance);
                }
            }
        }

        private void VisitInvocation(QueryValue.InvocationTarget call, IMethodSymbol? consumer)
        {
            var source = call.Source;
            if (evaluator.IsBufferedEnumerable(call.Method) && source is not null)
            {
                flow.ApplyBufferedSource(call, source, consumer, state, exceptional);
                return;
            }

            var localCallback = evaluator.IsDeferredCallbackApi(call.Method) && evaluator.ExecutesCallbacksLocally(call, state);
            var tupleSource = flow.CapturesTupleInputs(call, state);
            var chunkSource = evaluator.IsChunk(call.Method) ? source : null;
            var visitInputsImmediately = localCallback || tupleSource;
            if (visitInputsImmediately || chunkSource is not null)
            {
                ProcessInputs(evaluator.InputOrigins(source, state), immediately: true);
            }

            foreach (var argument in evaluator.DeferredSecondarySources(call))
            {
                ProcessInputs(evaluator.Origins(argument, state), visitInputsImmediately);
            }

            if (localCallback)
            {
                flow.ApplyCallbackEffects(call, state, count: null, exceptional);
            }

            if (tupleSource)
            {
                evaluator.CaptureTupleInputs(call, state);
            }

            if (chunkSource is not null)
            {
                CaptureChunk(call, chunkSource);
            }
        }

        private void ProcessInputs(ImmutableHashSet<IOperation> inputs, bool immediately)
        {
            foreach (var input in inputs)
            {
                ProcessInput(input, immediately);
            }
        }

        private void ProcessInput(IOperation origin, bool immediately)
        {
            if (!IsDeferredOrigin(origin))
            {
                return;
            }

            if (immediately)
            {
                VisitOperation(origin);
            }
            else
            {
                _pending.Enqueue(origin);
            }
        }

        private void CaptureChunk(QueryValue.InvocationTarget call, IOperation chunkSource)
        {
            state.Assign(call.Operation, evaluator.InputEvidence(chunkSource, state), [call.Operation]);
            if (evaluator.ExecutesCallbacksLocally(call, state))
            {
                flow.RecordCopiedElements(call.Operation, [chunkSource], state);
            }
        }
    }
}
