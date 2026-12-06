using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed class QueryFlow(ControlFlowGraph graph, QueryValue evaluator, CancellationToken cancellationToken,
    QueryFlow.Functions functions)
{
    internal static QueryEvidence Analyze(ControlFlowGraph graph, QueryValue evaluator, CancellationToken cancellationToken, QueryState? initial = null)
    {
        return new QueryFlow(graph, evaluator, cancellationToken, new Functions())
            .AnalyzeRegion(graph.Root, initial ?? new QueryState(), validateReturnedSequences: true).Returns
            ?? QueryEvidence.Both;
    }

    private (QueryEvidence? Returns, QueryState? Completed, ImmutableHashSet<IOperation> Origins, ImmutableHashSet<object> Storage,
        QueryState? RejectedFilter, QueryState? EscapedException) AnalyzeRegion(
        ControlFlowRegion region, QueryState entry, QueryState? observed = null, bool validateReturnedSequences = false,
        bool returnsReference = false, bool consumeReturnedSequences = false, bool captureExceptions = false)
    {
        entry = entry.Copy();
        entry.UseScope(graph);
        var yieldSlot = new YieldedElements(graph);
        if (region.Kind == ControlFlowRegionKind.Root)
        {
            entry.Forget(yieldSlot);
            foreach (var local in graph.LocalFunctions)
            {
                functions.LocalFunctionOwners[local] = graph;
            }
        }

        var outputs = new Dictionary<int, QueryState>();
        var edges = new Dictionary<ControlFlowBranch, QueryState>();
        var exceptionalInputs = new Dictionary<int, Dictionary<(int, ControlFlowRegion?), QueryState>>();
        var filterFailures = region.Kind == ControlFlowRegionKind.Filter ? new Dictionary<int, QueryState>() : null;
        var escapedExceptions = captureExceptions ? new Dictionary<(int, ControlFlowRegion?), QueryState>() : null;
        var blocks = graph.Blocks.Skip(region.FirstBlockOrdinal).Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1)
            .Where(block => block.IsReachable && ExecutingRegion(block) == region);
        var pending = new Queue<BasicBlock>(blocks);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = pending.Dequeue();
            var exceptionalStates = exceptionalInputs.TryGetValue(block.Ordinal, out var handlerInputs) ? handlerInputs.Values : null;
            var input = GetInput(block, edges, region, entry, exceptionalStates);
            if (input is null)
            {
                continue;
            }

            var cleanup = new List<ControlFlowRegion>();
            var handlers = GetHandlers(block.EnclosingRegion, region, cleanup).ToArray();
            var mayThrow = (filterFailures is not null || captureExceptions) && CanThrow(block, field => CanFailStaticFieldAccess(field, input));
            var canThrowInFilter = filterFailures is not null && mayThrow;
            var canEscape = captureExceptions && mayThrow && !handlers.Any(handler => handler.Region.Kind == ControlFlowRegionKind.Catch
                && evaluator.CatchesAllExceptions(handler.Region.ExceptionType));
            var exceptional = handlers.Length > 0 || canThrowInFilter || canEscape ? input.Copy() : null;
            Process(block, input, exceptional, observed, yieldSlot);

            if (canThrowInFilter)
            {
                filterFailures![block.Ordinal] = exceptional!;
            }

            if (exceptional is not null)
            {
                var origin = (block.Ordinal, (ControlFlowRegion?)null);
                var unhandled = DispatchException(handlers, origin, exceptional);
                if (canEscape && CompleteCleanup(cleanup, unhandled, observed, captureExceptions: true) is { } escaped)
                {
                    escapedExceptions![origin] = escaped;
                }
            }

            if (outputs.TryGetValue(block.Ordinal, out var previous) && previous.SameAs(input))
            {
                continue;
            }

            outputs[block.Ordinal] = input;
            Propagate(block.FallThroughSuccessor, input);
            Propagate(block.ConditionalSuccessor, input);
        }

        var returns = edges.Where(pair => IsValueReturn(pair.Key)).ToArray();
        var yields = outputs.Values.Concat(escapedExceptions?.Values.AsEnumerable() ?? [])
            .Where(state => state.HasValue(yieldSlot)).ToArray();
        var results = returns.Select(pair => pair.Value.Get(pair.Key)).Concat(yields.Select(state => state.Get(yieldSlot))).ToArray();
        QueryEvidence? result = results.Length > 0
            ? results.Aggregate(QueryEvidence.Both, (left, right) => left & right) : null;
        var completed = region.Kind switch
        {
            ControlFlowRegionKind.Root => outputs.TryGetValue(region.LastBlockOrdinal, out var exit) ? exit : null,
            ControlFlowRegionKind.Filter => Merge(edges.Where(pair => pair.Key.Destination is { IsReachable: true } target
                && ExecutingRegion(target) != region).Select(pair => pair.Value)),
            _ => Merge(edges.Where(pair => pair.Key.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling).Select(pair => pair.Value))
        };
        var rejected = filterFailures is null ? null : Merge(filterFailures.Values.Concat(edges.Where(pair =>
            pair.Key.Semantics is ControlFlowBranchSemantics.StructuredExceptionHandling or ControlFlowBranchSemantics.Throw).Select(pair => pair.Value)));
        var origins = returns.SelectMany(pair => pair.Value.GetOrigins(pair.Key))
            .Concat(yields.SelectMany(state => state.GetOrigins(yieldSlot))).ToImmutableHashSet();
        var storage = returnsReference ? returns.SelectMany(pair => pair.Value.StorageTargets(pair.Key)).ToImmutableHashSet() : [];
        return (result, completed, origins, storage, rejected, escapedExceptions is null ? null : Merge(escapedExceptions.Values));

        QueryState DispatchException(IEnumerable<(ControlFlowRegion Region, ControlFlowRegion[] Cleanup)> handlers,
            (int, ControlFlowRegion?) from, QueryState search)
        {
            foreach (var handler in handlers)
            {
                if (handler.Region.Kind == ControlFlowRegionKind.FilterAndHandler)
                {
                    var filter = AnalyzeRegion(handler.Region.NestedRegions[0], search, observed);
                    if (filter.Completed is { } accepted)
                    {
                        QueueHandler(handler.Region.NestedRegions[1].FirstBlockOrdinal, handler.Cleanup, from, accepted);
                    }

                    if (filter.RejectedFilter is { } rejected)
                    {
                        search = Merge([search, rejected])!;
                    }
                }
                else
                {
                    QueueHandler(handler.Region.FirstBlockOrdinal, handler.Cleanup, from, search);
                }
            }

            return search;
        }

        void QueueHandler(int ordinal, ControlFlowRegion[] cleanup, (int, ControlFlowRegion?) from, QueryState state)
        {
            state = CompleteCleanup(cleanup, state, observed) ?? new QueryState();
            if (!exceptionalInputs.TryGetValue(ordinal, out var inputs))
            {
                inputs = [];
                exceptionalInputs.Add(ordinal, inputs);
            }

            if (!inputs.TryGetValue(from, out var previous) || !previous.SameAs(state))
            {
                inputs[from] = state;
                pending.Enqueue(graph.Blocks[ordinal]);
            }
        }

        void Propagate(ControlFlowBranch? branch, QueryState output)
        {
            if (branch is null || !CanTakeBranch(branch))
            {
                return;
            }

            if (IsValueReturn(branch))
            {
                var value = branch.Source.BranchValue!;
                output = output.Copy();
                Assign(output, branch, value);
                if (returnsReference)
                {
                    output.BindStorage(branch, Storage(value));
                }
            }

            if (CompleteCleanup(branch.FinallyRegions, output, observed, onException: DispatchCleanupException) is not { } completedOutput)
            {
                return;
            }

            if ((consumeReturnedSequences || validateReturnedSequences) && IsValueReturn(branch))
            {
                var returnedOrigins = completedOutput.GetOrigins(branch);
                var consumed = consumeReturnedSequences ? completedOutput : completedOutput.Copy();
                ApplyDeferredEffects(returnedOrigins, consumed);
                completedOutput.Assign(branch, evaluator.DeferredElementEvidence(consumed.Get(branch), returnedOrigins, consumed), returnedOrigins);
            }

            edges[branch] = completedOutput;
            if (branch.Destination is { IsReachable: true } next && ExecutingRegion(next) == region)
            {
                pending.Enqueue(next);
            }

            void DispatchCleanupException(ControlFlowRegion failed, QueryState state)
            {
                var cleanup = new List<ControlFlowRegion>();
                var handlers = GetHandlers(failed, region, cleanup).ToArray();
                var origin = (branch.Source.Ordinal, (ControlFlowRegion?)failed);
                var unhandled = DispatchException(handlers, origin, state);
                if (captureExceptions && !handlers.Any(handler => handler.Region.Kind == ControlFlowRegionKind.Catch
                    && evaluator.CatchesAllExceptions(handler.Region.ExceptionType))
                    && CompleteCleanup(cleanup, unhandled, observed, captureExceptions: true) is { } escaped)
                {
                    escapedExceptions![origin] = escaped;
                }
            }
        }
    }

    private QueryState? CompleteCleanup(IEnumerable<ControlFlowRegion> regions, QueryState state, QueryState? observed, bool captureExceptions = false,
        Action<ControlFlowRegion, QueryState>? onException = null)
    {
        foreach (var cleanup in regions)
        {
            var exits = AnalyzeRegion(cleanup, state, observed, captureExceptions: captureExceptions || onException is not null);
            if (exits.EscapedException is { } escaped)
            {
                onException?.Invoke(cleanup, escaped);
            }
            var completed = captureExceptions ? Merge(new[] { exits.Completed, exits.EscapedException }.OfType<QueryState>()) : exits.Completed;
            if (completed is null)
            {
                return null;
            }

            state = completed;
        }

        return state;
    }

    private static bool CanTakeBranch(ControlFlowBranch branch)
    {
        var block = branch.Source;
        return block.ConditionKind == ControlFlowConditionKind.None
            || block.BranchValue?.ConstantValue is not { HasValue: true, Value: bool condition }
            || branch.IsConditionalSuccessor == (condition == (block.ConditionKind == ControlFlowConditionKind.WhenTrue));
    }

    private static bool CanThrow(BasicBlock block, Func<IFieldSymbol, bool>? mayInitialize = null) =>
        block.FallThroughSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
        || block.Operations.Concat(block.BranchValue is { } value ? [value] : []).SelectMany(operation => operation.DescendantsAndSelf())
            .Any(operation => operation is IInvocationOperation or IDynamicInvocationOperation or IDynamicMemberReferenceOperation
                or IDynamicIndexerAccessOperation or IObjectCreationOperation or ITypeParameterObjectCreationOperation
                or ICollectionExpressionOperation { ConstructMethod: not null }
                or IArrayCreationOperation or IPropertyReferenceOperation or IAwaitOperation or IArrayElementReferenceOperation
                or IFieldReferenceOperation { Instance: not null }
                or IConversionOperation { OperatorMethod: not null } or IUnaryOperation { OperatorMethod: not null }
                or IBinaryOperation { OperatorMethod: not null }
                or ICompoundAssignmentOperation { OperatorMethod: not null } or IIncrementOrDecrementOperation { OperatorMethod: not null }
                or IEventAssignmentOperation or IDeconstructionAssignmentOperation or IRecursivePatternOperation { DeconstructSymbol: not null }
                or IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }
                or ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }
                or IInterpolationOperation
                || (operation is IListPatternOperation { LengthSymbol: IPropertySymbol length }
                    && (length.ContainingType.TypeKind == TypeKind.Interface || !length.DeclaringSyntaxReferences.IsEmpty))
                || (operation is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } field } && mayInitialize?.Invoke(field) == true)
                || CanFailDivision(operation) || CanOverflow(operation) || CanFailCast(operation) || UsesDynamicOperator(operation));

    private bool CanFailStaticFieldAccess(IFieldSymbol field, QueryState input)
    {
        var type = evaluator.ResolveBoundNamedType(field.ContainingType);
        return !type.DeclaringSyntaxReferences.IsEmpty && input.Get(new InitializedType(type)) != QueryEvidence.Both
            && TypeInitializer(type.OriginalDefinition).MayThrow;
    }

    private static bool CanFailDivision(IOperation operation) => operation switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder } binary =>
            HasThrowingArithmetic(ArithmeticType(binary.LeftOperand.Type)) && HasThrowingArithmetic(ArithmeticType(binary.RightOperand.Type)),
        ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder } compound =>
            HasThrowingArithmetic(ArithmeticType(compound.Target.Type)) && HasThrowingArithmetic(ArithmeticType(compound.Value.Type)),
        _ => false
    };

    private static bool CanFailCast(IOperation operation)
    {
        if (operation is IConversionOperation dynamicConversion && UsesDynamicConversion(dynamicConversion))
        {
            return true;
        }

        if (operation is not IConversionOperation
            { IsTryCast: false, Conversion.IsImplicit: false, Operand.Type: { } source, Type: { } target } conversion)
        {
            return false;
        }

        if (conversion.Conversion.IsReference)
        {
            return conversion.Operand.ConstantValue is not { HasValue: true, Value: null };
        }

        return (source.IsReferenceType && (target.IsValueType || target.TypeKind == TypeKind.TypeParameter))
            || (source.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && target.IsValueType && target.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T);
    }

    private static bool UsesDynamicConversion(IConversionOperation operation) => operation is
    { IsTryCast: false, Operand.Type.TypeKind: TypeKind.Dynamic, Type: { } target }
        && target.TypeKind != TypeKind.Dynamic && target.SpecialType != SpecialType.System_Object;

    private static bool UsesDynamicOperator(IOperation operation) => operation switch
    {
        IBinaryOperation { OperatorMethod: null } binary => HasDynamicOperand(binary.LeftOperand, binary.RightOperand),
        ICompoundAssignmentOperation { OperatorMethod: null } compound => HasDynamicOperand(compound.Target, compound.Value),
        IUnaryOperation { OperatorMethod: null, Operand.Type.TypeKind: TypeKind.Dynamic } => true,
        IIncrementOrDecrementOperation { OperatorMethod: null, Target.Type.TypeKind: TypeKind.Dynamic } => true,
        _ => false
    };

    private static bool HasDynamicOperand(IOperation left, IOperation right) =>
        left.Type?.TypeKind == TypeKind.Dynamic || right.Type?.TypeKind == TypeKind.Dynamic;

    private static bool CanOverflow(IOperation operation)
    {
        var type = ArithmeticType(operation.Type);
        if (operation is IConversionOperation { ConstantValue.HasValue: false, Conversion.IsImplicit: false } decimalConversion
            && CanOverflowDecimalConversion(ArithmeticType(decimalConversion.Operand.Type), type))
        {
            return true;
        }

        if (type?.SpecialType == SpecialType.System_Decimal && operation is not IConversionOperation)
        {
            return operation switch
            {
                IBinaryOperation { OperatorMethod: null, ConstantValue.HasValue: false } binary =>
                    CanOverflowDecimalArithmetic(binary.OperatorKind, binary.LeftOperand, binary.RightOperand),
                ICompoundAssignmentOperation { OperatorMethod: null } compound =>
                    CanOverflowDecimalArithmetic(compound.OperatorKind, compound.Target, compound.Value),
                IIncrementOrDecrementOperation { OperatorMethod: null } => true,
                _ => false
            };
        }

        if (!HasThrowingArithmetic(type))
        {
            return false;
        }

        return operation is IConversionOperation { IsChecked: true, Conversion.IsImplicit: false }
                conversion && (conversion.Conversion.IsNumeric || type?.TypeKind is TypeKind.Enum or TypeKind.Dynamic
                    || ArithmeticType(conversion.Operand.Type)?.TypeKind is TypeKind.Enum or TypeKind.Dynamic)
            || operation is IUnaryOperation { IsChecked: true, OperatorKind: UnaryOperatorKind.Minus }
                or ICompoundAssignmentOperation { IsChecked: true } or IIncrementOrDecrementOperation { IsChecked: true }
                or IBinaryOperation { IsChecked: true, OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply };
    }

    private static bool CanOverflowDecimalArithmetic(BinaryOperatorKind kind, IOperation left, IOperation right)
    {
        if (left.ConstantValue is { HasValue: true, Value: null } || right.ConstantValue is { HasValue: true, Value: null })
        {
            return false;
        }

        var first = left.ConstantValue.Value as decimal?;
        var second = right.ConstantValue.Value as decimal?;
        return kind switch
        {
            BinaryOperatorKind.Add or BinaryOperatorKind.Subtract => first != 0m && second != 0m,
            BinaryOperatorKind.Multiply => first is not (>= -1m and <= 1m) && second is not (>= -1m and <= 1m),
            _ => false
        };
    }

    private static bool CanOverflowDecimalConversion(ITypeSymbol? source, ITypeSymbol? target) =>
        (source?.SpecialType == SpecialType.System_Decimal && target?.SpecialType != SpecialType.System_Decimal && HasThrowingArithmetic(target))
        || (target?.SpecialType == SpecialType.System_Decimal && source?.SpecialType is SpecialType.System_Single or SpecialType.System_Double);

    private static ITypeSymbol? ArithmeticType(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    private static bool HasThrowingArithmetic(ITypeSymbol? type) => type?.TypeKind is TypeKind.Dynamic or TypeKind.Enum
        || type?.SpecialType is SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16
            or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64
            or SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Decimal;

    private static IEnumerable<(ControlFlowRegion Region, ControlFlowRegion[] Cleanup)> GetHandlers(ControlFlowRegion start,
        ControlFlowRegion limit, List<ControlFlowRegion> finalizers)
    {
        for (var current = start; current != limit && current.EnclosingRegion is { } parent; current = parent)
        {
            if (current.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                finalizers.Add(parent.NestedRegions[1]);
            }
            else if (current.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndCatch)
            {
                foreach (var handler in parent.NestedRegions.Skip(1))
                {
                    yield return (handler, finalizers.ToArray());
                }
            }
        }
    }

    private static bool IsValueReturn(ControlFlowBranch branch) =>
        branch.Semantics == ControlFlowBranchSemantics.Return && branch.Source.BranchValue is not null;

    private static ControlFlowRegion ExecutingRegion(BasicBlock block)
    {
        var region = block.EnclosingRegion;
        while (region.Kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.Finally or ControlFlowRegionKind.Filter)
            && region.EnclosingRegion is { } parent)
        {
            region = parent;
        }

        return region;
    }

    private static QueryState? GetInput(BasicBlock block, Dictionary<ControlFlowBranch, QueryState> edges,
        ControlFlowRegion region, QueryState entry, IEnumerable<QueryState>? exceptional)
    {
        var ordinary = block.Predecessors.Where(edges.ContainsKey).Select(branch => edges[branch]);
        if (block.Ordinal == region.FirstBlockOrdinal)
        {
            ordinary = ordinary.Prepend(entry);
        }

        return Merge(ordinary.Concat(exceptional ?? []));
    }

    private static QueryState? Merge(IEnumerable<QueryState> states)
    {
        QueryState? input = null;
        foreach (var state in states)
        {
            if (input is null)
            {
                input = state.Copy();
            }
            else
            {
                input.Intersect(state);
            }
        }

        return input;
    }

    private void Process(BasicBlock block, QueryState state, QueryState? exceptional, QueryState? observed, YieldedElements yieldSlot)
    {
        foreach (var operation in block.Operations)
        {
            ApplyEffects(operation, state, exceptional, observed);
            if (operation is IReturnOperation { Kind: OperationKind.YieldReturn, ReturnedValue: { } yielded })
            {
                var origins = evaluator.HasReferenceElements ? evaluator.ElementCollectionOrigins(yielded, state) : [];
                state.RecordYield(yieldSlot, evaluator.Evaluate(yielded, state), origins);
            }
        }

        if (block.BranchValue is { } value)
        {
            ApplyEffects(value, state, exceptional, observed);
        }
    }

    private void ApplyEffects(IOperation operation, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (operation is IFlowAnonymousFunctionOperation anonymous)
        {
            functions.AnonymousOwners[anonymous] = graph;
            return;
        }

        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        var comparerCollection = operation is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)
            ? expression : null;
        if (comparerCollection is not null)
        {
            state.Assign(new EmptyCollection(comparerCollection), QueryEvidence.Both, []);
            state.RecordCopiedElements(comparerCollection, []);
        }

        var construction = operation is ICollectionExpressionOperation { ConstructMethod.MethodKind: MethodKind.Constructor } expressionConstruction
            ? expressionConstruction : null;
        if (construction?.ConstructMethod is { } expressionConstructor)
        {
            ApplyTypeInitializer(expressionConstructor.ContainingType, state, exceptional);
            if (evaluator.SourceHelper(expressionConstructor) is { } method)
            {
                state.ForgetMemberValues(construction);
                state.ReplaceWith(AnalyzeSourceHelper(method, construction, state, bindArguments: false, receiver: construction,
                    exceptional: exceptional, constructedMethod: expressionConstructor));
            }
        }

        if (operation is IObjectCreationOperation dictionary && evaluator.IsDictionary(dictionary.Type))
        {
            state.Assign(new DictionaryValues(dictionary), QueryEvidence.None, []);
        }

        var receiver = operation switch
        {
            IInvocationOperation { Arguments.Length: > 0 } call => call.Instance,
            IPropertyReferenceOperation property => property.Instance,
            IEventReferenceOperation eventReference => eventReference.Instance,
            IDynamicMemberReferenceOperation member => member.Instance,
            IDynamicIndexerAccessOperation indexer => indexer.Operation,
            IFieldReferenceOperation { Type.IsReferenceType: true } field => field.Instance,
            IBinaryOperation { OperatorMethod: not null } binary => binary.LeftOperand,
            IBinaryOperation binary when UsesDynamicOperator(binary) => binary.LeftOperand,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } concatenation => concatenation.LeftOperand,
            ICompoundAssignmentOperation { OperatorMethod: not null } compound => compound.Target,
            ICompoundAssignmentOperation compound when UsesDynamicOperator(compound) => compound.Target,
            IImplicitIndexerReferenceOperation indexer => indexer.Instance,
            IArrayElementReferenceOperation element => element.ArrayReference,
            _ => null
        };
        foreach (var child in operation.ChildOperations)
        {
            if (operation is IIsPatternOperation && child is IPatternOperation)
            {
                continue;
            }

            ApplyEffects(child, state, exceptional, observed);
            if (child == receiver || operation is ITupleOperation
                || (operation is IArrayInitializerOperation or ICollectionExpressionOperation
                    && (evaluator.IsTaskExpression(child) || child.Type?.IsReferenceType == true)))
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

        var (initializedType, staticFieldAccess) = operation switch
        {
            IObjectCreationOperation { Constructor: { } constructor } => (constructor.ContainingType, false),
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } constructor } => (constructor.ContainingType, false),
            IInvocationOperation { TargetMethod: { IsStatic: true, MethodKind: not MethodKind.LocalFunction } method } => (method.ContainingType, false),
            IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } field } when ReadsMember(operation) => (field.ContainingType, true),
            IPropertyReferenceOperation { Property: { IsStatic: true } property } when ReadsMember(operation)
                => (property.ContainingType, evaluator.IsAutoProperty(property)),
            IEventAssignmentOperation { EventReference: IEventReferenceOperation { Event: { IsStatic: true } item } } => (item.ContainingType, false),
            _ => (null, false)
        };
        if (initializedType is not null)
        {
            ApplyTypeInitializer(initializedType, state, exceptional, staticFieldAccess);
        }

        switch (operation)
        {
            case IFlowCaptureOperation capture:
                CopyTupleValues(capture.Id, capture.Value.Type, capture.Value, state, state);
                Assign(state, capture.Id, capture.Value);
                BindStorage(state, capture.Id, capture.Value);
                break;
            case IArgumentOperation argument:
                evaluator.CaptureEvaluation(argument, state);
                if (argument.Parameter is { RefKind: RefKind.None, Type: { } type } && UsesValueMemberStorage(type))
                {
                    CopyValueMembers([argument], argument.Value, state, state, type);
                }

                break;
            case IArrayElementReferenceOperation slice when evaluator.IsArraySlice(slice):
                RecordCopiedElements(slice, [slice.ArrayReference], state);
                break;
            case IArrayElementReferenceOperation element:
                StoreElement(element, element.ArrayReference, state);
                break;
            case IPropertyReferenceOperation { Instance: { } instance } property when IsRefCollectionElement(property.Property):
                StoreElement(property, instance, state);
                break;
            case IPropertyReferenceOperation { Instance: { } owner } property when evaluator.IsKeyProjection(property.Property):
                evaluator.CaptureKeyProjection(property, owner, state);
                break;
            case IFieldReferenceOperation { Instance: { } tuple } field when field.Field.ContainingType.IsTupleType:
                var index = QueryValue.TupleElementIndex(field.Field);
                if (index >= 0 && TryTupleElement(tuple, index, state, out var tupleEvidence, out var tupleOrigins))
                {
                    state.Assign(field, tupleEvidence, tupleOrigins);
                }

                break;
            case IFieldReferenceOperation { Field.Type.IsReferenceType: true } field:
                ReadMember(field, field.Field, field.Instance, state);
                break;
            case IEventReferenceOperation reference when ReadsMember(reference) && FieldLikeEvent(reference, state) is { } fieldLike:
                ReadMember(reference, fieldLike, reference.Instance, state);
                break;
            case IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol property } indexer when IsRefCollectionElement(property):
                StoreElement(indexer, indexer.Instance, state);
                break;
            case IImplicitIndexerReferenceOperation { IndexerSymbol: IMethodSymbol method } slice when evaluator.IsListSlice(method):
                RecordCopiedElements(slice, [slice.Instance], state);
                break;
            case ISimpleAssignmentOperation { IsRef: true } assignment when Storage(assignment.Target) is { } storage:
                BindStorage(state, storage, assignment.Value);
                break;
            case ISimpleAssignmentOperation { Parent: IAnonymousObjectCreationOperation instance, Target: IPropertyReferenceOperation property } initializer:
                Assign(state, new ObjectMember(instance, property.Property.OriginalDefinition), initializer.Value);
                break;
            case ISimpleAssignmentOperation assignment:
                AssignTarget(assignment.Target, assignment.Value, state, state, exceptional);
                break;
            case IDeconstructionAssignmentOperation deconstruction:
                ApplyDeconstruction(deconstruction, state, exceptional);
                break;
            case IIsPatternOperation match:
                BindPattern(match.Pattern, match.Value, state, exceptional, observed);
                break;
            case ICompoundAssignmentOperation
            { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract, OperatorMethod: null, Type.TypeKind: TypeKind.Delegate } combined
                when Storage(combined.Target) is { } destination:
                RecordDelegateCombination(combined, combined.Target, combined.Value, combined.OperatorKind, state);
                state.AssignStorage(destination, QueryEvidence.None, ImmutableHashSet.Create<IOperation>(combined));
                break;
            case IBinaryOperation
            { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract, OperatorMethod: null, Type.TypeKind: TypeKind.Delegate } combined:
                RecordDelegateCombination(combined, combined.LeftOperand, combined.RightOperand, combined.OperatorKind, state);
                break;
            case IMethodReferenceOperation reference:
                CaptureMethodReceiver(reference, state, exceptional, observed);
                break;
            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } localCall:
                state.Forget(localCall);
                state.ReplaceWith(AnalyzeLocalFunction(localCall.TargetMethod, localCall, state, exceptional: exceptional));
                break;
            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke } delegateCall:
                state.Forget(delegateCall);
                ApplyDelegate(delegateCall, state, exceptional);
                break;
            case IInvocationOperation
            {
                IsImplicit: true, Syntax: WithExpressionSyntax, Instance: { } source,
                TargetMethod: { Name: "<Clone>$", ContainingType.IsRecord: true } clone
            } copy:
                ApplyRecordCopy(copy, clone, source, state, exceptional);
                break;
            case IInvocationOperation { Instance: { } resource } disposal when evaluator.IsDisposal(disposal.TargetMethod):
                ApplyDisposal(disposal, resource, state, exceptional);
                break;
            case IInvocationOperation helperCall when evaluator.SourceHelper(helperCall.TargetMethod, dispatchResolved: !helperCall.IsVirtual) is { } helper:
                state.Forget(helperCall);
                state.ReplaceWith(AnalyzeSourceHelper(helper, helperCall, state, exceptional: exceptional) ?? UnknownCallEffects(helperCall, state));
                break;
            case IDynamicInvocationOperation dynamicCall:
                ApplyDynamicInvocation(dynamicCall, state);
                break;
            case IInvocationOperation invocation:
                if (invocation is { IsVirtual: true, Instance: { } instanceReceiver }
                    && ApplyVirtualCall(invocation, instanceReceiver, state, exceptional))
                {
                    break;
                }

                var target = new QueryValue.InvocationTarget(invocation);
                ApplyCollectionMutation(target, state);
                ForgetReferenceArguments(invocation.Arguments, state);
                ApplyInvocationEffects(target, state, exceptional);
                BindCollectionReference(target, state);
                break;
            case ITypeParameterObjectCreationOperation { Type: { } parameter } creation
                when evaluator.ResolveTypeParameter(parameter) is INamedTypeSymbol constructedType:
                state.ReplaceWith(AnalyzeDefaultConstruction(constructedType, creation, state.Copy(), exceptional) ?? UnknownCallEffects(creation, state));
                break;
            case IObjectCreationOperation creation:
                if (evaluator.SourceHelper(creation.Constructor) is { } constructor)
                {
                    state.ReplaceWith(AnalyzeSourceHelper(constructor, creation, state, receiver: creation, exceptional: exceptional)
                        ?? UnknownCallEffects(creation, state));
                }
                else
                {
                    ForgetReferenceArguments(creation.Arguments, state);
                }

                var collectionSource = evaluator.CollectionConstructorSource(creation);
                RecordCollectionState(creation, collectionSource, state);
                if (collectionSource is not null)
                {
                    if (creation.Constructor is { } materializer && evaluator.UsesCollectionConstructorFastPath(creation))
                    {
                        ApplyCollectionFastPath(materializer, collectionSource, state, exceptional, readsElements: true, atMostOne: false);
                    }
                    else
                    {
                        ApplyDeferredEffects(collectionSource, state, exceptional);
                    }

                    ApplyConstructorComparers(creation, collectionSource, state, exceptional);
                    RecordCopiedElements(creation, [collectionSource], state);
                }

                if (evaluator.IsLazyType(creation.Type))
                {
                    var factories = evaluator.LazyFactory(creation) is { } factory ? evaluator.CallableOrigins(factory, state) : [];
                    state.Assign(new LazyFactory(creation), QueryEvidence.Both, factories);
                    state.Forget(new LazyValue(creation));
                    state.Forget(new LazyInitialized(creation));
                }

                if (evaluator.IsDictionary(creation.Type))
                {
                    var sources = collectionSource is null ? [] : evaluator.InputOrigins(collectionSource, state);
                    var evidence = collectionSource is null ? QueryEvidence.Mapped : evaluator.KeyEvidence(sources, state);
                    state.Assign(new KeyedCollectionKeys(creation), evidence, evaluator.KeyOrigins(sources, state).ToImmutableHashSet());
                    var values = new DictionaryValues(creation);
                    if (!sources.IsEmpty)
                    {
                        state.Assign(values, QueryEvidence.None, state.GetOrigins(values).Union(StoredDictionaryValues(sources, state)));
                    }
                }

                break;
            case IAwaitOperation awaited:
                ApplyAwait(awaited, state, exceptional);
                break;
            case IPropertyReferenceOperation { Instance: { } task } property when evaluator.IsTaskResult(property.Property):
                CompleteTasks(task, state, exceptional);
                break;
            case IPropertyReferenceOperation { Instance: { } lazy } property when evaluator.IsLazyValue(property.Property):
                ApplyLazyValue(property, lazy, state, exceptional);
                break;
            case IPropertyReferenceOperation property when property.Property.ReturnsByRef || ReadsMember(property):
                ApplyDictionaryIndexerComparers(property, state, exceptional);
                if (property.Property.ContainingType.IsAnonymousType
                    || (!ApplyAccessor(property, property.Property.GetMethod, property.Instance, state, exceptional: exceptional)
                        && property.Property.Type.IsReferenceType))
                {
                    ReadMember(property, property.Property, property.Instance, state);
                }

                break;
            case IDynamicMemberReferenceOperation { Instance: { } owner } member
                when ReadsMember(member) && (member.Parent is not IDynamicInvocationOperation invoke || invoke.Operation != member):
                ApplyDynamicMemberRead(member, owner, state, exceptional);
                break;
            case IEventAssignmentOperation { EventReference: IEventReferenceOperation eventReference } eventAssignment:
                var accessor = eventAssignment.Adds ? eventReference.Event.AddMethod : eventReference.Event.RemoveMethod;
                if (!ApplyAccessor(eventAssignment, accessor, eventReference.Instance, state, eventAssignment.HandlerValue, exceptional)
                    && FieldLikeEvent(eventReference, state) is { } eventField)
                {
                    var slots = MemberSlots(eventField, eventReference.Instance, state);
                    var previous = slots.SelectMany(slot => state.GetOrigins(slot)).ToImmutableHashSet();
                    var handler = evaluator.CallableOrigins(eventAssignment.HandlerValue, state);
                    state.RecordDelegateCombination(eventAssignment, previous, handler, removes: !eventAssignment.Adds);
                    foreach (var slot in slots)
                    {
                        state.Assign(slot, QueryEvidence.None, slots.Length == 1 ? ImmutableHashSet.Create<IOperation>(eventAssignment)
                            : state.GetOrigins(slot).Add(eventAssignment));
                    }
                }

                break;
            case IConversionOperation { OperatorMethod: { } conversionOperator } conversion when !evaluator.IsStorageViewConversion(conversion):
                ApplyOperator(conversion, conversionOperator, state, [conversion.Operand], exceptional);
                break;
            case IConversionOperation conversion when UsesDynamicConversion(conversion) && !evaluator.IsStandardDynamicConversion(conversion, state):
                InvalidateDynamicInput(conversion.Operand, state);
                break;
            case IUnaryOperation { OperatorMethod: { } unaryOperator } unary:
                ApplyOperator(unary, unaryOperator, state, [unary.Operand], exceptional);
                break;
            case IUnaryOperation unary when UsesDynamicOperator(unary):
                InvalidateDynamicInput(unary.Operand, state);
                break;
            case IBinaryOperation { OperatorMethod: { } binaryOperator } binary:
                ApplyOperator(binary, binaryOperator, state, [binary.LeftOperand, binary.RightOperand], exceptional);
                break;
            case IBinaryOperation binary when UsesDynamicOperator(binary):
                InvalidateDynamicInput(binary.LeftOperand, state);
                InvalidateDynamicInput(binary.RightOperand, state);
                break;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } concatenation:
                ApplyStringConversion(concatenation, concatenation.LeftOperand, state, exceptional);
                ApplyStringConversion(concatenation, concatenation.RightOperand, state, exceptional);
                break;
            case ICompoundAssignmentOperation { OperatorMethod: { } compoundOperator } compound:
                ApplyOperator(compound, compoundOperator, state, [compound.Target, compound.Value], exceptional);
                AssignTarget(compound.Target, compound, state, state, exceptional);
                break;
            case ICompoundAssignmentOperation compound when UsesDynamicOperator(compound):
                InvalidateDynamicInput(compound.Target, state);
                InvalidateDynamicInput(compound.Value, state);
                AssignTarget(compound.Target, compound, state, state, exceptional);
                break;
            case ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } append:
                ApplyStringConversion(append, append.Value, state, exceptional);
                AssignTarget(append.Target, append, state, state, exceptional);
                break;
            case IInterpolationOperation interpolation when evaluator.FormatsInterpolation(interpolation):
                ApplyStringConversion(interpolation, interpolation.Expression, state, exceptional, formatting: true);
                break;
            case IIncrementOrDecrementOperation { OperatorMethod: { } incrementOperator } increment:
                ApplyOperator(increment, incrementOperator, state, [increment.Target], exceptional);
                var previousEvidence = evaluator.InputEvidence(increment.Target, state);
                var previousOrigins = evaluator.InputOrigins(increment.Target, state);
                AssignTarget(increment.Target, increment, state, state, exceptional);
                if (increment.IsPostfix)
                {
                    state.StoreSourceResult(increment, previousEvidence, previousOrigins);
                }

                break;
            case IIncrementOrDecrementOperation increment when UsesDynamicOperator(increment):
                InvalidateDynamicInput(increment.Target, state);
                AssignTarget(increment.Target, increment, state, state, exceptional);
                break;
            case ISpreadOperation spread:
                ApplyDeferredEffects(spread.Operand, state, exceptional);
                break;
            case ITupleOperation literal:
                for (var componentIndex = 0; componentIndex < literal.Elements.Length; componentIndex++)
                {
                    var component = literal.Elements[componentIndex];
                    Assign(state, ((IOperation)literal, componentIndex), component);
                    if (literal.Type is INamedTypeSymbol { IsTupleType: true } tupleType && componentIndex < tupleType.TupleElements.Length)
                    {
                        var slot = new ObjectMember(literal, TupleMember(tupleType.TupleElements[componentIndex]));
                        Assign(state, slot, component);
                        if (UsesValueMemberStorage(component.Type))
                        {
                            CopyValueMembers([slot], component, state, state, component.Type);
                        }
                    }
                }

                break;
            case IArrayCreationOperation or ICollectionExpressionOperation:
                if (operation is ICollectionExpressionOperation collectionExpression)
                {
                    RecordCopiedElements(collectionExpression, collectionExpression.Elements.OfType<ISpreadOperation>().Select(spread => spread.Operand),
                        state, collectionExpression.Elements.Where(element => element is not ISpreadOperation));
                    ApplyCollectionBuilder(collectionExpression, state, exceptional);
                }
                else if (operation is IArrayCreationOperation { Initializer: { } initializer })
                {
                    RecordCopiedElements(operation, [], state, ArrayElements(initializer));
                }

                var members = TaskMembers(operation, state);
                if (!members.IsEmpty)
                {
                    state.RecordTaskGroup(operation, members);
                }

                break;
            default:
                var changed = operation switch
                {
                    ICompoundAssignmentOperation compound => compound.Target,
                    IIncrementOrDecrementOperation increment => increment.Target,
                    _ => null
                };
                if (changed is IPropertyReferenceOperation changedProperty
                    && ApplyAccessor(changedProperty, changedProperty.Property.SetMethod, changedProperty.Instance, state, operation, exceptional))
                {
                    break;
                }

                if (Storage(changed) is { } changedStorage)
                {
                    state.ForgetStorage(changedStorage);
                }
                else
                {
                    InvalidateUntrackedWrite(changed, state);
                }

                break;
        }

        exceptional?.Intersect(state);
        observed?.Intersect(state);
    }

    private void Assign(QueryState state, object storage, IOperation value) =>
        state.Assign(storage, evaluator.Evaluate(value, state), evaluator.Origins(value, state));

    private ObjectMember[] MemberSlots(ISymbol member, IOperation? owner, QueryState state)
    {
        if (member is IFieldSymbol { ContainingType.IsTupleType: true } tupleField)
        {
            member = TupleMember(tupleField);
        }

        if (owner is null)
        {
            return member.IsStatic ? [new ObjectMember(null, evaluator.ResolveStaticMember(member))] : [];
        }

        return [.. MemberOwners(owner, state).Select(origin => new ObjectMember(origin, member.OriginalDefinition))];
    }

    private IEnumerable<object> MemberOwners(IOperation owner, QueryState state)
    {
        if (UsesValueMemberStorage(owner.Type) && StorageLocations(owner, state) is { Count: > 0 } locations)
        {
            return locations;
        }

        return evaluator.InputOrigins(owner, state);
    }

    private static bool UsesValueMemberStorage(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None };

    private static IFieldSymbol TupleMember(IFieldSymbol field) => (field.CorrespondingTupleField ?? field).OriginalDefinition;

    private bool TryTupleElement(IOperation tuple, int index, QueryState state, out QueryEvidence evidence, out ImmutableHashSet<IOperation> origins)
    {
        var tupleType = tuple is IArgumentOperation argument ? argument.Value.Type : tuple.Type;
        if (tupleType is INamedTypeSymbol { IsTupleType: true } type && index < type.TupleElements.Length)
        {
            var member = TupleMember(type.TupleElements[index]);
            ObjectMember[] slots = tuple is IArgumentOperation ? [new ObjectMember(tuple, member)]
                : [.. StorageLocations(tuple, state).Select(location => new ObjectMember(location, member))];
            if (slots.Any(slot => state.HasValue(slot)))
            {
                evidence = slots.Aggregate(QueryEvidence.Both, (known, slot) => known & state.Get(slot));
                origins = slots.SelectMany(slot => state.GetOrigins(slot)).ToImmutableHashSet();
                return true;
            }
        }

        return evaluator.TryTupleElement(tuple, index, state, out evidence, out origins);
    }

    private void ReadMember(IOperation reference, ISymbol member, IOperation? owner, QueryState state)
    {
        var slots = MemberSlots(member, owner, state);
        if (slots.Any(slot => state.HasValue(slot)))
        {
            var evidence = slots.Aggregate(QueryEvidence.Both, (known, slot) => known & state.Get(slot));
            var origins = slots.SelectMany(slot => state.GetOrigins(slot)).ToImmutableHashSet();
            state.StoreSourceResult(reference, evidence, origins);
        }
        else
        {
            state.ForgetSourceResult(reference);
        }
    }

    private void AssignMember(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        var (member, owner) = target switch
        {
            IFieldReferenceOperation field
                when field.Field.ContainingType.IsTupleType || field.Field.Type.IsReferenceType || UsesValueMemberStorage(field.Field.Type)
                => ((ISymbol?)field.Field, field.Instance),
            IPropertyReferenceOperation property when (property.Property.Type.IsReferenceType || UsesValueMemberStorage(property.Property.Type))
                && evaluator.IsAutoProperty(property.Property)
                => (property.Property, property.Instance),
            IEventReferenceOperation reference when FieldLikeEvent(reference, input) is { } fieldLike
                => (fieldLike, reference.Instance),
            _ => (null, null)
        };
        if (member is null)
        {
            return;
        }

        var slots = MemberSlots(member, owner, input);
        if (UsesValueMemberStorage(target.Type))
        {
            CopyValueMembers([.. slots.Cast<object>()], value, state, input, target.Type);
            return;
        }

        var evidence = evaluator.Evaluate(value, input);
        var origins = value is null ? [] : evaluator.Origins(value, input);
        if (slots.Length == 1)
        {
            state.Assign(slots[0], evidence, origins);
            return;
        }

        foreach (var slot in slots)
        {
            state.Assign(slot, state.Get(slot) & evidence, state.GetOrigins(slot).Union(origins));
        }
    }

    private void CopyValueMembers(IReadOnlyCollection<object> locations, IOperation? value, QueryState state, QueryState input, ITypeSymbol? type)
    {
        if (locations.Count == 0)
        {
            return;
        }

        var sources = value is null ? [] : MemberOwners(value, input).ToArray();
        var original = locations.Count > 1 && ReferenceEquals(state, input) ? input.Copy() : input;
        var components = type is INamedTypeSymbol { IsTupleType: true } tuple && value is not null
            ? tuple.TupleElements.Select((field, index) => TryTupleElement(value, index, input, out var evidence, out var origins)
                ? (Member: TupleMember(field), Evidence: evidence, Origins: origins)
                : (Member: TupleMember(field), Evidence: QueryEvidence.None, Origins: ImmutableHashSet<IOperation>.Empty)).ToArray() : [];
        foreach (var location in locations)
        {
            state.CopyMemberValues(sources, location, original, replaces: locations.Count == 1);
            foreach (var component in components)
            {
                var slot = new ObjectMember(location, component.Member);
                if (locations.Count == 1)
                {
                    state.Assign(slot, component.Evidence, component.Origins);
                }
                else
                {
                    state.Assign(slot, state.Get(slot) & component.Evidence, state.GetOrigins(slot).Union(component.Origins));
                }
            }
        }
    }

    private static ILocalSymbol? PatternLocal(IPatternOperation pattern) => pattern switch
    {
        IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
        IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
        IListPatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
        _ => null
    };

    private void BindPattern(IPatternOperation pattern, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (PatternLocal(pattern) is { } local)
        {
            Assign(state, local, value);
        }

        switch (pattern)
        {
            case IListPatternOperation list:
                BindListPattern(list, value, state, exceptional, observed);
                break;
            case IRecursivePatternOperation recursive:
                BindRecursivePattern(recursive, value, state, exceptional, observed);
                break;
            case IBinaryPatternOperation binary:
                BindPattern(binary.LeftPattern, value, state, exceptional, observed);
                BindPattern(binary.RightPattern, value, state, exceptional, observed);
                break;
            case INegatedPatternOperation negated:
                BindPattern(negated.Pattern, value, state, exceptional, observed);
                break;
        }
    }

    private void BindListPattern(IListPatternOperation list, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        var origins = evaluator.InputOrigins(value, state);
        if ((!origins.IsEmpty && origins.All(origin => origin.ConstantValue is { HasValue: true, Value: null }))
            || (list.Patterns.Length == 1 && list.Patterns[0] is ISlicePatternOperation { Pattern: null }))
        {
            return;
        }

        var length = ApplyListPatternMember(list.LengthSymbol, value, state, exceptional);
        var required = list.Patterns.Count(item => item is not ISlicePatternOperation);
        var hasSlice = required != list.Patterns.Length;
        if (length is { Origins.IsEmpty: false } known && known.Origins.All(origin => origin.ConstantValue is { HasValue: true, Value: int count }
            && (hasSlice ? count < required : count != required)))
        {
            return;
        }

        var evidence = evaluator.InputEvidence(value, state);
        var elements = evaluator.CollectionElementSources(origins, state).ToImmutableHashSet();
        foreach (var item in list.Patterns)
        {
            if (item is ISlicePatternOperation slice)
            {
                if (slice.Pattern is not { } slicePattern)
                {
                    continue;
                }

                if (ApplyListPatternMember(slice.SliceSymbol, value, state, exceptional) is { } accessed)
                {
                    state.StoreSourceResult(slice, accessed.Evidence, accessed.Origins);
                }
                else
                {
                    var sliceOrigins = origins;
                    if (list.InputType is IArrayTypeSymbol || slice.SliceSymbol is IMethodSymbol method && evaluator.IsListSlice(method))
                    {
                        RecordCopiedElements(slice, [value], state);
                        sliceOrigins = ImmutableHashSet.Create<IOperation>(slice);
                    }

                    state.StoreSourceResult(slice, evidence, sliceOrigins);
                }

                BindPattern(slicePattern, slice, state, exceptional, observed);
            }
            else if (item is not IDiscardPatternOperation)
            {
                var accessed = ApplyListPatternMember(list.IndexerSymbol, value, state, exceptional);
                if (accessed is { Origins.IsEmpty: false } knownItem && item is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var expected } }
                    && knownItem.Origins.All(origin => origin.ConstantValue is { HasValue: true, Value: var actual } && !Equals(actual, expected)))
                {
                    return;
                }

                state.StoreSourceResult(item, accessed?.Evidence ?? evidence & QueryEvidence.Mapped, accessed?.Origins ?? elements);
                BindPattern(item, item, state, exceptional, observed);
            }
        }
    }

    private QueryValue.CallbackArgument? ApplyListPatternMember(ISymbol? member, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        var implementation = member is IPropertySymbol property ? property.GetMethod : member as IMethodSymbol;
        if (implementation is { } candidate && evaluator.ExactReceiverType(receiver, state) is { } actual)
        {
            implementation = QueryValue.VirtualImplementation(actual, candidate) ?? candidate;
        }

        if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not { } method || SourceHelperGraph(method) is not { } body)
        {
            return null;
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (AnalyzeFunction(body, method, token, state, bindArguments: false, callback: callback, receiver: receiver,
            constructedMethod: implementation, exceptional: exceptional) is not { } result)
        {
            return null;
        }

        var value = new QueryValue.CallbackArgument(result.Get(token), result.GetOrigins(token));
        result.Forget(token);
        state.ReplaceWith(result);
        return value;
    }

    private void BindRecursivePattern(IRecursivePatternOperation pattern, IOperation value, QueryState state,
        QueryState? exceptional, QueryState? observed)
    {
        var outputs = pattern.DeconstructSymbol is IMethodSymbol method ? AnalyzeDeconstruct(method, pattern, value, state, exceptional) : [];
        for (var index = 0; index < pattern.DeconstructionSubpatterns.Length; index++)
        {
            var subpattern = pattern.DeconstructionSubpatterns[index];
            if (index < outputs.Length)
            {
                state.StoreSourceResult(subpattern, outputs[index].Evidence, outputs[index].Origins);
            }
            else if (pattern.DeconstructSymbol is null && TryTupleElement(value, index, state, out var evidence, out var origins))
            {
                state.StoreSourceResult(subpattern, evidence, origins);
            }
            else
            {
                state.ForgetSourceResult(subpattern);
            }

            BindPattern(subpattern, subpattern, state, exceptional, observed);
        }

        foreach (var property in pattern.PropertySubpatterns)
        {
            var instance = property.Member;
            while (instance is IMemberReferenceOperation { Instance: { } receiver })
            {
                instance = receiver;
            }

            if (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput })
            {
                state.StoreSourceResult(instance, evaluator.InputEvidence(value, state), evaluator.InputOrigins(value, state));
            }

            ApplyEffects(property.Member, state, exceptional, observed);
            BindPattern(property.Pattern, property.Member, state, exceptional, observed);
        }
    }

    private void RecordDelegateCombination(IOperation combined, IOperation first, IOperation second, BinaryOperatorKind operation, QueryState state) =>
        state.RecordDelegateCombination(combined, evaluator.CallableOrigins(first, state), evaluator.CallableOrigins(second, state),
            operation == BinaryOperatorKind.Subtract);

    private void CaptureMethodReceiver(IMethodReferenceOperation reference, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (reference.Instance is { } receiver)
        {
            Assign(state, reference, receiver);
        }
        else if (reference.Method.IsExtensionMethod)
        {
            if (!functions.ReducedReceivers.TryGetValue(reference, out var bound))
            {
                bound = evaluator.ReducedMethodReceiver(reference, cancellationToken);
                functions.ReducedReceivers.Add(reference, bound);
            }

            if (bound is not null)
            {
                ApplyEffects(bound, state, exceptional, observed);
                Assign(state, reference, bound);
            }
        }
    }

    private void StoreElement(IOperation element, IOperation collection, QueryState state) =>
        state.StoreElement(element, evaluator.Evaluate(element, state), evaluator.Origins(collection, state));

    private void CompleteTasks(IOperation operation, QueryState state, QueryState? exceptional) =>
        CompleteTasks([.. evaluator.AwaitableOrigins(operation, state)], state, evaluator.MaySuppressTaskExceptions(operation, state), exceptional);

    private void ApplyAwait(IAwaitOperation awaited, QueryState state, QueryState? exceptional)
    {
        if (evaluator.CustomAwait(awaited) is not { GetAwaiterMethod: { } acquisition } binding)
        {
            CompleteTasks(awaited.Operation, state, exceptional);
            return;
        }

        state.ForgetSourceResult(awaited);
        var implementation = acquisition.GetConstructedReducedFrom() ?? acquisition;
        var acquired = AnalyzeAwaiterMember(implementation, awaited, state, implementation.IsStatic ? null : awaited.Operation, exceptional,
            implementation.IsStatic ? [awaited.Operation] : []);
        if (acquired is null)
        {
            InvalidateExposedValue(awaited.Operation, state);
            state.StoreSourceResult(awaited, QueryEvidence.None, []);
            return;
        }

        state.ReplaceWith(acquired);
        state.StoreSourceResult(awaited, state.Get(awaited), state.GetOrigins(awaited));
        if (binding.GetResultMethod is { } frameworkResult && evaluator.IsAwaiterAccess(frameworkResult))
        {
            CompleteTasks(awaited, state, exceptional);
            return;
        }

        var awaiterType = acquisition.ReturnType;
        var completed = AnalyzeAwaiterMember(binding.IsCompletedProperty?.GetMethod, awaited, state, awaited, exceptional);
        if (completed is null)
        {
            InvalidateExposedValue(awaited, state, awaiterType);
        }
        else
        {
            state.ReplaceWith(completed);
        }

        var completionValues = completed?.GetOrigins(awaited) ?? [];
        if (completionValues.IsEmpty || !completionValues.All(origin => origin.ConstantValue is { HasValue: true, Value: true }))
        {
            var registered = AnalyzeAwaiterMember(evaluator.AwaitContinuation(awaiterType), awaited, state, awaited, exceptional, [null]);
            if (registered is null)
            {
                InvalidateExposedValue(awaited, state, awaiterType);
            }
            else if (completionValues.Count > 0 && completionValues.All(origin => origin.ConstantValue is { HasValue: true, Value: false }))
            {
                state.ReplaceWith(registered);
            }
            else
            {
                state.Intersect(registered);
            }
        }

        if (AnalyzeAwaiterMember(binding.GetResultMethod, awaited, state, awaited, exceptional) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(awaited, state.Get(awaited), state.GetOrigins(awaited));
        }
        else
        {
            InvalidateExposedValue(awaited, state, awaiterType);
            state.StoreSourceResult(awaited, QueryEvidence.None, []);
        }
    }

    private QueryState? AnalyzeAwaiterMember(IMethodSymbol? implementation, IAwaitOperation awaited, QueryState state, IOperation? receiver,
        QueryState? exceptional, ImmutableArray<IOperation?> arguments = default) =>
        evaluator.SourceHelper(implementation) is { } method && SourceHelperGraph(method) is { } body
            ? AnalyzeFunction(body, method, awaited, state, constructedMethod: implementation, receiver: receiver, valueArguments: arguments,
                exceptional: exceptional)
            : null;

    private void CompleteTasks(ImmutableArray<IOperation> tasks, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        if (tasks.Length == 1)
        {
            CompleteTask(tasks[0], state, suppressThrowing, exceptional);
        }
        else if (tasks.Length > 1)
        {
            state.ReplaceWith(Merge(tasks.Select(task =>
            {
                var path = state.Copy();
                CompleteTask(task, path, suppressThrowing, exceptional);
                return path;
            })));
        }
    }

    private void CompleteTask(IOperation task, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        var members = state.TakeTaskGroup(task);
        if (members.Length == 1)
        {
            CompleteTasks([.. members[0]], state, suppressThrowing, exceptional);
        }
        else if (members.Length > 1)
        {
            var completed = members.Select(member =>
            {
                var path = state.Copy();
                CompleteTasks([.. member], path, suppressThrowing, exceptional);
                return path;
            }).ToArray();
            state.ApplyConcurrentCompletions(completed);
        }

        if (task is IInvocationOperation call && state.TakeAsyncCallbacks(task))
        {
            var callbackExceptions = suppressThrowing ? null : exceptional;
            var invocation = new QueryValue.InvocationTarget(call);
            if (evaluator.RunsCallbackAsTask(invocation.Method))
            {
                CompleteScheduledCallback(invocation, state, suppressThrowing, callbackExceptions);
            }
            else if (evaluator.IsAsyncSequenceTerminal(invocation.Method))
            {
                ApplyCallbackEffects(invocation, state, count: null, callbackExceptions);
            }
            else if (functions.DeferredMethods.TryGetValue(call, out var methods))
            {
                var paths = methods.Where(reference => evaluator.IsAsyncSequenceTerminal(reference.Method) || evaluator.RunsCallbackAsTask(reference.Method))
                    .Select(reference =>
                {
                    var path = state.Copy();
                    var bound = BindMethodGroup(call, reference);
                    if (evaluator.RunsCallbackAsTask(reference.Method))
                    {
                        CompleteScheduledCallback(bound, path, suppressThrowing, callbackExceptions);
                    }
                    else
                    {
                        ApplyCallbackEffects(bound, path, count: null, callbackExceptions);
                    }

                    return path;
                });
                state.ReplaceWith(Merge(paths));
            }
        }

        state.CompleteTask(task, suppressThrowing, exceptional);
    }

    private void CompleteScheduledCallback(QueryValue.InvocationTarget call, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        if (evaluator.IsTaskContinuation(call.Method) && call.Receiver is { } antecedent)
        {
            CompleteTasks([.. evaluator.AwaitableOrigins(antecedent, state)], state, suppressThrowing: true, exceptional: null);
        }

        if (suppressThrowing)
        {
            ApplyCallbackEffects(call, state, count: null);
            return;
        }

        var pending = state.Get(call.Operation);
        var origins = state.GetOrigins(call.Operation);
        if (ApplyCallbackEffects(call, state, count: 1, exceptional) && evaluator.HasTaskCallbackResult(call.Method))
        {
            state.Assign(call.Operation, pending & state.Get(call.Operation), origins.Union(state.GetOrigins(call.Operation)));
        }
    }

    private ImmutableArray<ImmutableHashSet<IOperation>> TaskMembers(IOperation operation, QueryState state) =>
        [.. evaluator.TaskComponents(operation).Select(member => evaluator.AwaitableOrigins(member, state).ToImmutableHashSet())];

    private object? Storage(IOperation? operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFlowCaptureReferenceOperation capture => capture.Id,
        IArrayElementReferenceOperation element => element,
        IPropertyReferenceOperation property when IsRefCollectionElement(property.Property) => property,
        IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol property } indexer when IsRefCollectionElement(property) => indexer,
        IInvocationOperation call when call.TargetMethod.ReturnsByRef || call.TargetMethod.ReturnsByRefReadonly => call,
        IDeclarationExpressionOperation declaration => Storage(declaration.Expression),
        IConversionOperation { OperatorMethod: null } conversion => Storage(conversion.Operand),
        _ => null
    };

    private ImmutableHashSet<object> StorageLocations(IOperation operation, QueryState state)
    {
        if (Storage(operation) is { } storage)
        {
            return state.StorageTargets(storage);
        }

        return operation switch
        {
            IConversionOperation { OperatorMethod: null } conversion => StorageLocations(conversion.Operand, state),
            IFieldReferenceOperation field when UsesValueMemberStorage(field.Type) =>
                [.. MemberSlots(field.Field, field.Instance, state)],
            IPropertyReferenceOperation property when UsesValueMemberStorage(property.Type) && evaluator.IsAutoProperty(property.Property) =>
                [.. MemberSlots(property.Property, property.Instance, state)],
            _ => []
        };
    }

    private void BindStorage(QueryState state, object target, IOperation source)
    {
        if (UsesValueMemberStorage(source.Type) && StorageLocations(source, state) is { Count: > 0 } locations)
        {
            state.BindStorageTargets(target, locations);
        }
        else
        {
            state.BindStorage(target, Storage(source));
        }
    }

    private bool IsRefCollectionElement(IPropertySymbol property) => (property.ReturnsByRef || property.ReturnsByRefReadonly)
        && (property.IsIndexer || evaluator.IsSpanEnumeratorCurrent(property) || evaluator.IsLinkedListNodeValue(property));

    private IOperation? IndexerReceiver(IOperation? operation) => operation switch
    {
        IPropertyReferenceOperation property when property.Property.IsIndexer || evaluator.IsLinkedListNodeValue(property.Property) => property.Instance,
        IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { IsIndexer: true } } indexer => indexer.Instance,
        IDynamicIndexerAccessOperation indexer => indexer.Operation,
        _ => null
    };

    private object? WrittenArgument(IArgumentOperation argument) =>
        argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out ? Storage(argument.Value) : null;

    private void ForgetReferenceArguments(IEnumerable<IArgumentOperation> arguments, QueryState state)
    {
        foreach (var argument in arguments)
        {
            if (WrittenArgument(argument) is { } storage)
            {
                state.ForgetStorage(storage);
            }
            else if (argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out)
            {
                InvalidateUntrackedWrite(argument.Value, state);
            }
        }
    }

    private void ApplyDeconstruction(IDeconstructionAssignmentOperation deconstruction, QueryState state, QueryState? exceptional)
    {
        var assignments = new List<(IOperation Target, IOperation? Value)>();
        CollectAssignments(deconstruction.Target, deconstruction.Value, evaluator.Deconstruction(deconstruction));
        var original = state.Copy();
        foreach (var (target, value) in assignments)
        {
            AssignTarget(target, value, state, original, exceptional);
        }

        void CollectAssignments(IOperation target, IOperation? value, DeconstructionInfo info)
        {
            switch (target)
            {
                case ITupleOperation tuple:
                    while (value is IConversionOperation { OperatorMethod: null } conversion)
                    {
                        value = conversion.Operand;
                    }

                    var source = value == target ? null : value as ITupleOperation;
                    var outputs = info.Method is { } method && value is not null
                        ? AnalyzeDeconstruct(method, deconstruction, value, state, exceptional) : [];
                    for (var index = 0; index < outputs.Length && index < tuple.Elements.Length; index++)
                    {
                        state.StoreEvaluation(tuple.Elements[index], outputs[index].Evidence, outputs[index].Origins);
                    }

                    for (var index = 0; index < tuple.Elements.Length; index++)
                    {
                        var element = tuple.Elements[index];
                        var nested = info.Nested.IsDefaultOrEmpty ? default : info.Nested.ElementAtOrDefault(index);
                        if (index < outputs.Length)
                        {
                            CollectAssignments(element, element, nested);
                        }
                        else if (info.Method is null && source is null && value is not null && Storage(element) is not null
                            && TryTupleElement(value, index, state, out var evidence, out var origins))
                        {
                            state.StoreEvaluation(element, evidence, origins);
                            CollectAssignments(element, element, nested);
                        }
                        else
                        {
                            CollectAssignments(element, source is not null && index < source.Elements.Length ? source.Elements[index] : null, nested);
                        }
                    }

                    break;
                case IDeclarationExpressionOperation declaration:
                    CollectAssignments(declaration.Expression, value, info);
                    break;
                default:
                    assignments.Add((target, value));
                    break;
            }
        }
    }

    private ImmutableArray<(QueryEvidence Evidence, ImmutableHashSet<IOperation> Origins)> AnalyzeDeconstruct(
        IMethodSymbol symbol, IOperation call, IOperation source, QueryState state, QueryState? exceptional)
    {
        if (evaluator.SourceHelper(symbol.ReducedFrom ?? symbol) is { } method && SourceHelperGraph(method) is { } body)
        {
            var values = new IOperation?[method.Parameters.Length];
            if (method.IsExtensionMethod)
            {
                values[0] = source;
            }

            if (AnalyzeFunction(body, method, call, state, receiver: method.IsExtensionMethod ? null : source,
                    valueArguments: [.. values], constructedMethod: symbol.ReducedFrom ?? symbol, exceptional: exceptional) is { } result)
            {
                state.ReplaceWith(result);
                return [.. method.Parameters.Where(parameter => parameter.RefKind == RefKind.Out)
                    .Select(parameter => (state.Get(parameter), state.GetOrigins(parameter)))];
            }
        }

        if (!symbol.IsImplicitlyDeclared)
        {
            InvalidateExposedValue(source, state);
        }

        return [];
    }

    private void AssignTarget(IOperation target, IOperation? value, QueryState state, QueryState input, QueryState? exceptional)
    {
        if (target is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } staticField })
        {
            ApplyTypeInitializer(staticField.ContainingType, state, exceptional, staticFieldAccess: true);
        }
        else if (target is IPropertyReferenceOperation { Property: { IsStatic: true } staticProperty })
        {
            ApplyTypeInitializer(staticProperty.ContainingType, state, exceptional, evaluator.IsAutoProperty(staticProperty));
        }

        if (target is IPropertyReferenceOperation property
            && ApplyAccessor(property, property.Property.SetMethod, property.Instance, state, value, exceptional))
        {
            return;
        }

        var storage = Storage(target);
        if (storage is not null && UsesValueMemberStorage(target.Type))
        {
            CopyValueMembers(state.StorageTargets(storage), value, state, input, target.Type);
        }

        if (QueryValue.TupleVariable(target) is { } tupleVariable)
        {
            CopyTupleValues(tupleVariable, target.Type, value, state, input);
        }

        if (target is IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } field
            && QueryValue.TupleVariable(field.Instance) is { } tupleReceiver && QueryValue.TupleElementIndex(field.Field) is var index && index >= 0)
        {
            var component = state.TupleStorage(tupleReceiver, index);
            if (value is null)
            {
                state.Assign(component, QueryEvidence.None, []);
            }
            else
            {
                state.Assign(component, evaluator.Evaluate(value, input), evaluator.Origins(value, input));
            }
        }

        if (target is IPropertyReferenceOperation indexer)
        {
            ApplyDictionaryIndexerComparers(indexer, state, exceptional, writes: true);
            if (value is not null && indexer is { Property.IsIndexer: true, Instance: { } dictionary } && evaluator.IsDictionary(indexer.Property.ContainingType))
            {
                RecordDictionaryValues(dictionary, value, state, input);
            }
        }

        if (value is not null && evaluator.HasReferenceElements)
        {
            var collections = IndexerReceiver(target) is { } receiver
                ? evaluator.InputOrigins(receiver, input)
                : input.StorageTargets(storage).OfType<IOperation>().SelectMany(input.GetOrigins).ToImmutableHashSet();
            if (!collections.IsEmpty)
            {
                state.AddCopiedElements(collections, evaluator.ElementCollectionOrigins(value, input));
            }
        }

        if (storage is null)
        {
            InvalidateUntrackedWrite(target, state);
            AssignMember(target, value, state, input);
        }
        else if (value is null)
        {
            state.ForgetStorage(storage);
        }
        else
        {
            state.AssignStorage(storage, evaluator.Evaluate(value, input), evaluator.Origins(value, input));
        }
    }

    private void CopyTupleValues(object storage, ITypeSymbol? type, IOperation? value, QueryState state, QueryState input)
    {
        if (type is not INamedTypeSymbol { IsTupleType: true } tuple)
        {
            return;
        }

        for (var index = 0; index < tuple.TupleElements.Length; index++)
        {
            var target = state.TupleStorage(storage, index);
            if (value is not null && TryTupleElement(value, index, input, out var evidence, out var origins))
            {
                state.Assign(target, evidence, origins);
            }
            else
            {
                state.Forget(target);
            }
        }
    }

    private void Invalidate(QueryState state, IOperation target, QueryEvidence invalidated) =>
        state.InvalidateContents(evaluator.Origins(target, state), invalidated);

    private void InvalidateUntrackedWrite(IOperation? target, QueryState state)
    {
        if (target is IDynamicIndexerAccessOperation dynamicIndexer)
        {
            InvalidateDynamicInput(dynamicIndexer.Operation, state);
            return;
        }

        if (IndexerReceiver(target) is { } collection)
        {
            Invalidate(state, collection, QueryEvidence.Both);
            return;
        }

        for (var receiver = MemberInstance(target); receiver is not null; receiver = MemberInstance(receiver))
        {
            if (target is IDynamicMemberReferenceOperation)
            {
                InvalidateDynamicInput(receiver, state);
                continue;
            }

            var model = evaluator.CanRepresentElement(receiver.Type);
            var origins = receiver.Type?.IsReferenceType == true
                ? evaluator.ElementCollectionOrigins(receiver, state, requiresMember: !model)
                : model ? state.StorageTargets(Storage(receiver)).SelectMany(state.GetOrigins).ToImmutableHashSet() : [];
            if (!origins.IsEmpty)
            {
                state.InvalidateElementOrdering(origins);
                return;
            }
        }
    }

    private static IOperation? MemberInstance(IOperation? operation) => operation switch
    {
        IFieldReferenceOperation field => field.Instance,
        IPropertyReferenceOperation { Property.IsIndexer: false } property => property.Instance,
        IDynamicMemberReferenceOperation member => member.Instance,
        _ => null
    };

    private void RecordCopiedElements(IOperation copy, IEnumerable<IOperation> sources, QueryState state, IEnumerable<IOperation>? elements = null)
    {
        if (evaluator.HasReferenceElements)
        {
            var origins = MaterializedOrigins(sources, state);
            if (elements is not null)
            {
                origins = origins.Concat(elements.SelectMany(element => evaluator.ElementCollectionOrigins(element, state)));
            }

            state.RecordCopiedElements(copy, origins);
        }
    }

    private static IEnumerable<IOperation> ArrayElements(IArrayInitializerOperation initializer) =>
        initializer.ElementValues.SelectMany(element => element is IArrayInitializerOperation nested ? ArrayElements(nested) : [element]);

    private IEnumerable<IOperation> MaterializedOrigins(IEnumerable<IOperation> sources, QueryState state) =>
        evaluator.CollectionElementSources(sources.SelectMany(source => evaluator.InputOrigins(source, state)), state)
            .Where(origin => evaluator.IsMaterializedCollection(origin.Type) || state.HasCopiedElements(origin) || evaluator.ProducesTupleElements(origin, state));

    private void AddKey(IOperation dictionary, IOperation key, QueryState state)
    {
        var evidence = evaluator.Evaluate(key, state) & QueryEvidence.Mapped;
        var keyOrigins = evaluator.HasReferenceElements ? evaluator.ElementCollectionOrigins(key, state) : [];
        foreach (var origin in evaluator.InputOrigins(dictionary, state))
        {
            var storage = new KeyedCollectionKeys(origin);
            state.Assign(storage, state.Get(storage) & evidence, state.GetOrigins(storage).Union(keyOrigins));
        }
    }

    private QueryState? AnalyzeLocalFunction(IMethodSymbol method, IOperation call, QueryState state, bool bindArguments = true,
        Callback callback = default, QueryState? exceptional = null)
    {
        var definition = method.OriginalDefinition;
        var function = LocalFunctionGraph(definition);
        return function is null ? null : AnalyzeFunction(function, definition, call, state, bindArguments: bindArguments, callback: callback,
            constructedMethod: method, exceptional: exceptional);
    }

    private ControlFlowGraph? LocalFunctionGraph(IMethodSymbol method)
    {
        return functions.LocalFunctionOwners.TryGetValue(method, out var owner)
            ? owner.GetLocalFunctionControlFlowGraph(method, cancellationToken) : null;
    }

    private QueryState? AnalyzeSourceHelper(IMethodSymbol method, IOperation call, QueryState state, bool bindArguments = true,
        Callback callback = default, IOperation? receiver = null, QueryState? exceptional = null, IMethodSymbol? constructedMethod = null)
    {
        var helper = SourceHelperGraph(method);
        constructedMethod ??= receiver is IMethodReferenceOperation reference ? reference.Method : call switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };
        receiver = method.IsStatic ? null : receiver ?? (call as IInvocationOperation)?.Instance;
        if (helper is not null)
        {
            return AnalyzeFunction(helper, method, call, state, bindArguments: bindArguments, callback: callback, receiver: receiver,
                constructedMethod: constructedMethod, exceptional: exceptional);
        }

        return method.MethodKind == MethodKind.Constructor && receiver is not null
            ? AnalyzeConstructorWithoutBody(method, constructedMethod, call, receiver, state, exceptional) : null;
    }

    private QueryState? AnalyzeConstructorWithoutBody(IMethodSymbol method, IMethodSymbol? constructedMethod, IOperation call,
        IOperation receiver, QueryState state, QueryState? exceptional)
    {
        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = state.Copy();
            foreach (var argument in CallArguments(call))
            {
                if (argument.Parameter is { Ordinal: var index } && index < method.Parameters.Length)
                {
                    Assign(entry, method.Parameters[index], argument);
                }
            }

            var instance = new QueryValue.CallbackArgument(evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
            var bound = evaluator.WithMethodBinding(constructedMethod);
            for (var type = method.ContainingType; type is not null; type = type.BaseType)
            {
                ApplyTypeInitializer(type, entry, exceptional);
                if (AnalyzeInstanceInitializers(type, bound, entry, instance, exceptional) is not { } initialized)
                {
                    return null;
                }

                entry = initialized;
                var baseConstructor = type.BaseType?.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.IsEmpty);
                if (bound.SourceHelper(baseConstructor) is not { } baseMethod)
                {
                    break;
                }

                if (SourceHelperGraph(baseMethod) is { } baseBody)
                {
                    ApplyTypeInitializer(baseConstructor!.ContainingType, entry, exceptional);
                    return AnalyzeFunction(baseBody, baseMethod, call, entry, bindArguments: false, receiver: receiver,
                        constructedMethod: baseConstructor, exceptional: exceptional);
                }
            }

            return entry;
        }
        finally
        {
            functions.Active.Remove(method);
        }
    }

    private QueryState? AnalyzeDefaultConstruction(INamedTypeSymbol type, IOperation creation, QueryState state, QueryState? exceptional)
    {
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.IsEmpty
            && candidate.DeclaredAccessibility == Accessibility.Public);
        if (constructor is null || (type.IsValueType && constructor.IsImplicitlyDeclared))
        {
            return state;
        }

        ApplyTypeInitializer(type, state, exceptional);
        return evaluator.SourceHelper(constructor) is { } method
            ? AnalyzeSourceHelper(method, creation, state, bindArguments: false, receiver: creation, exceptional: exceptional, constructedMethod: constructor)
            : state;
    }

    private QueryState? AnalyzeInstanceInitializers(INamedTypeSymbol type, QueryValue bound, QueryState entry,
        QueryValue.CallbackArgument receiver, QueryState? exceptional)
    {
        if (!functions.Initializers.TryGetValue(type, out var initializers))
        {
            initializers = bound.MemberInitializers(type, isStatic: false, cancellationToken).ToImmutableArray();
            functions.Initializers.Add(type, initializers);
        }

        return AnalyzeInitializers(initializers, bound, entry, exceptional, receiver);
    }

    private void ApplyTypeInitializer(INamedTypeSymbol type, QueryState state, QueryState? exceptional, bool staticFieldAccess = false)
    {
        type = evaluator.ResolveBoundNamedType(type);
        var definition = type.OriginalDefinition;
        var marker = new InitializedType(type);
        if (definition.DeclaringSyntaxReferences.IsEmpty || state.Get(marker) == QueryEvidence.Both)
        {
            return;
        }

        var initializer = TypeInitializer(definition);
        if ((!initializer.Explicit && !staticFieldAccess) || initializer.Graphs.IsEmpty)
        {
            return;
        }

        state.Assign(marker, QueryEvidence.Both, []);
        var bound = evaluator.WithMethodBinding(type.StaticConstructors.FirstOrDefault());
        if (AnalyzeInitializers(initializer.Graphs, bound, state.Copy(), exceptional) is { } completed)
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

            var mayThrow = graphs.Any(initializerGraph => initializerGraph.Blocks.Any(block => CanThrow(block,
                field => !SymbolEqualityComparer.Default.Equals(field.ContainingType.OriginalDefinition, definition)
                    && !field.ContainingType.StaticConstructors.IsEmpty)));
            initializer = (constructor is not null, mayThrow, graphs);
            functions.TypeInitializers.Add(definition, initializer);
        }

        return initializer;
    }

    private QueryState? AnalyzeInitializers(ImmutableArray<ControlFlowGraph> initializers, QueryValue bound, QueryState entry,
        QueryState? exceptional, QueryValue.CallbackArgument? receiver = null)
    {
        foreach (var initializer in initializers)
        {
            if (receiver is { } instance)
            {
                entry.AssignReceiver(initializer, instance.Evidence, instance.Origins);
            }

            var result = new QueryFlow(initializer, bound, cancellationToken, functions)
                .AnalyzeRegion(initializer.Root, entry, captureExceptions: exceptional is not null);
            if (result.EscapedException is { } escaped)
            {
                exceptional?.Intersect(escaped);
            }

            if (result.Completed is not { } completed)
            {
                return null;
            }

            entry = completed;
        }

        return entry;
    }

    private void ApplyDisposal(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        while (receiver is IConversionOperation { OperatorMethod: null } conversion)
        {
            receiver = conversion.Operand;
        }

        state.Forget(call);
        if (evaluator.ExactReceiverType(receiver, state) is { } type
            && QueryValue.VirtualImplementation(type, call.TargetMethod) is { } implementation
            && evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
            && AnalyzeFunction(body, method, call, state, receiver: receiver, constructedMethod: implementation, exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            InvalidateExposedValue(receiver, state);
        }
    }

    private bool ApplyVirtualCall(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        state.ForgetSourceResult(call);
        if (evaluator.ExactReceiverType(receiver, state) is { } type
            && QueryValue.VirtualImplementation(type, call.TargetMethod) is { } implementation
            && evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
            && AnalyzeFunction(body, method, call, state, receiver: receiver, constructedMethod: implementation, exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(call, state.Get(call), state.GetOrigins(call));
            return true;
        }

        if (evaluator.CanRepresentElement(receiver.Type))
        {
            InvalidateExposedValue(receiver, state);
        }

        return false;
    }

    private void ApplyStringConversion(IOperation call, IOperation operand, QueryState state, QueryState? exceptional,
        bool formatting = false, bool allowsSpan = true, IOperation? provider = null)
    {
        var value = operand;
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        {
            value = conversion.Operand;
        }

        if (value.Type?.SpecialType == SpecialType.System_String || value.ConstantValue is { HasValue: true, Value: null })
        {
            return;
        }

        var type = evaluator.ExactReceiverType(operand, state);
        if (type is { IsTupleType: true } tuple)
        {
            ApplyTuplePrinting(tuple, call, operand, state, exceptional, operand != value ? value : null);
            return;
        }

        if (type is not null && (formatting ? evaluator.FormattingMethod(type, allowsSpan) : evaluator.ObjectToString(type)) is { } implementation)
        {
            if (implementation.IsImplicitlyDeclared || implementation.ContainingType.SpecialType == SpecialType.System_Object)
            {
                if (implementation.IsImplicitlyDeclared && implementation.Name == "ToString" && type.IsRecord)
                {
                    ApplySynthesizedRecordPrinting(type, call, operand, state, exceptional);
                }

                return;
            }

            if (evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
                && AnalyzeFunction(body, method, call, state, bindArguments: false, receiver: operand, constructedMethod: implementation,
                    exceptional: exceptional, valueArguments: provider is not null && !method.Parameters.IsEmpty ? [provider] : []) is { } result)
            {
                state.ReplaceWith(result);
                return;
            }
        }

        InvalidateExposedValue(operand, state, value.Type);
    }

    private void ApplyTuplePrinting(INamedTypeSymbol type, IOperation call, IOperation tuples, QueryState state, QueryState? exceptional,
        IOperation? operand = null)
    {
        for (var index = 0; index < type.TupleElements.Length; index++)
        {
            if (TryTupleElement(tuples, index, state, out _, out var origins)
                || (operand is not null && TryTupleElement(operand, index, state, out _, out origins)))
            {
                ApplyPrintedValues(call, origins, state, exceptional, type.TupleElements[index].Type);
            }
        }
    }

    private void ApplySynthesizedRecordPrinting(INamedTypeSymbol type, IOperation call, IOperation receiver,
        QueryState state, QueryState? exceptional, QueryValue.CallbackArgument? element = null)
    {
        if (!functions.ActivePrintedRecords.Add(receiver))
        {
            return;
        }

        try
        {
            ApplyRecordPrinting(type, type, call, receiver, state, exceptional, element);
        }
        finally
        {
            functions.ActivePrintedRecords.Remove(receiver);
        }
    }

    private void ApplyRecordPrinting(INamedTypeSymbol type, INamedTypeSymbol actualType, IOperation call, IOperation receiver,
        QueryState state, QueryState? exceptional, QueryValue.CallbackArgument? element)
    {
        if (evaluator.RecordPrintMembers(type) is not { } print)
        {
            return;
        }

        if (!print.IsImplicitlyDeclared)
        {
            ApplyPrinter(print, captureValue: false);
            return;
        }

        if (type.BaseType is { IsRecord: true } parent)
        {
            ApplyRecordPrinting(parent, actualType, call, receiver, state, exceptional, element);
        }

        foreach (var member in type.GetMembers())
        {
            var values = member switch
            {
                IFieldSymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } field => StoredValues(field),
                IPropertySymbol { IsStatic: false, IsIndexer: false, IsOverride: false, DeclaredAccessibility: Accessibility.Public, GetMethod: { } getter }
                    => ReadProperty(getter),
                _ => []
            };
            ApplyPrintedValues(call, values, state, exceptional);
        }

        ImmutableHashSet<IOperation> StoredValues(ISymbol member) =>
            RecordMemberSlots(receiver, member, state).SelectMany(slot => state.GetOrigins(slot)).ToImmutableHashSet();

        ImmutableHashSet<IOperation> ReadProperty(IMethodSymbol getter)
        {
            var implementation = QueryValue.VirtualImplementation(actualType, getter) ?? getter;
            return implementation.AssociatedSymbol is IPropertySymbol property && evaluator.IsAutoProperty(property)
                ? StoredValues(property) : ApplyPrinter(implementation, captureValue: true);
        }

        ImmutableHashSet<IOperation> ApplyPrinter(IMethodSymbol implementation, bool captureValue)
        {
            if (evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body)
            {
                var token = captureValue ? body.OriginalOperation : call;
                var callback = new Callback([], enumeratesResult: false, returnsResult: captureValue, boundReceiver: element);
                if (AnalyzeFunction(body, method, token, state, bindArguments: false, receiver: receiver, constructedMethod: implementation,
                    callback: callback, exceptional: exceptional) is { } result)
                {
                    var values = captureValue ? result.GetOrigins(token) : [];
                    if (captureValue)
                    {
                        result.Forget(token);
                    }

                    state.ReplaceWith(result);
                    return values;
                }
            }
            else
            {
                InvalidateExposedValue(receiver, state);
            }

            return [];
        }
    }

    private void ApplyPrintedValues(IOperation call, ImmutableHashSet<IOperation> values, QueryState state, QueryState? exceptional,
        ITypeSymbol? printedType = null)
    {
        if (Merge(values.Select(value =>
            {
                var path = state.Copy();
                var originType = (value as IArgumentOperation)?.Value.Type ?? value.Type;
                if (printedType is not null && !evaluator.IsCollectionType(printedType) && evaluator.IsCollectionType(originType))
                {
                    ApplyEnumeratedStringValue(call, value, printedType, path, exceptional);
                }
                else
                {
                    ApplyStringConversion(call, value, path, exceptional);
                }

                return path;
            })) is { } formatted)
        {
            state.ReplaceWith(formatted);
        }
    }

    private void ApplyTextFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        var isString = method.ContainingType.SpecialType == SpecialType.System_String && method.IsStatic;
        switch (method.Name)
        {
            case "ToString" when evaluator.ConvertsObjectToString(method) && call.Argument(0) is { } converted:
                ApplyObjectStringConversion(call, converted, state, exceptional);
                break;
            case "Format" when isString:
            case "AppendFormat" when evaluator.IsStringBuilder(method.ContainingType):
                ApplyCompositeFormatting(call, state, exceptional);
                break;
            case "Join" or "Concat" when isString:
            case "AppendJoin" when evaluator.IsStringBuilder(method.ContainingType):
                ApplyStringJoining(call, state, exceptional);
                break;
            case "Append" or "Insert" when evaluator.IsStringBuilder(method.ContainingType) && call.Argument("value") is { } value
                && call.Parameter(value)?.Type.SpecialType == SpecialType.System_Object:
                ApplyStringConversion(call.Operation, value, state, exceptional);
                break;
            case "AppendFormatted" when evaluator.IsStringBuilderHandler(method.ContainingType) && call.Argument("value") is { } formatted:
                ApplyStringConversion(call.Operation, formatted, state, exceptional, formatting: true);
                break;
            case "Write" or "WriteLine" when evaluator.WritesFormattedText(call, state):
                if (call.Argument("format") is not null)
                {
                    ApplyCompositeFormatting(call, state, exceptional);
                }
                else if (call.Argument("value") is { } text && call.Parameter(text)?.Type.SpecialType == SpecialType.System_Object)
                {
                    ApplyStringConversion(call.Operation, text, state, exceptional, formatting: true, allowsSpan: false);
                }

                break;
        }
    }

    private void ApplyObjectStringConversion(QueryValue.InvocationTarget call, IArgumentOperation value, QueryState state, QueryState? exceptional)
    {
        var type = evaluator.ExactReceiverType(value.Value, state);
        if (type is null || evaluator.ObjectConversionFormatter(type) is not { } implementation)
        {
            ApplyStringConversion(call.Operation, value, state, exceptional);
            return;
        }

        var provider = call.Argument(1);
        if (evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
            && AnalyzeFunction(body, method, call.Operation, state, bindArguments: false, receiver: value,
                valueArguments: method.Parameters.Length == 1 ? [provider] : [null, provider],
                constructedMethod: implementation, exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            InvalidateExposedValue(value, state);
        }
    }

    private void ApplyCompositeFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var items = evaluator.FormatItems(call, state, out var nullFormat);
        if (nullFormat)
        {
            return;
        }

        var provider = call.Argument("provider");
        var formatters = provider is not null && evaluator.MayUseCustomFormatter(provider, state)
            ? ResolveFormatters(call.Operation, provider, state, exceptional) : [];
        if (!items.IsDefault && items.IsEmpty)
        {
            return;
        }

        if ((call.Argument("args") ?? call.Argument("arg")) is not { } packed)
        {
            var arguments = new[] { call.Argument("arg0"), call.Argument("arg1"), call.Argument("arg2") }.OfType<IOperation>().ToImmutableArray();
            Apply(arguments, state);
            return;
        }

        ApplyPackedStringValues(packed, state, Apply);

        void Apply(ImmutableArray<IOperation> arguments, QueryState path)
        {
            if (items.IsDefault)
            {
                foreach (var argument in arguments)
                {
                    var aligned = path.Copy();
                    Format(argument, aligned, allowsSpan: false);
                    Format(argument, path, allowsSpan: true);
                    path.Intersect(aligned);
                }

                return;
            }

            foreach (var item in items)
            {
                if (item.Index < arguments.Length)
                {
                    Format(arguments[item.Index], path, item.AllowsSpan);
                }
            }
        }

        void Format(IOperation argument, QueryState path, bool allowsSpan)
        {
            if (formatters is null)
            {
                InvalidateDynamicInput(argument, path);
                return;
            }

            if (formatters.IsEmpty)
            {
                ApplyStringConversion(call.Operation, argument, path, exceptional, formatting: true, allowsSpan: allowsSpan, provider: provider);
                return;
            }

            path.ReplaceWith(Merge(formatters.Select(formatter => FormatWithProvider(formatter, argument, path, allowsSpan))));
        }

        QueryState FormatWithProvider(IOperation formatter, IOperation argument, QueryState input, bool allowsSpan)
        {
            var path = input.Copy();
            if (formatter.ConstantValue is not { HasValue: true, Value: null })
            {
                if (evaluator.ExactReceiverType(formatter, path) is not { } type
                    || evaluator.CustomFormatterMethod(type) is not { } implementation
                    || evaluator.SourceHelper(implementation, dispatchResolved: true) is not { } method || SourceHelperGraph(method) is not { } body)
                {
                    InvalidateDynamicInput(formatter, path);
                    InvalidateDynamicInput(argument, path);
                    return path;
                }

                var callback = new Callback([], enumeratesResult: false, returnsResult: true);
                if (AnalyzeFunction(body, method, call.Operation, path, bindArguments: false, callback: callback, receiver: formatter,
                    valueArguments: [null, argument, provider], constructedMethod: implementation, exceptional: exceptional) is { } formatted)
                {
                    var outputs = formatted.GetOrigins(call.Operation);
                    formatted.Forget(call.Operation);
                    path = formatted;
                    if (!outputs.IsEmpty && outputs.All(output => output.ConstantValue is { HasValue: true, Value: string }))
                    {
                        return path;
                    }
                }
            }

            ApplyStringConversion(call.Operation, argument, path, exceptional, formatting: true, allowsSpan: allowsSpan, provider: provider);
            return path;
        }
    }

    private ImmutableHashSet<IOperation>? ResolveFormatters(IInvocationOperation call, IArgumentOperation provider, QueryState state,
        QueryState? exceptional)
    {
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (evaluator.ExactReceiverType(provider.Value, state) is { } type && evaluator.FormatProviderMethod(type) is { } implementation
            && evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
            && AnalyzeFunction(body, method, call, state, bindArguments: false, callback: callback, receiver: provider,
                constructedMethod: implementation, exceptional: exceptional) is { } formatted)
        {
            var formatters = formatted.GetOrigins(call);
            formatted.Forget(call);
            state.ReplaceWith(formatted);
            return formatters.IsEmpty ? null : formatters;
        }

        InvalidateDynamicInput(provider, state);
        return null;
    }

    private void ApplyStringJoining(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if ((call.Argument("values") ?? call.Argument("args")) is not { } values)
        {
            foreach (var argument in new[] { call.Argument("arg0"), call.Argument("arg1"), call.Argument("arg2") }.OfType<IArgumentOperation>())
            {
                ApplyStringConversion(call.Operation, argument, state, exceptional);
            }

            return;
        }

        if (evaluator.StringSequenceElement(values) is { } element)
        {
            ApplyDeferredEffects(values, state, exceptional);
            ApplyEnumeratedStringValue(call.Operation, values, element, state, exceptional);
            return;
        }

        var packedType = values.Parameter?.Type;
        if (packedType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String }
            || (packedType is INamedTypeSymbol { TypeArguments.Length: 1 } span && span.TypeArguments[0].SpecialType == SpecialType.System_String))
        {
            return;
        }

        ApplyPackedStringValues(values, state, (arguments, path) =>
        {
            foreach (var argument in arguments)
            {
                ApplyStringConversion(call.Operation, argument, path, exceptional);
            }
        });
    }

    private void ApplyEnumeratedStringValue(IOperation call, IOperation values, ITypeSymbol element, QueryState state, QueryState? exceptional)
    {
        var count = evaluator.KnownElementCount(values);
        if (element.SpecialType == SpecialType.System_String || count == 0)
        {
            return;
        }

        if (element is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            ApplyTuplePrinting(tuple, call, values, state, exceptional);
        }
        else if (element is INamedTypeSymbol { IsSealed: true } type && evaluator.ObjectToString(type) is { } implementation)
        {
            var receiver = new QueryValue.CallbackArgument(evaluator.InputEvidence(values, state) & QueryEvidence.Mapped,
                ImmutableHashSet.Create(values));
            if (implementation.IsImplicitlyDeclared && type.IsRecord)
            {
                ApplySynthesizedRecordPrinting(type, call, values, state, exceptional, receiver);
            }
            else if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not null)
            {
                var callback = new Callback([], enumeratesResult: false, returnsResult: false, sourceMethod: implementation, boundReceiver: receiver);
                ApplyCallbackTargets(call, state, [(values, callback)], count, exceptional);
            }
            else if (!implementation.IsImplicitlyDeclared && implementation.ContainingType.SpecialType != SpecialType.System_Object
                && evaluator.CanRepresentElement(type))
            {
                state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(values, state));
            }
        }
        else if (evaluator.CanRepresentElement(element))
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(values, state));
        }
    }

    private void ApplyPackedStringValues(IOperation packed, QueryState state, Action<ImmutableArray<IOperation>, QueryState> apply)
    {
        var paths = evaluator.InputOrigins(packed, state).Select(origin =>
        {
            var path = state.Copy();
            switch (origin)
            {
                case IArrayCreationOperation { Initializer: { } initializer }:
                    apply(initializer.ElementValues, path);
                    break;
                case ICollectionExpressionOperation collection when collection.Elements.All(element => element is not ISpreadOperation):
                    apply(collection.Elements, path);
                    break;
                default:
                    path.InvalidateElementOrdering(evaluator.ElementCollectionOrigins([origin], path));
                    break;
            }

            return path;
        });
        if (Merge(paths) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }

    private void ApplyRecordCopy(IInvocationOperation call, IMethodSymbol clone, IOperation source, QueryState state, QueryState? exceptional)
    {
        state.Forget(call);
        var type = clone.ContainingType;
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.Length == 1
            && candidate.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, type));
        if (constructor is { IsImplicitlyDeclared: true })
        {
            state.CopyMemberValues(evaluator.InputOrigins(source, state), call);
        }
        else
        {
            state.ForgetMemberValues(call);
            if (evaluator.SourceHelper(constructor) is { } method && SourceHelperGraph(method) is { } body
                && AnalyzeFunction(body, method, call, state, receiver: call, valueArguments: [source], constructedMethod: constructor,
                    exceptional: exceptional) is { } effects)
            {
                state.ReplaceWith(effects);
            }
            else
            {
                InvalidateExposedValue(source, state);
            }
        }

        if (clone is { IsVirtual: true, IsSealed: false } && !type.IsSealed)
        {
            InvalidateExposedValue(source, state);
        }
    }

    private ControlFlowGraph? SourceHelperGraph(IMethodSymbol method)
    {
        if (!functions.SourceHelpers.TryGetValue(method, out var helper))
        {
            helper = evaluator.SourceHelperGraph(method, cancellationToken);
            functions.SourceHelpers.Add(method, helper);
        }

        return helper;
    }

    private bool ApplyAccessor(IOperation call, IMethodSymbol? accessor, IOperation? receiver, QueryState state, IOperation? assignedValue = null,
        QueryState? exceptional = null)
    {
        var implementation = accessor;
        var virtualDispatch = receiver is not null && receiver.Syntax is not BaseExpressionSyntax
            && accessor is { IsSealed: false } && (accessor.IsVirtual || accessor.IsOverride || accessor.IsAbstract);
        var resolved = !virtualDispatch;
        if (virtualDispatch && evaluator.ExactReceiverType(receiver!, state) is { } type
            && QueryValue.VirtualImplementation(type, accessor!) is { } target)
        {
            implementation = target;
            resolved = true;
        }

        if (evaluator.SourceHelper(implementation, dispatchResolved: resolved) is not { } method || SourceHelperGraph(method) is not { } body)
        {
            if (virtualDispatch && (!resolved || implementation?.AssociatedSymbol is not IPropertySymbol property || !evaluator.IsAutoProperty(property))
                && evaluator.CanRepresentElement(receiver!.Type))
            {
                InvalidateExposedValue(receiver, state);
            }

            return false;
        }

        var values = method.MethodKind == MethodKind.PropertyGet ? [] : ImmutableArray.Create(assignedValue);
        var result = AnalyzeFunction(body, method, call, state, receiver: receiver, valueArguments: values, constructedMethod: implementation,
            exceptional: exceptional);
        if (result is null)
        {
            result = UnknownCallEffects(call, state);
            if (receiver is not null)
            {
                InvalidateExposedValue(receiver, result);
            }

            if (assignedValue is not null)
            {
                InvalidateExposedValue(assignedValue, result);
            }
        }

        state.ReplaceWith(result);
        if (method.MethodKind == MethodKind.PropertyGet)
        {
            state.StoreSourceResult(call, state.Get(call), state.GetOrigins(call));
        }

        return true;
    }

    private void ApplyOperator(IOperation operation, IMethodSymbol symbol, QueryState state, ImmutableArray<IOperation?> operands,
        QueryState? exceptional)
    {
        var lifted = operation switch
        {
            IUnaryOperation unary => unary.IsLifted,
            IBinaryOperation binary => binary.IsLifted,
            ICompoundAssignmentOperation compound => compound.IsLifted,
            IIncrementOrDecrementOperation increment => increment.IsLifted,
            IConversionOperation conversion => conversion.Operand.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && symbol.Parameters[0].Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && symbol.Parameters[0].Type.IsValueType,
            _ => false
        };
        if (lifted && operands.OfType<IOperation>().Any(operand => HasNullValue(operand, state)))
        {
            state.ForgetSourceResult(operation);
            return;
        }

        if (symbol.IsStatic)
        {
            ApplyTypeInitializer(symbol.ContainingType, state, exceptional);
        }

        if (evaluator.SourceHelper(symbol) is { } method && SourceHelperGraph(method) is { } body
            && AnalyzeFunction(body, method, operation, state, valueArguments: operands, constructedMethod: symbol, exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            state.Forget(operation);
            foreach (var operand in operands.OfType<IOperation>())
            {
                InvalidateExposedValue(operand, state);
            }
        }

        state.StoreSourceResult(operation, state.Get(operation), state.GetOrigins(operation));
    }

    private static bool ReadsMember(IOperation target)
    {
        while (target.Parent is ITupleOperation tuple)
        {
            target = tuple;
        }

        return target.Parent is not IAssignmentOperation assignment
            || assignment.Target != target || assignment is not (ISimpleAssignmentOperation or IDeconstructionAssignmentOperation);
    }

    private IEventSymbol? FieldLikeEvent(IEventReferenceOperation reference, QueryState state)
    {
        var symbol = reference.Event;
        if (reference.Instance is { } instance && instance.Syntax is not BaseExpressionSyntax
            && symbol.AddMethod is { IsSealed: false } accessor && (accessor.IsAbstract || accessor.IsVirtual || accessor.IsOverride)
            && evaluator.ExactReceiverType(instance, state) is { } receiver
            && QueryValue.VirtualImplementation(receiver, accessor)?.AssociatedSymbol is IEventSymbol implementation)
        {
            symbol = implementation;
        }

        return evaluator.IsFieldLikeEvent(symbol) ? symbol : null;
    }

    private void ApplyDynamicMemberRead(IDynamicMemberReferenceOperation operation, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        switch (evaluator.DynamicInstanceMember(receiver, operation.MemberName, state))
        {
            case IFieldSymbol field:
                ReadMember(operation, field, receiver, state);
                return;
            case IPropertySymbol property when ApplyAccessor(operation, property.GetMethod, receiver, state, exceptional: exceptional):
                return;
            case IPropertySymbol property when evaluator.IsAutoProperty(property):
                ReadMember(operation, property, receiver, state);
                return;
        }

        InvalidateDynamicInput(receiver, state);
    }

    private void ApplyDelegate(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        if (call.Instance is not { } receiver)
        {
            return;
        }

        var targets = evaluator.CallableOrigins(receiver, state);
        var effects = targets.Select(target => AnalyzeDelegateTarget(target, call, state, bindArguments: true, exceptional: exceptional)
            ?? UnknownCallEffects(call, state));
        state.ReplaceWith(Merge(effects) ?? UnknownCallEffects(call, state));
    }

    private static ImmutableArray<IArgumentOperation> CallArguments(IOperation call) => call switch
    {
        IInvocationOperation invocation => invocation.Arguments,
        IObjectCreationOperation creation => creation.Arguments,
        IPropertyReferenceOperation property => property.Arguments,
        _ => []
    };

    private QueryState UnknownCallEffects(IOperation call, QueryState state)
    {
        var result = state.Copy();
        result.Forget(call);
        var arguments = CallArguments(call);
        ForgetReferenceArguments(arguments, result);
        foreach (var argument in arguments)
        {
            InvalidateExposedValue(argument, result);
        }

        return result;
    }

    private void ApplyDynamicInvocation(IDynamicInvocationOperation call, QueryState state)
    {
        var receiver = call.Operation is IDynamicMemberReferenceOperation member ? member.Instance : call.Operation;
        if (receiver is not null)
        {
            InvalidateDynamicInput(receiver, state);
        }

        for (var index = 0; index < call.Arguments.Length; index++)
        {
            var argument = call.Arguments[index];
            InvalidateDynamicInput(argument, state);
            if (call.GetArgumentRefKind(index) is RefKind.Ref or RefKind.Out && Storage(argument) is { } storage)
            {
                state.ForgetStorage(storage);
            }
        }
    }

    private void InvalidateDynamicInput(IOperation value, QueryState state)
    {
        var origins = evaluator.InputOrigins(value, state);
        var collections = evaluator.IsCollectionType(value.Type) ? origins : origins.Where(origin => evaluator.IsCollectionType(origin.Type)).ToImmutableHashSet();
        if (!collections.IsEmpty)
        {
            state.InvalidateContents(collections, QueryEvidence.Both);
        }

        if (evaluator.HasReferenceElements)
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, state));
        }
    }

    private void InvalidateExposedValue(IOperation operation, QueryState state, ITypeSymbol? valueType = null)
    {
        var value = operation is IArgumentOperation argument ? argument.Value : operation;
        valueType ??= value.Type;
        if (evaluator.IsCollectionType(valueType))
        {
            Invalidate(state, operation, QueryEvidence.Both);
        }

        if (valueType?.IsReferenceType == true)
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(operation, state,
                requiresMember: !evaluator.CanRepresentElement(valueType)));
        }
    }

    private QueryState? AnalyzeDelegateTarget(IOperation target, IOperation call, QueryState state, bool bindArguments,
        Callback callback = default, QueryState? exceptional = null)
    {
        if (state.GetDelegateCombination(target) is { } combination)
        {
            if (!functions.ActiveCombinations.Add(target))
            {
                return Unresolved(state);
            }

            try
            {
                if (combination.Removes)
                {
                    return Merge(DelegateInvocationLists([target], state, []).Select(list => list.Aggregate(state, (input, candidate) =>
                        candidate is not null
                            ? AnalyzeDelegateTarget(candidate, call, input, bindArguments, callback, exceptional) ?? Unresolved(input)
                            : Unresolved(input))));
                }

                return Invoke(combination.Second, Invoke(combination.First, state));
            }
            finally
            {
                functions.ActiveCombinations.Remove(target);
            }
        }

        return target switch
        {
            { ConstantValue: { HasValue: true, Value: null } } => state.Copy(),
            IFlowAnonymousFunctionOperation anonymous when functions.AnonymousOwners.TryGetValue(anonymous, out var owner) =>
                AnalyzeFunction(owner.GetAnonymousFunctionControlFlowGraph(anonymous, cancellationToken), anonymous.Symbol, call, state,
                    bindArguments: bindArguments, callback: callback, exceptional: exceptional),
            IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local =>
                AnalyzeLocalFunction(local.Method, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation { Method.IsExtensionMethod: false } source when evaluator.SourceHelper(source.Method) is { } helper =>
                AnalyzeSourceHelper(helper, call, state, bindArguments, callback, source, exceptional),
            IMethodReferenceOperation method when call is IInvocationOperation invocation =>
                ApplyMethodGroup(method, invocation, state, bindArguments, callback, exceptional),
            _ => null
        };

        QueryState Invoke(IEnumerable<IOperation> targets, QueryState input) => Merge(targets.Select(candidate =>
            AnalyzeDelegateTarget(candidate, call, input, bindArguments, callback, exceptional) ?? Unresolved(input))) ?? Unresolved(input);

        QueryState Unresolved(QueryState input) => bindArguments ? UnknownCallEffects(call, input) : UnknownCallback(call, input, callback);
    }

    private IEnumerable<ImmutableArray<IOperation?>> DelegateInvocationLists(
        ImmutableHashSet<IOperation> targets, QueryState state, HashSet<IOperation> active)
    {
        if (targets.IsEmpty)
        {
            yield return [null];
            yield break;
        }

        foreach (var target in targets)
        {
            if (target.ConstantValue is { HasValue: true, Value: null })
            {
                yield return [];
            }
            else if (state.GetDelegateCombination(target) is not { } combination)
            {
                yield return [target];
            }
            else if (active.Add(target))
            {
                try
                {
                    var second = DelegateInvocationLists(combination.Second, state, active).ToArray();
                    foreach (var first in DelegateInvocationLists(combination.First, state, active))
                    {
                        foreach (var tail in second)
                        {
                            yield return combination.Removes ? RemoveDelegateInvocation(first, tail) : first.AddRange(tail);
                        }
                    }
                }
                finally
                {
                    active.Remove(target);
                }
            }
            else
            {
                yield return [null];
            }
        }
    }

    private ImmutableArray<IOperation?> RemoveDelegateInvocation(ImmutableArray<IOperation?> source, ImmutableArray<IOperation?> removal)
    {
        for (var index = source.Length - removal.Length; removal.Length > 0 && index >= 0; index--)
        {
            if (source.Skip(index).Take(removal.Length).Zip(removal, SameDelegate).All(equal => equal))
            {
                return source.RemoveRange(index, removal.Length);
            }
        }

        return source;
    }

    private bool SameDelegate(IOperation? left, IOperation? right) => left is not null && (left == right
        || (left is IMethodReferenceOperation first && right is IMethodReferenceOperation second
            && SymbolEqualityComparer.Default.Equals(first.Method, second.Method)
            && (first.Method.MethodKind == MethodKind.LocalFunction
                || (first.Method.IsStatic && first.Instance is null && second.Instance is null
                    && !functions.ReducedReceivers.ContainsKey(first) && !functions.ReducedReceivers.ContainsKey(second))
                || (first.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                    && second.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))));

    private QueryState ApplyMethodGroup(IMethodReferenceOperation reference, IInvocationOperation call, QueryState state, bool bindArguments,
        Callback callback, QueryState? exceptional)
    {
        var effects = bindArguments ? state.Copy() : UnknownCallback(call, state, callback);
        var mutation = CollectionMutation(reference.Method);
        if (mutation != QueryEvidence.None)
        {
            effects.InvalidateContents(state.GetOrigins(reference), mutation);
        }

        if (bindArguments)
        {
            var invocation = BindMethodGroup(call, reference);
            ApplyArrayMutation(invocation, effects);
            ForgetReferenceArguments(call.Arguments, effects);
            ApplyInvocationEffects(invocation, effects, exceptional);
            if (!BindCollectionReference(invocation, effects))
            {
                evaluator.StoreMethodGroupValue(invocation, effects);
            }

            if (evaluator.IsDeferredCallbackApi(reference.Method) || evaluator.HasDeferredSecondarySources(reference.Method)
                || evaluator.IsAsyncSequenceTerminal(reference.Method) || evaluator.RunsCallbackAsTask(reference.Method)
                || evaluator.IsChunk(reference.Method) || evaluator.ProducesTupleElements(reference.Method))
            {
                if (!functions.DeferredMethods.TryGetValue(call, out var references))
                {
                    references = [];
                    functions.DeferredMethods.Add(call, references);
                }

                references.Add(reference);
            }
        }

        return effects;
    }

    private QueryValue.InvocationTarget BindMethodGroup(IInvocationOperation call, IMethodReferenceOperation reference) =>
        new(call, reference, functions.ReducedReceivers.TryGetValue(reference, out var receiver) && receiver is not null);

    private bool BindCollectionReference(QueryValue.InvocationTarget call, QueryState state)
    {
        if (evaluator.ReferencedDictionary(call) is { } dictionary)
        {
            var owners = evaluator.InputOrigins(dictionary, state).DefaultIfEmpty(dictionary).ToImmutableHashSet();
            var values = StoredDictionaryValues(owners, state).ToImmutableHashSet();
            var evidence = values.Aggregate(QueryEvidence.Mapped, (known, value) => known & evaluator.Evaluate(value, state));
            if (call.Method.Name == "GetValueRefOrAddDefault")
            {
                foreach (var owner in owners)
                {
                    state.Forget(new EmptyCollection(owner));
                }

                if (call.Method.ReturnType.IsValueType)
                {
                    evidence = QueryEvidence.None;
                }
            }

            state.StoreDictionaryReference(call.Operation, evidence, owners, values);
            return true;
        }

        if (evaluator.ReferencedCollection(call) is not { } source)
        {
            return false;
        }

        state.StoreElement(call.Operation, evaluator.InputEvidence(source, state) & QueryEvidence.Mapped, evaluator.InputOrigins(source, state));
        return true;
    }

    private void ApplyInvocationEffects(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        evaluator.RememberBufferedInput(call, state);
        ApplyTextFormatting(call, state, exceptional);
        ApplyDirectDefaultComparer(call, state, exceptional);
        ApplyFrameworkHashing(call, state, exceptional);
        if (call.Method is { Name: "Equals", IsStatic: true, ContainingType.SpecialType: SpecialType.System_Object }
            && call.Argument(0) is { } left && call.Argument(1) is { } right)
        {
            ApplyObjectEquality(call.Operation, left, right, state, exceptional);
        }

        if (CapturesTupleInputs(call, state))
        {
            evaluator.CaptureTupleInputs(call, state);
        }

        if (evaluator.RecoversBackingArray(call.Method) && call.Argument(0) is { } memory
            && call.Argument(1) is { } segment && WrittenArgument(segment) is { } output)
        {
            state.AssignStorage(output, evaluator.Evaluate(memory, state), evaluator.Origins(memory, state));
        }

        if (evaluator.CollectionLookupOutput(call) is { } actual && WrittenArgument(actual) is { } element)
        {
            var origin = call.Receiver is IMethodReferenceOperation reference ? (IOperation)reference : call.Operation;
            state.AssignStorage(element, evaluator.InputEvidence(call.Source, state) & QueryEvidence.Mapped, ImmutableHashSet.Create(origin));
        }

        if (evaluator.SetsListCount(call.Method) && call.Argument(0) is { } list && call.Argument(1) is { } requestedCount
            && CountCanGrow(list, requestedCount.Value, state))
        {
            Invalidate(state, list, QueryEvidence.Both);
        }

        var convertsCollection = evaluator.IsCollectionConversion(call.Method);
        if (evaluator.Selector(call) is { } selector && call.Source is { } selectedFrom)
        {
            var targets = evaluator.CallableOrigins(selector, state);
            var indexed = IsIndexedSequence(selectedFrom, state);
            var identity = targets.Count > 0 && targets.All(target => IsIdentityProjection(target) || indexed && IsIdentityProjection(target, 1));
            var evidence = identity
                ? evaluator.InputEvidence(selectedFrom, state) : QueryEvidence.None;
            var origins = convertsCollection ? [] : evaluator.InputOrigins(selectedFrom, state).Add(call.Operation);
            state.Assign(call.Operation, evidence, origins);
        }

        if (evaluator.TaskCompletionSource(call) is { } task)
        {
            CompleteTasks(task, state, exceptional);
        }

        var waitsForAll = evaluator.IsWaitAll(call.Method);
        if ((waitsForAll || evaluator.IsWhenAll(call.Method)) && call.Argument(0) is { } tasks)
        {
            var members = evaluator.Origins(tasks, state);
            if (members.Count == 1)
            {
                state.RecordTaskGroup(call.Operation, state.GetTaskGroup(members.Single()));
                if (waitsForAll)
                {
                    CompleteTask(call.Operation, state, suppressThrowing: false, exceptional);
                }
            }
        }

        if (ApplyCollectionContains(call, state, exceptional))
        {
            return;
        }

        if (evaluator.UsesSequenceEqualFastPath(call.Method) && call.Source is { } first && call.SecondInput is { } second)
        {
            ApplySequenceEqual(call, first, second, state, exceptional);
            return;
        }

        var asyncTerminal = evaluator.IsAsyncSequenceTerminal(call.Method);
        var asyncEnumeration = asyncTerminal || (call.Method.Name == "MoveNextAsync" && evaluator.IsTaskExpression(call.Operation));
        var emptyDictionary = false;
        if (evaluator.UsesCollectionFastPath(call.Method) && call.Source is { } fastPathSource)
        {
            emptyDictionary = ApplyCollectionFastPath(call.Method, fastPathSource, state, exceptional, QueryValue.ReadsEnumeratedElements(call),
                QueryValue.AdvancesAtMostOnce(call), call.Argument("index"));
        }
        else if (evaluator.IsListRangeInsertion(call.Method) && call.Argument("collection") is { } collection)
        {
            if (call.Argument("index")?.Value.ConstantValue is not { HasValue: true, Value: int index }
                || (index >= 0 && (evaluator.KnownElementCount(call.Receiver) is not { } length || index <= length)))
            {
                ApplyCollectionFastPath(call.Method, collection, state, exceptional, readsElements: true, atMostOne: false);
            }
        }
        else
        {
            foreach (var source in evaluator.EnumerationSources(call))
            {
                ApplyDeferredEffects(source, state, asyncEnumeration ? null : exceptional, QueryValue.ReadsEnumeratedElements(call),
                    QueryValue.AdvancesAtMostOnce(call));
            }
        }

        ApplyStoredComparers(call, state, exceptional);
        UpdateSequentialCollectionState(call, state);
        if (evaluator.ReferencedDictionary(call) is { } lookup && call.Argument("key") is { } lookupKey)
        {
            ApplyStoredComparers(call.Operation, evaluator.InputOrigins(lookup, state), lookupKey, state, exceptional, bulk: false);
        }

        if (evaluator.ChunkRetrievalSource(call, state) is { } chunkSource)
        {
            RecordCopiedElements(call.Operation, [chunkSource], state);
        }

        if (evaluator.HasReferenceElements && call.Receiver is { } receiver)
        {
            var (writtenElement, writtenSequence) = evaluator.WrittenElements(call);
            RecordTransferredElements(receiver, writtenElement, writtenSequence, state);
        }

        if (evaluator.WrittenDictionaryKey(call) is { } key && call.Source is { } dictionary)
        {
            AddKey(dictionary, key, state);
            if (call.Argument(1) is { } value)
            {
                RecordDictionaryValues(dictionary, value, state, state);
            }
        }

        if (evaluator.CopiedCollectionSource(call) is { } copiedFrom)
        {
            RecordCopiedElements(call.Operation, [copiedFrom], state);
        }

        if (evaluator.RunsCallbackAsTask(call.Method))
        {
            var started = state.Copy();
            if (ApplyCallbackEffects(call, state, count: 1))
            {
                var result = state.Get(call.Operation);
                var origins = state.GetOrigins(call.Operation);
                state.Intersect(started);
                if (evaluator.HasTaskCallbackResult(call.Method))
                {
                    state.Assign(call.Operation, result, origins);
                }

                state.RecordAsyncCallbacks(call.Operation);
            }

            return;
        }

        if (call.Method.Name == "Invoke" && evaluator.IsSynchronousParallel(call.Method))
        {
            ApplyParallelInvoke(call, state, exceptional);
            return;
        }

        if (!asyncTerminal && (!evaluator.IsEagerCallbackApi(call.Method) || !evaluator.ExecutesCallbacksLocally(call, state)))
        {
            return;
        }

        var count = emptyDictionary ? 0 : evaluator.EagerCallbackCount(call);
        if (ApplyCallbackEffects(call, state, count, asyncTerminal ? null : exceptional) && asyncTerminal)
        {
            state.RecordAsyncCallbacks(call.Operation);
        }
    }

    private void ApplyDirectDefaultComparer(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Method.Name is not ("GetHashCode" or "Equals" or "Compare") || call.Argument(0) is not { } first)
        {
            return;
        }

        var methods = evaluator.DirectDefaultComparerMethods(call, first, state).ToArray();
        var second = call.Argument(1);
        if (methods.Length == 0 || HasNullValue(first, state) || (second is not null && HasNullValue(second, state)))
        {
            return;
        }

        var targets = methods.Select(method => (Target: (IOperation?)first,
            Callback: DefaultComparerTarget(method, ComparerOperand(first, method, state), second is null ? default : ComparerOperand(second, method, state), state)));
        ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
    }

    private void ApplyFrameworkHashing(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Method.Name is not ("Combine" or "Add") || !evaluator.HashesArguments(call.Method))
        {
            return;
        }

        var comparer = call.Method.Name == "Add" ? call.Argument(1) : null;
        var hashesWithDefault = evaluator.UsesDefaultComparer(comparer, state, equality: true);
        foreach (var parameter in call.Method.Parameters)
        {
            if (call.Argument(parameter.Ordinal) is not { } argument || argument == comparer || HasNullValue(argument, state))
            {
                continue;
            }

            var targets = hashesWithDefault ? evaluator.ArgumentHashMethods(argument, state).Select(method => (Target: (IOperation?)argument,
                Callback: DefaultComparerTarget(method, ComparerOperand(argument, method, state), default, state))) : [];
            if (comparer is not null)
            {
                var value = new QueryValue.CallbackArgument(evaluator.InputEvidence(argument, state), evaluator.InputOrigins(argument, state));
                var callback = new Callback([value], enumeratesResult: false, returnsResult: false);
                targets = targets.Concat(evaluator.ComparerCallbacks(evaluator.InputOrigins(comparer, state), state, equality: true,
                    hashesOnly: true, comparerContract: call.Parameter(comparer)?.Type)
                    .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method))));
            }

            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
    }

    private QueryValue.CallbackArgument ComparerOperand(IArgumentOperation argument, QueryValue.DefaultComparerCallback method, QueryState state) =>
        new(evaluator.InputEvidence(argument, state), method.Components.IsDefaultOrEmpty ? evaluator.InputOrigins(argument, state) : ImmutableHashSet.Create<IOperation>(argument));

    private bool HasNullValue(IOperation operation, QueryState state) => operation.ConstantValue is { HasValue: true, Value: null }
        || (evaluator.InputOrigins(operation, state) is { IsEmpty: false } origins
            && origins.All(origin => origin.ConstantValue is { HasValue: true, Value: null }));

    private void ApplyObjectEquality(IInvocationOperation call, IArgumentOperation left, IArgumentOperation right, QueryState state,
        QueryState? exceptional)
    {
        var leftOrigins = evaluator.InputOrigins(left, state);
        var rightOrigins = evaluator.InputOrigins(right, state);
        if (IsNull(leftOrigins) || IsNull(rightOrigins) || (leftOrigins.Count == 1 && leftOrigins.SetEquals(rightOrigins)))
        {
            return;
        }

        if (evaluator.ExactReceiverType(left.Value, state) is { } type && evaluator.ObjectEquals(type) is { } implementation)
        {
            if (type.SpecialType != SpecialType.None || implementation.IsImplicitlyDeclared
                || implementation.ContainingType.SpecialType == SpecialType.System_Object)
            {
                return;
            }

            if (evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
                && AnalyzeFunction(body, method, call, state, bindArguments: false, receiver: left, valueArguments: [right],
                    constructedMethod: implementation, exceptional: exceptional) is { } result)
            {
                state.ReplaceWith(result);
                return;
            }
        }

        InvalidateDynamicInput(left, state);
        InvalidateDynamicInput(right, state);

        static bool IsNull(ImmutableHashSet<IOperation> origins) =>
            !origins.IsEmpty && origins.All(origin => origin.ConstantValue is { HasValue: true, Value: null });
    }

    private void ApplyParallelInvoke(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Argument("actions") is not { } actions)
        {
            return;
        }

        var effects = evaluator.InputOrigins(actions, state).Select(group =>
        {
            var input = state.Copy();
            var members = group switch
            {
                IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues,
                ICollectionExpressionOperation collection => collection.Elements,
                _ => []
            };
            var callbacks = members.SelectMany(member => evaluator.CallableOrigins(member, input).DefaultIfEmpty()
                .Select(target => (Target: (IOperation?)target, Callback: default(Callback))));
            ApplyCallbackTargets(call.Operation, input, callbacks, members.Length == 1 ? 1 : null, exceptional);
            return input;
        });
        if (Merge(effects) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }

    private void RecordTransferredElements(IOperation destination, IOperation? element, IOperation? sequence, QueryState state)
    {
        var sources = sequence is not null ? MaterializedOrigins([sequence], state).ToImmutableHashSet() : ImmutableHashSet<IOperation>.Empty;
        if (element is not null)
        {
            sources = sources.Union(evaluator.ElementCollectionOrigins(element, state));
        }

        if (!sources.IsEmpty)
        {
            state.AddCopiedElements(evaluator.InputOrigins(destination, state), sources);
        }
    }

    private bool CountCanGrow(IArgumentOperation list, IOperation value, QueryState state)
    {
        if (value.ConstantValue is { HasValue: true, Value: int count } && count <= 0)
        {
            return false;
        }

        var bound = value is IBinaryOperation { OperatorMethod: null, RightOperand.ConstantValue: { HasValue: true, Value: int amount } } arithmetic
            && ((arithmetic.OperatorKind == BinaryOperatorKind.Subtract && amount >= 0)
                || (arithmetic.OperatorKind == BinaryOperatorKind.Add && amount <= 0)) ? arithmetic.LeftOperand : value;
        if (list.Value is not (ILocalReferenceOperation or IParameterReferenceOperation)
            || bound is not IPropertyReferenceOperation { Instance: { } source } property || !evaluator.IsListCount(property.Property))
        {
            return true;
        }

        var targets = evaluator.Origins(list, state);
        return targets.Count != 1 || !targets.SetEquals(evaluator.Origins(source, state));
    }

    private bool CapturesTupleInputs(QueryValue.InvocationTarget call, QueryState state) => evaluator.IsTupleIndex(call.Method)
        || evaluator.ProducesTupleElements(call.Method) && evaluator.ExecutesCallbacksLocally(call, state);

    private bool IsIndexedSequence(IOperation source, QueryState state)
    {
        var origins = evaluator.InputOrigins(source, state);
        return origins.Count > 0 && origins.All(origin => origin is IInvocationOperation call
            && (evaluator.IsTupleIndex(call.TargetMethod) || (functions.DeferredMethods.TryGetValue(call, out var methods)
                && methods.All(method => evaluator.IsTupleIndex(method.Method)))));
    }

    private bool IsIdentityProjection(IOperation target, int? tupleItem = null) => target switch
    {
        IFlowAnonymousFunctionOperation anonymous when functions.AnonymousOwners.TryGetValue(anonymous, out var owner) =>
            IdentitySelector.ReturnsElement(owner.GetAnonymousFunctionControlFlowGraph(anonymous, cancellationToken), anonymous.Symbol, tupleItem),
        IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local
            when LocalFunctionGraph(local.Method.OriginalDefinition) is { } function => IdentitySelector.ReturnsElement(function, local.Method.OriginalDefinition, tupleItem),
        _ => false
    };

    private bool ApplyCallbackEffects(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional = null)
    {
        var aggregates = evaluator.IsSupportedAggregate(call.Method);
        if (aggregates)
        {
            evaluator.StoreAggregateSeed(call, state);
        }

        var flattensElements = evaluator.IsFlatteningProjection(call.Method);
        var groupsElements = evaluator.IsDeferredGrouping(call.Method);
        var resultSelector = aggregates || flattensElements || groupsElements ? call.Argument("resultSelector") : null;
        var projectsGroups = groupsElements && resultSelector is not null;
        var callbacks = call.Operation.Arguments.Where(argument => argument != resultSelector && evaluator.IsCallbackParameter(call.Parameter(argument)));
        var convertsCollection = evaluator.IsCollectionConversion(call.Method);
        var projectsElements = evaluator.IsDeferredProjection(call.Method);
        var projectionSelector = projectsElements && !flattensElements ? call.Argument("resultSelector") : null;
        var createsKeyedCollection = evaluator.IsKeyedMaterialization(call.Method) || groupsElements;
        var valueSelector = createsKeyedCollection ? call.Argument("elementSelector") : null;
        var keySelector = createsKeyedCollection || evaluator.IsKeyedSetOperator(call.Method)
            ? call.Argument("keySelector") : evaluator.OrderingSelector(call);
        var keyStorage = new KeyedCollectionKeys(call.Operation);
        if (keySelector is not null)
        {
            state.Assign(keyStorage, QueryEvidence.Mapped, []);
        }

        var usesCallbackValues = convertsCollection || projectsElements || valueSelector is not null;
        var conversionSorting = QueryEvidence.None;
        if (convertsCollection || (projectsElements && call.Method.Name == "Select"))
        {
            conversionSorting = count is 0 ? QueryEvidence.Sorted : state.Get(call.Operation) & QueryEvidence.Sorted;
        }

        if (usesCallbackValues)
        {
            state.Assign(call.Operation, QueryEvidence.Mapped, []);
        }
        else if (createsKeyedCollection)
        {
            var groupOrigins = projectsGroups && call.Source is { } groupSource ? evaluator.InputOrigins(groupSource, state) : [];
            state.Assign(call.Operation, evaluator.InputEvidence(call.Source, state) & QueryEvidence.Mapped, groupOrigins);
        }

        var returnsResult = convertsCollection || (projectsElements && projectionSelector is null) || evaluator.HasTaskCallbackResult(call.Method);
        var invoked = count != 0 && ApplyCallbacks(call, state, callbacks, count, returnsResult, aggregates, exceptional,
            valueSelector ?? projectionSelector, keySelector);
        if (count != 0)
        {
            invoked |= ApplyComparers(call, state, exceptional);
        }

        if ((flattensElements || projectsGroups) && resultSelector is not null && count != 0)
        {
            var selection = (call.Operation, resultSelector);
            state.Assign(selection, state.Get(call.Operation), state.GetOrigins(call.Operation));
            state.Assign(call.Operation, QueryEvidence.Mapped, []);
            invoked |= ApplyCallbacks(call, state, [resultSelector], count, returnsResult: true, aggregates: false, exceptional);
            state.Forget(selection);
        }

        if (keySelector is not null && evaluator.HasReferenceElements)
        {
            state.Assign(keyStorage, state.Get(keyStorage), evaluator.ElementCollectionOrigins(state.GetOrigins(keyStorage), state));
        }

        if (usesCallbackValues || projectsGroups)
        {
            if (evaluator.HasReferenceElements)
            {
                state.RecordCopiedElements(call.Operation, evaluator.ElementCollectionOrigins(state.GetOrigins(call.Operation), state));
            }

            if (projectsElements)
            {
                conversionSorting &= evaluator.InputEvidence(call.Source, state);
            }

            var evidence = conversionSorting | (state.Get(call.Operation) & QueryEvidence.Mapped);
            state.Assign(call.Operation, evidence, ImmutableHashSet.Create<IOperation>(call.Operation));
        }
        else if (groupsElements && call.Source is { } source)
        {
            RecordCopiedElements(call.Operation, [source], state);
        }

        return aggregates && resultSelector is not null
            ? ApplyCallbacks(call, state, [resultSelector], count: 1, returnsResult: true, aggregates: false, exceptional) : invoked;
    }

    private bool ApplyCallbacks(QueryValue.InvocationTarget call, QueryState state, IEnumerable<IArgumentOperation> callbacks,
        int? count, bool returnsResult, bool aggregates, QueryState? exceptional, IArgumentOperation? valueSelector = null,
        IArgumentOperation? keySelector = null)
    {
        var targets = callbacks.SelectMany(argument =>
            {
                var callback = new Callback(evaluator.CallbackArguments(call, argument, state), evaluator.EnumeratesCallbackResult(call, argument),
                    returnsResult || argument == valueSelector, aggregates: aggregates, returnsKey: argument == keySelector,
                    preservesTaskResult: evaluator.IsTaskContinuation(call.Method) || evaluator.IsTaskFactoryStart(call.Method));
                return evaluator.CallableOrigins(argument, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
            });
        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }

    private bool ApplyComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, IOperation? selectedSource = null,
        IOperation? selectedSecond = null, ImmutableArray<QueryValue.CallbackArgument> comparedValues = default, int? count = null)
    {
        if (evaluator.SpanBinarySearchComparable(call) is { } comparable && call.Source is { } span)
        {
            var spanOrigins = evaluator.InputOrigins(span, state);
            if (spanOrigins.Count > 0 && spanOrigins.All(origin => evaluator.KnownElementCount(origin) == 0))
            {
                return false;
            }

            var comparison = new Callback([Element(span)], enumeratesResult: false, returnsResult: false);
            var comparisons = evaluator.SpanComparableCallbacks(call, comparable, state)
                .Select(target => (Target: (IOperation?)target.Operation, Callback: comparison.ForComparer(target.Method)));
            return ApplyCallbackTargets(call.Operation, state, comparisons, count, exceptional);
        }

        var comparers = call.Operation.Arguments.Where(argument => evaluator.UsesComparer(call, call.Parameter(argument))).ToArray();
        var defaultMethods = evaluator.DefaultComparerMethods(call, state).ToArray();
        if (comparers.Length == 0 && defaultMethods.Length == 0)
        {
            return false;
        }

        var arguments = comparedValues.IsDefault ? [] : comparedValues;
        var compareSpanHead = false;
        var compareSpanTail = true;
        var comparisonSource = selectedSource ?? call.Source;
        if (comparedValues.IsDefault && comparisonSource is { } source)
        {
            if (evaluator.KeyedEqualityType(call) is not null)
            {
                var keys = new KeyedCollectionKeys(call.Operation);
                var sources = evaluator.InputOrigins(source, state);
                var selected = call.Argument("keySelector") is not null;
                var origins = selected ? state.GetOrigins(keys) : evaluator.KeyOrigins(sources, state).ToImmutableHashSet();
                var evidence = selected ? state.Get(keys) : evaluator.KeyEvidence(sources, state);
                if (evaluator.KeyedSetSecondaryKeys(call) is { } secondary)
                {
                    origins = origins.Add(secondary);
                    evidence &= evaluator.InputEvidence(secondary, state);
                }

                if (!origins.IsEmpty)
                {
                    var key = new QueryValue.CallbackArgument(evidence, origins);
                    arguments = [key, key];
                }
            }
            else if (evaluator.OrderingSelector(call) is not null && new KeyedCollectionKeys(call.Operation) is var orderingKey
                && state.GetOrigins(orderingKey) is { IsEmpty: false } selectedKeys)
            {
                var key = new QueryValue.CallbackArgument(state.Get(orderingKey), selectedKeys);
                arguments = [key, key];
            }
            else if (evaluator.IsSpanComparison(call.Method) && call.SecondInput is { } compared)
            {
                var sequence = evaluator.HasSpanSecondOperand(call.Method);
                var sourceLength = evaluator.KnownElementCount(source);
                var otherLength = sequence ? evaluator.KnownElementCount(compared) : 1;
                var name = call.Method.Name;
                var comparesElements = (sourceLength, otherLength) switch
                {
                    (0, _) or (_, 0) => false,
                    (int length, int other) when name == "SequenceEqual" => length == other,
                    (int length, int other) when name is "StartsWith" or "EndsWith" => length >= other,
                    _ => true
                };
                var canSkipEqualStorage = sequence && name != "SequenceCompareTo" && call.Method.Parameters.Length == 2;
                if (!comparesElements || (canSkipEqualStorage && evaluator.AreSameSpan(source, compared)))
                {
                    return false;
                }

                arguments = [Element(source), sequence ? Element(compared) : Value(compared)];
            }
            else if (evaluator.IsSpanSearch(call.Method) && call.SecondInput is { } searchedSpanValue)
            {
                var pattern = evaluator.HasSpanSecondOperand(call.Method);
                var sourceLength = evaluator.KnownElementCount(source);
                var patternLength = pattern ? evaluator.KnownElementCount(searchedSpanValue) : 1;
                if (sourceLength == 0 || patternLength == 0 || (sourceLength is { } size && patternLength > size)
                    || (!pattern && comparers.Length == 0 && HasNullValue(searchedSpanValue, state)))
                {
                    return false;
                }

                compareSpanHead = call.Method.Parameters.Length == 2;
                compareSpanTail = !compareSpanHead || pattern && patternLength != 1;
                arguments = [Element(source), pattern ? Element(searchedSpanValue) : Value(searchedSpanValue)];
            }
            else if (evaluator.IsSequentialCollectionSearch(call.Method) && call.Argument(0) is { } searchedItem)
            {
                var populated = evaluator.InputOrigins(source, state).DefaultIfEmpty(source)
                    .Where(origin => state.Get(new EmptyCollection(origin)) != QueryEvidence.Both).ToImmutableHashSet();
                if (populated.IsEmpty || HasNullValue(searchedItem, state))
                {
                    return false;
                }

                arguments = [new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryEvidence.Mapped, populated), Value(searchedItem)];
            }
            else if (evaluator.IsDictionaryValueSearch(call.Method) && call.Argument(0) is { } searchedValue)
            {
                var values = StoredDictionaryValues(evaluator.InputOrigins(source, state).DefaultIfEmpty(source), state)
                    .Where(value => value.ConstantValue is not { HasValue: true, Value: null }).ToImmutableHashSet();
                if (values.IsEmpty || HasNullValue(searchedValue, state))
                {
                    return false;
                }

                arguments = [new QueryValue.CallbackArgument(QueryEvidence.None, values), Value(searchedValue)];
            }
            else if (call.Method.Name is "Contains" or "ContainsAsync" or "IndexOf" or "LastIndexOf" or "Remove" && call.SecondInput is { } searched)
            {
                arguments = [Element(source), Value(searched)];
            }
            else if (call.Method.Name is "SequenceEqual" or "SequenceEqualAsync" && (selectedSecond ?? call.SecondInput) is { } second)
            {
                arguments = [Element(source), Element(second)];
            }
            else if (call.Method.Name == "BinarySearch" && (call.Argument("item") ?? call.Argument("value")) is { } sought)
            {
                arguments = evaluator.IsMemoryExtension(call.Method) ? [Value(sought), Element(source)] : [Element(source), Value(sought)];
            }
            else
            {
                var selectors = new[] { call.Argument("keySelector"), call.Argument("outerKeySelector"), call.Argument("innerKeySelector") }
                    .OfType<IArgumentOperation>();
                if (selectors.All(selector => evaluator.CallableOrigins(selector, state) is { Count: > 0 } targets
                        && targets.All(target => IsIdentityProjection(target))))
                {
                    var sources = evaluator.EnumerationSources(call).Concat(evaluator.DeferredSecondarySources(call)).Append(source).ToImmutableHashSet();
                    var evidence = sources.Aggregate(QueryEvidence.Mapped, (known, input) => known & evaluator.InputEvidence(input, state));
                    var element = new QueryValue.CallbackArgument(evidence, sources);
                    arguments = [element, element];
                }
            }
        }

        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false);
        var targets = comparers.SelectMany(argument => evaluator.ComparerCallbacks(call, argument, state))
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
        if (arguments.Length == 2 && comparisonSource is { } receiver)
        {
            if (compareSpanHead)
            {
                targets = targets.Concat(DefaultComparerTargets(receiver, defaultMethods, arguments[1], arguments[0], state));
            }

            if (compareSpanTail)
            {
                targets = targets.Concat(DefaultComparerTargets(receiver, defaultMethods, arguments[0], arguments[1], state));
            }
        }

        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);

        QueryValue.CallbackArgument Element(IOperation sequence) =>
            new(evaluator.InputEvidence(sequence, state) & QueryEvidence.Mapped, ImmutableHashSet.Create(sequence));

        QueryValue.CallbackArgument Value(IOperation value) =>
            new(evaluator.InputEvidence(value, state), evaluator.InputOrigins(value, state));
    }

    private void ApplyConstructorComparers(IObjectCreationOperation creation, IOperation source, QueryState state, QueryState? exceptional)
    {
        var comparers = evaluator.CollectionConstructorComparers(creation, source, state).ToArray();
        var defaultMethods = evaluator.DefaultConstructorComparerMethods(creation, source, state).ToArray();
        if (comparers.Length == 0 && defaultMethods.Length == 0)
        {
            return;
        }

        var origins = evaluator.IsDictionary(creation.Type)
            ? evaluator.KeyOrigins(evaluator.InputOrigins(source, state), state).ToImmutableHashSet() : ImmutableHashSet.Create(source);
        var element = new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryEvidence.Mapped, origins);
        var callback = new Callback([element, element], enumeratesResult: false, returnsResult: false);
        var targets = comparers.Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)))
            .Concat(DefaultComparerTargets(source, defaultMethods, element, element, state));
        ApplyCallbackTargets(creation, state, targets, count: null, exceptional);
    }

    private void ApplyCollectionExpressionInsertion(ICollectionExpressionOperation collection, IOperation element, QueryState state,
        QueryState? exceptional)
    {
        var spread = (element as ISpreadOperation)?.Operand;
        var count = spread is null ? 1 : evaluator.KnownElementCount(spread);
        if (count == 0)
        {
            return;
        }

        ApplyStoredComparers(collection, ImmutableHashSet.Create<IOperation>(collection), spread ?? element, state, exceptional, bulk: count != 1);
        state.Forget(new EmptyCollection(collection));
        if (evaluator.HasReferenceElements)
        {
            RecordTransferredElements(collection, spread is null ? element : null, spread, state);
        }
    }

    private void ApplySourceCollectionInsertion(ICollectionExpressionOperation collection, IOperation element, QueryState state, QueryState? exceptional)
    {
        if (!functions.CollectionInsertions.TryGetValue(element, out var insertion))
        {
            insertion = evaluator.CollectionInsertionMethod(collection, element, cancellationToken);
            functions.CollectionInsertions.Add(element, insertion);
        }

        if (insertion is null || evaluator.SourceHelper(insertion, dispatchResolved: true) is null)
        {
            return;
        }

        var spread = (element as ISpreadOperation)?.Operand;
        var count = spread is null ? 1 : evaluator.KnownElementCount(spread);
        if (count == 0)
        {
            return;
        }

        var receiver = new QueryValue.CallbackArgument(QueryEvidence.None, ImmutableHashSet.Create<IOperation>(collection));
        var value = spread is null ? new QueryValue.CallbackArgument(evaluator.InputEvidence(element, state), evaluator.InputOrigins(element, state))
            : new QueryValue.CallbackArgument(evaluator.InputEvidence(spread, state) & QueryEvidence.Mapped, ImmutableHashSet.Create(spread));
        var arguments = insertion.IsExtensionMethod ? ImmutableArray.Create(receiver, value) : [value];
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false, sourceMethod: insertion,
            boundReceiver: insertion.IsStatic ? null : receiver);
        ApplyCallbackTargets(collection, state, [(element, callback)], count, exceptional);
    }

    private void ApplyCollectionBuilder(ICollectionExpressionOperation collection, QueryState state, QueryState? exceptional)
    {
        if (collection.ConstructMethod is not { IsStatic: true } factory || evaluator.SourceHelper(factory) is not { } method
            || SourceHelperGraph(method) is not { } body)
        {
            return;
        }

        ApplyTypeInitializer(factory.ContainingType, state, exceptional);
        state.ForgetSourceResult(collection);
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (AnalyzeFunction(body, method, collection, state, bindArguments: false, callback: callback, valueArguments: [collection],
            constructedMethod: factory, exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(collection, state.Get(collection), state.GetOrigins(collection));
        }
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> DefaultComparerTargets(IOperation source,
        IEnumerable<QueryValue.DefaultComparerCallback> methods, QueryValue.CallbackArgument receiver, QueryValue.CallbackArgument argument, QueryState state) =>
        methods.Select(method => (Target: (IOperation?)source, Callback: DefaultComparerTarget(method, receiver, argument, state)));

    private Callback DefaultComparerTarget(QueryValue.DefaultComparerCallback target, QueryValue.CallbackArgument receiver,
        QueryValue.CallbackArgument argument, QueryState state)
    {
        var operands = target.Method.Parameters.IsEmpty ? [] : ImmutableArray.Create(ComparerComponent(argument, target.Components, state));
        return new Callback(operands, enumeratesResult: false, returnsResult: false, sourceMethod: target.Method,
            boundReceiver: ComparerComponent(receiver, target.Components, state));
    }

    private QueryValue.CallbackArgument ComparerComponent(QueryValue.CallbackArgument argument,
        ImmutableArray<(int Index, ISymbol? Member)> components, QueryState state)
    {
        if (components.IsDefaultOrEmpty)
        {
            return argument;
        }

        foreach (var (index, member) in components)
        {
            var origins = ImmutableHashSet.CreateBuilder<IOperation>();
            var evidence = argument.Evidence;
            foreach (var value in argument.Origins)
            {
                if (member is not null)
                {
                    var slots = RecordMemberSlots(value, member, state);
                    foreach (var slot in slots)
                    {
                        origins.UnionWith(state.GetOrigins(slot));
                        evidence &= state.Get(slot);
                    }

                    if (slots.Count == 0)
                    {
                        evidence = QueryEvidence.None;
                    }
                }
                else if (TryTupleElement(value, index, state, out var componentEvidence, out var componentOrigins))
                {
                    origins.UnionWith(componentOrigins);
                    evidence &= componentEvidence;
                }
                else
                {
                    evidence = QueryEvidence.None;
                }
            }

            argument = new QueryValue.CallbackArgument(evidence, origins.ToImmutable());
        }

        return argument;
    }

    private List<ObjectMember> RecordMemberSlots(IOperation input, ISymbol member, QueryState state)
    {
        var result = new List<ObjectMember>();
        var pending = new Queue<IOperation>();
        var visited = new HashSet<IOperation>();
        pending.Enqueue(input);
        while (pending.Count > 0)
        {
            var value = pending.Dequeue();
            if (!visited.Add(value))
            {
                continue;
            }

            var argumentSlot = new ObjectMember(value, member.OriginalDefinition);
            if (value is IArgumentOperation && state.HasValue(argumentSlot))
            {
                result.Add(argumentSlot);
                continue;
            }

            var slots = MemberSlots(member, value, state).Where(slot => state.HasValue(slot)).ToArray();
            if (slots.Length > 0)
            {
                result.AddRange(slots);
                continue;
            }

            var sources = value switch
            {
                IArrayCreationOperation { Initializer: { } initializer } => ArrayElements(initializer),
                ICollectionExpressionOperation collection => collection.Elements,
                ISpreadOperation spread => [spread.Operand],
                _ => evaluator.InputOrigins(value, state).Concat(state.CopiedElementOrigins(value))
            };
            foreach (var source in sources)
            {
                pending.Enqueue(source);
            }
        }

        return result;
    }

    private void RecordCollectionState(IObjectCreationOperation creation, IOperation? source, QueryState state)
    {
        if (!evaluator.IsComparerCollection(creation.Type) && !evaluator.IsSequentialCollection(creation.Type))
        {
            return;
        }

        state.Assign(new EmptyCollection(creation), source is null || evaluator.KnownElementCount(source) == 0
            ? QueryEvidence.Both : QueryEvidence.None, []);
        foreach (var argument in evaluator.CollectionComparerArguments(creation))
        {
            Assign(state, new CollectionComparer(creation, evaluator.IsEqualityComparer(argument.Parameter)), argument);
        }
    }

    private void UpdateSequentialCollectionState(QueryValue.InvocationTarget call, QueryState state)
    {
        if (call.Receiver is not { } receiver || !evaluator.IsSequentialCollection(call.Method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(receiver, state);
        if (call.Method.Name == "Clear" && owners.Count == 1)
        {
            var owner = owners.Single();
            state.Assign(new EmptyCollection(owner), QueryEvidence.Both, []);
            state.RecordCopiedElements(owner, []);
        }
        else if (evaluator.IsQueueStackInsertion(call.Method) || evaluator.IsLinkedListInsertion(call.Method))
        {
            foreach (var owner in owners)
            {
                state.Forget(new EmptyCollection(owner));
            }
        }
    }

    private void ApplyStoredComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Receiver is not { } receiver || !evaluator.IsComparerCollection(call.Method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(receiver, state);
        if (call.Method.Name == "Clear" && owners.Count == 1)
        {
            var owner = owners.Single();
            state.Assign(new EmptyCollection(owner), QueryEvidence.Both, []);
            state.Forget(new KeyedCollectionKeys(owner));
            if (evaluator.IsDictionary(call.Method.ContainingType))
            {
                state.Assign(new DictionaryValues(owner), QueryEvidence.None, []);
            }
            return;
        }

        if (!evaluator.UsesStoredComparer(call.Method) || call.Argument(0) is not { } value)
        {
            return;
        }

        var bulk = evaluator.IsBulkSetOperation(call.Method);
        if (bulk && evaluator.KnownElementCount(value) == 0)
        {
            return;
        }

        if (call.Method.Name == "Overlaps")
        {
            owners = owners.Where(owner => state.Get(new EmptyCollection(owner)) != QueryEvidence.Both).ToImmutableHashSet();
        }

        ApplyStoredComparers(call.Operation, owners, value, state, exceptional, bulk);

        if (call.Method.Name is "Add" or "TryAdd" or "UnionWith" or "SymmetricExceptWith")
        {
            foreach (var owner in owners)
            {
                state.Forget(new EmptyCollection(owner));
                if (value.Value.Type is INamedTypeSymbol { IsTupleType: true })
                {
                    var keys = new KeyedCollectionKeys(owner);
                    state.Assign(keys, QueryEvidence.Mapped, state.GetOrigins(keys).Add(value));
                }
            }
        }
    }

    private IEnumerable<IOperation> StoredDictionaryValues(IEnumerable<IOperation> owners, QueryState state) =>
        owners.SelectMany(owner => state.HasValue(new DictionaryValues(owner)) ? state.GetOrigins(new DictionaryValues(owner)) : [owner]);

    private void RecordDictionaryValues(IOperation owner, IOperation value, QueryState state, QueryState input)
    {
        var origins = evaluator.InputOrigins(value, input);
        foreach (var dictionary in evaluator.InputOrigins(owner, input))
        {
            var slot = new DictionaryValues(dictionary);
            state.Assign(slot, QueryEvidence.None, state.GetOrigins(slot).Union(origins));
        }
    }

    private void ApplyDictionaryIndexerComparers(IPropertyReferenceOperation property, QueryState state, QueryState? exceptional, bool writes = false)
    {
        if (property is not { Instance: { } receiver, Property.IsIndexer: true, Arguments.Length: 1 }
            || !evaluator.IsDictionary(property.Property.ContainingType))
        {
            return;
        }

        var key = property.Arguments[0];
        var owners = evaluator.InputOrigins(receiver, state);
        ApplyStoredComparers(property, owners, key, state, exceptional, bulk: false);
        if (writes)
        {
            AddKey(receiver, key, state);
            foreach (var owner in owners)
            {
                state.Forget(new EmptyCollection(owner));
            }
        }
    }

    private bool ApplyCollectionContains(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.UsesCollectionContains(call.Method) || call.Source is not { } source || call.SecondInput is not { } value)
        {
            return false;
        }

        var bufferedSources = new HashSet<IOperation>();
        state.ReplaceWith(Merge(evaluator.InputOrigins(source, state).DefaultIfEmpty(source).Select(receiver => Analyze(receiver, state.Copy()))));
        return true;

        QueryState Analyze(IOperation receiver, QueryState input)
        {
            if (evaluator.HasBufferedInput(receiver, input))
            {
                if (bufferedSources.Add(receiver))
                {
                    var sources = QueryValue.GetBufferedInput(receiver, input);
                    input.ReplaceWith(Merge(sources.Select(origin => Analyze(origin, input.Copy()))));
                    bufferedSources.Remove(receiver);
                }

                return input;
            }

            if (evaluator.IsSet(receiver.Type) && (receiver is IObjectCreationOperation
                || receiver is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)))
            {
                ApplyStoredComparers(call.Operation, ImmutableHashSet.Create(receiver), value, input, exceptional, bulk: false);
                return input;
            }

            var implementation = evaluator.CollectionContainsImplementation(receiver, call.Method, input);
            if (evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body)
            {
                return AnalyzeFunction(body, method, call.Operation, input, bindArguments: false, receiver: receiver,
                    valueArguments: [value], constructedMethod: implementation, exceptional: exceptional) ?? input;
            }

            if (implementation is null)
            {
                ApplyDeferredEffects([receiver], input, exceptional, call.Method.Parameters[0].Type);
            }

            ApplyComparers(call, input, exceptional, receiver);
            return input;
        }
    }

    private void ApplyStoredComparers(IOperation call, ImmutableHashSet<IOperation> owners, IOperation value, QueryState state,
        QueryState? exceptional, bool bulk)
    {
        var candidate = new QueryValue.CallbackArgument(evaluator.InputEvidence(value, state) & QueryEvidence.Mapped,
            evaluator.InputOrigins(value, state));
        ApplyCallbackTargets(call, state, owners.SelectMany(Callbacks), count: null, exceptional);

        IEnumerable<(IOperation? Target, Callback Callback)> Callbacks(IOperation owner)
        {
            var compare = bulk || state.Get(new EmptyCollection(owner)) != QueryEvidence.Both;
            var entries = evaluator.IsDictionary(owner.Type) ? evaluator.KeyOrigins([owner], state).ToImmutableHashSet() : ImmutableHashSet.Create(owner);
            var item = new QueryValue.CallbackArgument(candidate.Evidence, candidate.Origins.Union(entries));
            var callback = new Callback([item, item], enumeratesResult: false, returnsResult: false);
            var equality = evaluator.ComparerCallbacks(state.GetOrigins(new CollectionComparer(owner, equality: true)), state, equality: true,
                hashesOnly: !compare);
            var explicitCallbacks = compare ? equality.Concat(evaluator.ComparerCallbacks(
                state.GetOrigins(new CollectionComparer(owner, equality: false)), state, equality: false)) : equality;
            foreach (var target in explicitCallbacks)
            {
                yield return (target.Operation, callback.ForComparer(target.Method));
            }

            foreach (var target in evaluator.DefaultCollectionComparerMethods(owner, state, compare))
            {
                var method = target.Method;
                var equalityMethod = method.Name == "Equals" || method.ExplicitInterfaceImplementations.Any(member => member.Name == "Equals");
                var key = target.Components.IsDefaultOrEmpty ? candidate
                    : new QueryValue.CallbackArgument(candidate.Evidence, ImmutableHashSet.Create(value));
                var stored = target.Components.IsDefaultOrEmpty ? entries : state.GetOrigins(new KeyedCollectionKeys(owner));
                if (!target.Components.IsDefaultOrEmpty && owner is IObjectCreationOperation creation
                    && evaluator.CollectionConstructorSource(creation) is { } initial)
                {
                    stored = stored.Add(initial);
                }

                var incumbent = new QueryValue.CallbackArgument(candidate.Evidence, stored);
                yield return (owner, DefaultComparerTarget(target, equalityMethod ? incumbent : key, equalityMethod ? key : incumbent, state));
            }
        }
    }

    private bool ApplyCallbackTargets(IOperation call, QueryState state,
        IEnumerable<(IOperation? Target, Callback Callback)> callbacks, int? count, QueryState? exceptional)
    {
        var targets = callbacks.ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        var possible = Invoke(state, initial: true) ?? state.Copy();
        if (count is null)
        {
            possible.Intersect(state);
        }

        if (count != 1)
        {
            while (Invoke(possible, initial: false) is { } next)
            {
                cancellationToken.ThrowIfCancellationRequested();
                next.Intersect(possible);
                if (next.SameAs(possible))
                {
                    break;
                }

                possible = next;
            }
        }

        state.ReplaceWith(possible);
        return true;

        QueryState? Invoke(QueryState input, bool initial) => Merge(targets.Select(target =>
        {
            var callback = target.Callback.ForInvocation(initial);
            return (target.Target is { } operation ? AnalyzeCallbackTarget(operation, call, input, callback, exceptional) : null)
                ?? UnknownCallback(call, input, callback);
        }));
    }

    private QueryState? AnalyzeCallbackTarget(IOperation operation, IOperation call, QueryState state, Callback callback, QueryState? exceptional)
    {
        if (callback.SourceMethod is not { } implementation)
        {
            return AnalyzeDelegateTarget(operation, call, state, bindArguments: false, callback: callback, exceptional: exceptional);
        }

        return evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body
            ? AnalyzeFunction(body, method, call, state, bindArguments: false, callback: callback,
                receiver: callback.BoundReceiver is null ? operation : null, constructedMethod: implementation, exceptional: exceptional)
            : null;
    }

    private QueryState UnknownCallback(IOperation call, QueryState input, Callback callback)
    {
        var unknown = input.Copy();
        if (evaluator.HasReferenceElements && !callback.Arguments.IsDefaultOrEmpty)
        {
            var origins = callback.Arguments.SelectMany(argument => argument.Origins);
            unknown.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, unknown));
        }

        if (callback.Aggregates || callback.ReturnsResult)
        {
            unknown.Assign(call, QueryEvidence.None, unknown.GetOrigins(call));
        }

        if (callback.ReturnsKey)
        {
            var storage = new KeyedCollectionKeys(call);
            unknown.Assign(storage, QueryEvidence.None, unknown.GetOrigins(storage));
        }

        return unknown;
    }

    private QueryState? AnalyzeFunction(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        bool enumerate = false, bool bindArguments = true, Callback callback = default, IOperation? receiver = null,
        ImmutableArray<IOperation?> valueArguments = default, IMethodSymbol? constructedMethod = null, QueryState? exceptional = null,
        Action<QueryState>? onEscape = null)
    {
        var boundEvaluator = evaluator.WithMethodBinding(constructedMethod);
        var declaration = function.OriginalOperation.Syntax;
        var deferred = call is IInvocationOperation && IsIteratorBody(declaration);
        var arguments = bindArguments ? CallArguments(call) : [];
        var receiverSlot = (call, InstanceReferenceKind.ContainingTypeInstance);
        if (callback.BoundReceiver is { } boundReceiver)
        {
            state = state.Copy();
            state.Assign(receiverSlot, boundReceiver.Evidence, boundReceiver.Origins);
        }
        else if (receiver is not null)
        {
            state = state.Copy();
            state.Assign(receiverSlot, evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
        }

        enumerate |= deferred && callback.EnumeratesResult;
        if (deferred && !enumerate && call is IInvocationOperation invocation)
        {
            var captured = state.Copy();
            if (!bindArguments)
            {
                return captured;
            }

            functions.RegisterIterator(invocation, function, method, boundEvaluator);
            captured.Assign(call, QueryEvidence.Both, ImmutableHashSet.Create<IOperation>(call));
            foreach (var argument in arguments)
            {
                if (argument.Parameter is { Ordinal: var index } && index < method.Parameters.Length)
                {
                    Assign(captured, (call, method.Parameters[index]), argument);
                }
            }

            return captured;
        }

        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = state.Copy();
            if (state.HasValue(receiverSlot))
            {
                entry.AssignReceiver(function, state.Get(receiverSlot), state.GetOrigins(receiverSlot));
            }

            if (!bindArguments)
            {
                foreach (var parameter in method.Parameters)
                {
                    entry.UnbindStorage(parameter);
                    if (!callback.Arguments.IsDefault && parameter.Ordinal < callback.Arguments.Length)
                    {
                        var argument = callback.Arguments[parameter.Ordinal];
                        if (callback.Aggregates && parameter.Ordinal == 0 && !callback.IsInitialInvocation)
                        {
                            entry.Assign(parameter, state.Get(call), state.GetOrigins(call));
                        }
                        else
                        {
                            entry.Assign(parameter, callback.IsInitialInvocation ? argument.InitialEvidence : argument.Evidence, argument.Origins);
                        }
                    }
                    else
                    {
                        entry.Assign(parameter, QueryEvidence.None, []);
                    }
                }
            }

            foreach (var argument in arguments)
            {
                if (argument.Parameter is { Ordinal: var index } && index < method.Parameters.Length)
                {
                    var parameter = method.Parameters[index];
                    if (enumerate)
                    {
                        entry.Assign(parameter, state.Get((call, parameter)), state.GetOrigins((call, parameter)));
                    }
                    else if (parameter.RefKind is RefKind.Ref or RefKind.Out && StorageLocations(argument.Value, state) is { Count: > 0 } locations)
                    {
                        entry.BindStorageTargets(parameter, locations);
                    }
                    else
                    {
                        entry.UnbindStorage(parameter);
                        if (parameter.RefKind == RefKind.Out)
                        {
                            entry.Forget(parameter);
                            continue;
                        }

                        Assign(entry, parameter, parameter.RefKind == RefKind.Ref ? argument.Value : argument);
                        if (parameter.RefKind == RefKind.None && UsesValueMemberStorage(parameter.Type))
                        {
                            entry.CopyMemberValues([argument], parameter, state);
                        }
                    }
                }
            }

            if (!valueArguments.IsDefaultOrEmpty)
            {
                var position = method.Parameters.Length - valueArguments.Length;
                foreach (var value in valueArguments)
                {
                    var parameter = method.Parameters[position++];
                    entry.UnbindStorage(parameter);
                    if (value is null)
                    {
                        entry.Forget(parameter);
                    }
                    else
                    {
                        Assign(entry, parameter, value);
                    }
                }
            }

            if (method.MethodKind == MethodKind.Constructor && state.HasValue(receiverSlot)
                && declaration is not ConstructorDeclarationSyntax { Initializer.RawKind: (int)SyntaxKind.ThisConstructorInitializer }
                && !(method.ContainingType.IsRecord && method.Parameters.Length == 1
                    && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType)))
            {
                var instance = new QueryValue.CallbackArgument(state.Get(receiverSlot), state.GetOrigins(receiverSlot));
                if (AnalyzeInstanceInitializers(method.ContainingType, boundEvaluator, entry, instance, exceptional) is not { } initialized)
                {
                    return null;
                }

                entry = initialized;
            }

            var observed = enumerate ? state.Copy() : null;
            var deferredCompletion = method.IsAsync && call is IInvocationOperation asyncCall
                && (callback.PreservesTaskResult || !evaluator.IsAwaited(asyncCall));
            var trackTaskFault = method.IsAsync && !method.ReturnsVoid && call is IInvocationOperation && !enumerate && !callback.PreservesTaskResult;
            var possibleCompletion = deferredCompletion && !enumerate ? state.Copy() : null;
            var returnsReference = method.ReturnsByRef || method.ReturnsByRefReadonly;
            var result = new QueryFlow(function, boundEvaluator, cancellationToken, functions)
                .AnalyzeRegion(function.Root, entry, observed ?? possibleCompletion, returnsReference: returnsReference,
                    consumeReturnedSequences: callback.EnumeratesResult,
                    captureExceptions: trackTaskFault || onEscape is not null || (exceptional is not null && !method.IsAsync));
            if (result.EscapedException is { } escaped)
            {
                if (!method.IsAsync)
                {
                    exceptional?.Intersect(escaped);
                }

                onEscape?.Invoke(escaped);
            }
            var completion = result.Completed;
            if (observed is not null)
            {
                var evidence = result.Returns ?? QueryEvidence.Both;
                if (!ReadQueries.PreservesIteratorOrder(function.OriginalOperation, cancellationToken))
                {
                    evidence &= QueryEvidence.Mapped;
                }

                observed.Assign(call, evidence, ImmutableHashSet.Create<IOperation>(call));
                observed.RecordCopiedElements(call, result.Origins);
                return observed;
            }
            if (deferredCompletion)
            {
                var possible = state.Copy();
                possible.Intersect(completion ?? new QueryState());
                if (!callback.PreservesTaskResult)
                {
                    possible.RecordCompletion(call, state, completion, possibleCompletion, trackTaskFault ? result.EscapedException : null);
                }

                completion = possible;
            }
            else if (trackTaskFault && result.EscapedException is { } faulted)
            {
                completion ??= state.Copy();
                completion.RecordCompletion(call, state, completed: null, observed: null, faulted);
            }

            if (callback.ReturnsKey && completion is not null)
            {
                completion.Assign(new KeyedCollectionKeys(call), result.Returns ?? QueryEvidence.None, result.Origins);
            }

            if ((bindArguments || callback.ReturnsResult || callback.Aggregates) && completion is not null)
            {
                completion.Assign(call, result.Returns ?? QueryEvidence.None, result.Origins);
                if (bindArguments && !method.IsAsync && evaluator.IsTaskExpression(call) && result.Origins.Any(evaluator.IsTaskExpression))
                {
                    completion.RecordForwardedTask(call);
                }

                if (returnsReference)
                {
                    completion.BindStorageTargets(call, result.Storage);
                }
            }

            return completion;
        }
        finally
        {
            functions.Active.Remove(method);
        }
    }

    private static bool IsIteratorBody(SyntaxNode declaration) => declaration.DescendantNodes(node => node == declaration
        || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<YieldStatementSyntax>().Any();

    private void ApplySequenceEqual(QueryValue.InvocationTarget call, IOperation first, IOperation second, QueryState state, QueryState? exceptional)
    {
        var firstOrigins = evaluator.InputOrigins(first, state).DefaultIfEmpty(first);
        var secondOrigins = evaluator.InputOrigins(second, state).DefaultIfEmpty(second);
        var paths = firstOrigins.SelectMany(left => secondOrigins.Select(right => Compare(left, right)));
        state.ReplaceWith(Merge(paths));

        QueryState Compare(IOperation left, IOperation right)
        {
            var input = state.Copy();
            if (left.ConstantValue is { HasValue: true, Value: null } || right.ConstantValue is { HasValue: true, Value: null })
            {
                return input;
            }

            var (leftCount, leftItem) = evaluator.CollectionFastPath(left, call.Method, input);
            var (rightCount, rightItem) = evaluator.CollectionFastPath(right, call.Method, input);
            var leftArray = left.Type is IArrayTypeSymbol { IsSZArray: true };
            var rightArray = right.Type is IArrayTypeSymbol { IsSZArray: true };
            if ((leftCount is not null || leftArray) && (rightCount is not null || rightArray))
            {
                var measured = ReadCount(leftCount, left, input, out var leftSize);
                if (measured is null || ReadCount(rightCount, right, measured, out var rightSize) is not { } counted)
                {
                    return input;
                }

                if (leftSize is not null && rightSize is not null && leftSize != rightSize)
                {
                    return counted;
                }

                if ((leftItem is not null || leftArray) && (rightItem is not null || rightArray))
                {
                    var indexed = ReadCount(leftCount, left, counted, out var indexedSize);
                    return indexed is null ? counted : CompareByIndex(left, right, leftItem, rightItem, indexed, indexedSize ?? leftSize ?? rightSize);
                }

                input = counted;
            }

            ApplyDeferredEffects([left], input, exceptional, call.Method.Parameters[0].Type);
            ApplyDeferredEffects([right], input, exceptional, call.Method.Parameters[1].Type);
            ApplyComparers(call, input, exceptional, left, right);
            return input;
        }

        QueryState? ReadCount(IMethodSymbol? getter, IOperation receiver, QueryState input, out int? size)
        {
            size = evaluator.KnownElementCount(receiver);
            if (getter is null)
            {
                return input;
            }

            var measured = ReadCollectionAccessor(getter, receiver, input, exceptional, returnsResult: true, out var sizes);
            var constant = Integer(sizes.FirstOrDefault());
            if (constant is { } known && sizes.All(origin => Integer(origin) == known))
            {
                size = known;
            }

            return measured;
        }

        QueryState CompareByIndex(IOperation left, IOperation right, IMethodSymbol? leftItem, IMethodSymbol? rightItem, QueryState input, int? size)
        {
            if (size is <= 0 || CompareNext(input) is not { } compared)
            {
                return input;
            }

            if (size is null)
            {
                compared.Intersect(input);
            }

            for (var index = 1; (size is null || index < size) && CompareNext(compared) is { } next; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                next.Intersect(compared);
                if (next.SameAs(compared))
                {
                    break;
                }

                compared = next;
            }

            return compared;

            QueryState? CompareNext(QueryState entry)
            {
                var path = ReadItem(leftItem, left, entry.Copy(), out var leftValue);
                if (path is null || ReadItem(rightItem, right, path, out var rightValue) is not { } pair)
                {
                    return null;
                }

                ApplyComparers(call, pair, exceptional, left, right, [leftValue, rightValue], count: 1);
                return pair;
            }
        }

        QueryState? ReadItem(IMethodSymbol? getter, IOperation receiver, QueryState input, out QueryValue.CallbackArgument value)
        {
            ImmutableHashSet<IOperation> origins = [];
            var read = getter is null ? input : ReadCollectionAccessor(getter, receiver, input, exceptional, returnsResult: true, out origins);
            value = new QueryValue.CallbackArgument(evaluator.InputEvidence(receiver, input) & QueryEvidence.Mapped,
                origins.IsEmpty ? ImmutableHashSet.Create(receiver) : origins);
            return read;
        }
    }

    private bool ApplyCollectionFastPath(IMethodSymbol operation, IOperation source, QueryState state, QueryState? exceptional,
        bool readsElements, bool atMostOne, IArgumentOperation? index = null, bool buffersSource = false)
    {
        var (offset, fromEnd) = IndexArgument(index?.Value);
        var needsCount = operation.Name != "ElementAt" || fromEnd is not false;
        var countsBeforeEnumerating = evaluator.CountsBeforeConstructorEnumeration(operation) || evaluator.IsEnumerableToDictionary(operation);
        var skipsEmptySource = evaluator.DictionarySkipsEmptySource(operation);
        var mayEnumerate = false;
        var inputType = (source as IArgumentOperation)?.Parameter?.Type ?? operation.Parameters[0].Type;
        var origins = evaluator.InputOrigins(source, state);
        var terminal = !buffersSource && !origins.OfType<IInvocationOperation>()
            .Any(call => !evaluator.HasBufferedInput(call, state) && evaluator.IsDeferredCallbackApi(call.TargetMethod))
            ? operation : null;
        var paths = origins.DefaultIfEmpty(source).Select(Analyze);
        state.ReplaceWith(Merge(paths));
        return skipsEmptySource && !mayEnumerate;

        QueryState Analyze(IOperation origin)
        {
            var input = state.Copy();
            var (count, access) = evaluator.CollectionFastPath(origin, operation, input, buffersSource);
            if (count is not null || access is not null)
            {
                ImmutableHashSet<IOperation> sizes = [];
                var measured = count is not null && needsCount
                    ? ReadCollectionAccessor(count, origin, input, exceptional, returnsResult: access is not null || skipsEmptySource, out sizes) : input;
                if (measured is not null)
                {
                    if (countsBeforeEnumerating && (!skipsEmptySource || sizes.IsEmpty || sizes.Any(size => Integer(size) != 0)))
                    {
                        mayEnumerate = true;
                        ApplyDeferredEffects([origin], measured, exceptional, inputType, readsElements, atMostOne);
                    }

                    var proceeds = operation.Name == "ElementAt" || sizes.IsEmpty || sizes.Any(CanAccess);
                    return access is not null && proceeds
                        ? ReadCollectionAccessor(access, origin, measured, exceptional, returnsResult: false, out _, index) ?? measured : measured;
                }
            }
            else if (operation.Name != "TryGetNonEnumeratedCount" || evaluator.HasBufferedInput(origin, input))
            {
                mayEnumerate = true;
                ApplyDeferredEffects([origin], input, exceptional, inputType, readsElements, atMostOne, terminal);
            }

            return input;
        }

        bool CanAccess(IOperation size)
        {
            if (size.ConstantValue is not { HasValue: true, Value: int length })
            {
                return true;
            }

            return operation.Name switch
            {
                "Single" or "SingleOrDefault" => length == 1,
                "ElementAtOrDefault" when offset is { } position && fromEnd is { } end => (uint)(end ? length - position : position) < (uint)length,
                _ => length > 0
            };
        }

    }

    private QueryState? ReadCollectionAccessor(IMethodSymbol implementation, IOperation receiver, QueryState input, QueryState? exceptional,
        bool returnsResult, out ImmutableHashSet<IOperation> origins, IArgumentOperation? index = null)
    {
        origins = [];
        if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not { } method || SourceHelperGraph(method) is not { } body)
        {
            return input;
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
        var arguments = implementation.AssociatedSymbol is IPropertySymbol { IsIndexer: true } && index?.Value.Type?.SpecialType == SpecialType.System_Int32
            ? ImmutableArray.Create<IOperation?>(index) : [];
        var result = AnalyzeFunction(body, method, token, input, bindArguments: false, callback: callback, receiver: receiver,
            valueArguments: arguments, constructedMethod: implementation, exceptional: exceptional);
        if (returnsResult && result is not null)
        {
            origins = result.GetOrigins(token);
            result.Forget(token);
        }

        return result;
    }

    private static (int? Offset, bool? FromEnd) IndexArgument(IOperation? index) => index switch
    {
        { Type.SpecialType: SpecialType.System_Int32 } => (Integer(index), false),
        IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat } end => (Integer(end.Operand), true),
        IConversionOperation conversion when conversion.Operand.Type?.SpecialType == SpecialType.System_Int32 => (Integer(conversion.Operand), false),
        IInvocationOperation { TargetMethod.Name: "FromStart" or "FromEnd" } factory =>
            (Integer(factory.Arguments[0].Value), factory.TargetMethod.Name == "FromEnd"),
        IObjectCreationOperation creation => (Integer(creation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value),
            creation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "fromEnd")?.Value.ConstantValue is { HasValue: true, Value: bool end }
                ? end : null),
        IPropertyReferenceOperation { Property.Name: "Start" or "End" } bound => (0, bound.Property.Name == "End"),
        _ => (null, null)
    };

    private static int? Integer(IOperation? operation) => operation?.ConstantValue is { HasValue: true, Value: int value } ? value : null;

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
            if (input.Get(initialized) == QueryEvidence.Both)
            {
                input.Assign(property, input.Get(value), input.GetOrigins(value));
                return input;
            }

            QueryState? evaluated = null;
            if (input.GetOrigins(factory) is { IsEmpty: false } targets)
            {
                var callback = new Callback([], enumeratesResult: false, returnsResult: true);
                evaluated = Merge(targets.Select(target => AnalyzeDelegateTarget(target, property, input, bindArguments: false,
                    callback: callback, exceptional: exceptional)).OfType<QueryState>());
            }
            else if (input.HasValue(factory) && origin is IObjectCreationOperation { Type: INamedTypeSymbol lazyType } creation
                && evaluator.LazyFactory(creation) is null && evaluator.ResolveBoundNamedType(lazyType).TypeArguments[0] is INamedTypeSymbol activated)
            {
                evaluated = AnalyzeDefaultConstruction(activated, property, input, exceptional);
                if (evaluated is not null)
                {
                    evaluated.Assign(property, QueryEvidence.None, ImmutableHashSet.Create<IOperation>(property));
                }
            }

            if (evaluated is null)
            {
                return input;
            }

            evaluated.Assign(value, evaluated.Get(property), evaluated.GetOrigins(property));
            evaluated.Assign(initialized, QueryEvidence.Both, []);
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

    private void ApplyDeferredEffects(IOperation source, QueryState state, QueryState? exceptional, bool readsElements = true, bool atMostOne = false) =>
        ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional,
            source is IArgumentOperation argument ? argument.Parameter?.Type : source.Type, readsElements, atMostOne);

    private void ApplyDeferredEffects(IEnumerable<IOperation> origins, QueryState state, QueryState? exceptional = null, ITypeSymbol? inputType = null,
        bool readsElements = true, bool atMostOne = false, IMethodSymbol? terminal = null)
    {
        var pending = new Queue<IOperation>(origins.Where(IsDeferredOrigin));
        readsElements |= pending.OfType<IInvocationOperation>().Any(invocation => evaluator.DeferredReadsEnumeratedElements(invocation.TargetMethod));
        var singleAdvance = atMostOne && pending.All(origin => origin is IObjectCreationOperation);
        var visited = new HashSet<IOperation>();
        while (pending.Count > 0)
        {
            VisitOperation(pending.Dequeue(), terminal);
        }

        static bool IsDeferredOrigin(IOperation origin) => origin is IInvocationOperation or IObjectCreationOperation;

        void VisitOperation(IOperation origin, IMethodSymbol? consumer = null)
        {
            if (!visited.Add(origin))
            {
                return;
            }

            if (origin is IObjectCreationOperation { Type: INamedTypeSymbol type } creation)
            {
                if (evaluator.EnumerationImplementation(type, inputType) is { } implementation
                    && evaluator.SourceHelper(implementation, dispatchResolved: true) is { } method && SourceHelperGraph(method) is { } body)
                {
                    var iterator = IsIteratorBody(body.OriginalOperation.Syntax);
                    var callback = new Callback([], enumeratesResult: false, returnsResult: !iterator);
                    var token = body.OriginalOperation;
                    if (AnalyzeFunction(body, method, token, state, enumerate: iterator, bindArguments: false, callback: callback,
                        receiver: creation, constructedMethod: implementation, exceptional: exceptional) is { } effects)
                    {
                        state.ReplaceWith(effects);
                        foreach (var result in state.GetOrigins(token))
                        {
                            if (result is IInvocationOperation)
                            {
                                VisitOperation(result);
                            }
                            else if (result is IObjectCreationOperation { Type: INamedTypeSymbol enumeratorType } enumerator
                                && evaluator.EnumeratorAdvance(enumeratorType) is { } advance)
                            {
                                var current = readsElements ? evaluator.EnumeratorCurrent(enumeratorType, implementation.ReturnType as INamedTypeSymbol) : null;
                                ApplyEnumerationCursor(enumerator, enumeratorType, advance, current, state, exceptional, singleAdvance);
                            }
                        }

                        state.Forget(token);
                    }
                }

                return;
            }

            var call = (IInvocationOperation)origin;
            Visit(new QueryValue.InvocationTarget(call), consumer);
            if (functions.DeferredMethods.TryGetValue(call, out var references))
            {
                foreach (var reference in references)
                {
                    Visit(BindMethodGroup(call, reference), consumer);
                }
            }

            ApplyIteratorEvidence(call, state, exceptional);
        }

        void Visit(QueryValue.InvocationTarget call, IMethodSymbol? consumer)
        {
            if (evaluator.IsBufferedEnumerable(call.Method) && call.Source is { } buffered)
            {
                ApplyBufferedSource(call, buffered, consumer, state, exceptional);
                return;
            }

            var localCallback = evaluator.IsDeferredCallbackApi(call.Method) && evaluator.ExecutesCallbacksLocally(call, state);
            var tupleSource = CapturesTupleInputs(call, state);
            var chunk = evaluator.IsChunk(call.Method);
            if ((localCallback || tupleSource || chunk) && call.Source is { } deferredSource)
            {
                foreach (var input in evaluator.InputOrigins(deferredSource, state).Where(IsDeferredOrigin))
                {
                    VisitOperation(input);
                }
            }

            foreach (var input in evaluator.DeferredSecondarySources(call)
                .SelectMany(source => evaluator.Origins(source, state)).Where(IsDeferredOrigin))
            {
                if (localCallback || tupleSource)
                {
                    VisitOperation(input);
                }
                else
                {
                    pending.Enqueue(input);
                }
            }

            if (localCallback)
            {
                ApplyCallbackEffects(call, state, count: null, exceptional);
            }

            if (tupleSource)
            {
                evaluator.CaptureTupleInputs(call, state);
            }

            if (chunk && call.Source is { } chunkSource)
            {
                state.Assign(call.Operation, evaluator.InputEvidence(chunkSource, state), ImmutableHashSet.Create<IOperation>(call.Operation));
                if (evaluator.ExecutesCallbacksLocally(call, state))
                {
                    RecordCopiedElements(call.Operation, [chunkSource], state);
                }
            }
        }
    }

    private void ApplyBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state, QueryState? exceptional)
    {
        if (!functions.ActiveBuffers.Add(call.Operation))
        {
            return;
        }

        try
        {
            var reverse = call.Method.Name == "Reverse";
            var countOnly = terminal?.Name is "TryGetNonEnumeratedCount" or "Count";
            var firstOrLast = terminal?.Name is "First" or "FirstOrDefault" or "Last" or "LastOrDefault";
            var canCount = terminal?.Name == "Any" && CanCountBufferedSource(source, terminal, state);
            if (call.Method.Name is "ThenBy" or "ThenByDescending")
            {
                ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional, terminal: terminal);
            }
            else if (countOnly || terminal?.Name == "Any")
            {
                ApplyCollectionFastPath(terminal!, source, state, exceptional, readsElements: !countOnly, atMostOne: false);
            }
            else if (firstOrLast && !reverse)
            {
                ApplyDeferredEffects(source, state, exceptional);
            }
            else if (firstOrLast && terminal!.Parameters.All(parameter => parameter.Name != "predicate"))
            {
                ApplyCollectionFastPath(terminal, source, state, exceptional, readsElements: true,
                    atMostOne: terminal.Name is "Last" or "LastOrDefault");
            }
            else
            {
                ApplyCollectionFastPath(call.Method, source, state, exceptional, readsElements: true, atMostOne: false, buffersSource: true);
            }

            if (!reverse && !countOnly && !canCount)
            {
                var count = terminal?.Name is "ToArray" or "ToList" && evaluator.KnownElementCount(source) is < 2 ? 0 : (int?)null;
                ApplyCallbackEffects(call, state, count, exceptional);
            }
        }
        finally
        {
            functions.ActiveBuffers.Remove(call.Operation);
        }
    }

    private bool CanCountBufferedSource(IOperation source, IMethodSymbol terminal, QueryState state)
    {
        var pending = new Queue<IOperation>(evaluator.InputOrigins(source, state).DefaultIfEmpty(source));
        var visited = new HashSet<IOperation>();
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            if (QueryValue.GetBufferedInput(origin, state) is { IsEmpty: false } buffered)
            {
                foreach (var input in buffered)
                {
                    pending.Enqueue(input);
                }
            }
            else if (evaluator.KnownElementCount(origin) is null && evaluator.CollectionFastPath(origin, terminal, state).Count is null)
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyEnumerationCursor(IOperation receiver, INamedTypeSymbol type, IMethodSymbol advance, IMethodSymbol? current, QueryState state,
        QueryState? exceptional, bool atMostOne)
    {
        QueryState? failed = null;
        QueryState? completed = null;
        Action<QueryState>? capture = exceptional is null ? null : CaptureFailure;

        var entry = state;
        while (Run(advance, entry, capture, returnsResult: true, out var outcomes) is { } advanced)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (outcomes.IsEmpty || outcomes.Any(origin => origin.ConstantValue is not { HasValue: true, Value: true }))
            {
                completed = Merge(new[] { completed, advanced }.OfType<QueryState>());
            }

            if (!outcomes.IsEmpty && outcomes.All(origin => origin.ConstantValue is { HasValue: true, Value: false }))
            {
                break;
            }

            if (Run(current, advanced, capture, returnsResult: false, out _) is not { } next)
            {
                break;
            }

            completed = Merge(new[] { completed, next }.OfType<QueryState>());
            if (atMostOne)
            {
                break;
            }

            next.Intersect(entry);
            if (next.SameAs(entry))
            {
                break;
            }

            entry = next;
        }

        var dispose = evaluator.EnumeratorDisposal(type, advance);
        if (completed is not null && Run(dispose, completed, ReportFailure, returnsResult: false, out _) is { } cleaned)
        {
            state.ReplaceWith(cleaned);
        }

        if (failed is not null && Run(dispose, failed, ReportFailure, returnsResult: false, out _) is { } unwound)
        {
            ReportFailure(unwound);
        }

        QueryState? Run(IMethodSymbol? implementation, QueryState input, Action<QueryState>? escaped, bool returnsResult,
            out ImmutableHashSet<IOperation> resultOrigins)
        {
            resultOrigins = [];
            if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not { } method || SourceHelperGraph(method) is not { } body)
            {
                return input.Copy();
            }

            var token = body.OriginalOperation;
            var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
            var result = AnalyzeFunction(body, method, token, input, bindArguments: false, receiver: receiver,
                constructedMethod: implementation, callback: callback, onEscape: escaped);
            if (returnsResult && result is not null)
            {
                resultOrigins = result.GetOrigins(token);
                result.Forget(token);
            }

            return result;
        }

        void CaptureFailure(QueryState escaped) => failed = Merge(new[] { failed, escaped }.OfType<QueryState>());
        void ReportFailure(QueryState escaped) => exceptional?.Intersect(escaped);
    }

    private void ApplyIteratorEvidence(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        if (!functions.Iterators.TryGetValue(call, out var targets))
        {
            return;
        }

        var evidence = QueryEvidence.Both;
        foreach (var target in targets)
        {
            var effects = new QueryFlow(graph, target.Evaluator, cancellationToken, functions)
                .AnalyzeFunction(target.Body, target.Method, call, state, enumerate: true, exceptional: exceptional);
            evidence &= effects?.Get(call) ?? QueryEvidence.None;
            state.Intersect(effects ?? new QueryState());
        }

        state.InvalidateContents(ImmutableHashSet.Create<IOperation>(call), QueryEvidence.Both & ~evidence);
    }

    private void ApplyCollectionMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var mutation = CollectionMutation(call.Method);
        if (mutation != QueryEvidence.None && call.Receiver is { } collection)
        {
            Invalidate(state, collection, mutation);
        }

        ApplyArrayMutation(call, state);
    }

    private QueryEvidence CollectionMutation(IMethodSymbol method)
    {
        if (method is { Name: "SetValue", IsStatic: false, ContainingType.SpecialType: SpecialType.System_Array }
            || (method.Name is "Fill" or "Clear" && evaluator.IsWritableSpan(method.ContainingType))
            || (method.Name == "TryAdd" && evaluator.IsDictionary(method.ContainingType))
            || evaluator.IsQueueStackInsertion(method) || evaluator.IsLinkedListInsertion(method))
        {
            return QueryEvidence.Both;
        }

        var mutation = method.Name switch
        {
            "Add" or "AddRange" or "Insert" or "InsertRange" or "UnionWith" or "SymmetricExceptWith" => QueryEvidence.Both,
            "Reverse" or "Sort" => QueryEvidence.Sorted,
            _ => QueryEvidence.None
        };
        return mutation != QueryEvidence.None && (method.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            || evaluator.IsNonGenericList(method.ContainingType)) ? mutation : QueryEvidence.None;
    }

    private void ApplyArrayMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var copies = evaluator.CopiesToCollection(method);
        var changesSpanOrder = evaluator.ChangesSpanOrder(method);
        var replacesSpanContents = evaluator.ReplacesSpanContents(method);
        var shuffles = evaluator.ShufflesCollection(method);
        var samplesIntoSpan = evaluator.SamplesIntoSpan(method) && evaluator.KnownElementCount(call.Argument("choices")) is not 0;
        var writes = evaluator.WritesStorage(method);
        if (!copies && !changesSpanOrder && !replacesSpanContents && !shuffles && !samplesIntoSpan && !writes
            && method.ContainingType.SpecialType != SpecialType.System_Array)
        {
            return;
        }

        foreach (var argument in call.Operation.Arguments)
        {
            var parameter = call.Parameter(argument);
            var invalidated = method.Name switch
            {
                "CopyTo" or "TryCopyTo" when copies && evaluator.IsCopyDestination(method, parameter) => QueryEvidence.Both,
                "Replace" or "ReplaceAny" or "ReplaceAnyExcept" when replacesSpanContents && parameter?.Name is "span" or "destination"
                    && evaluator.IsWritableSpan(parameter.Type) => QueryEvidence.Both,
                "Write" or "TryWrite" when writes && parameter is { Ordinal: 0 } && evaluator.IsWritableSpan(parameter.Type) => QueryEvidence.Both,
                "Shuffle" when shuffles && (parameter?.Type is IArrayTypeSymbol || evaluator.IsWritableSpan(parameter?.Type)) => QueryEvidence.Sorted,
                "GetItems" when samplesIntoSpan && parameter?.Ordinal == 1 && evaluator.KnownElementCount(argument) is not 0 => QueryEvidence.Both,
                "Reverse" or "Sort" when changesSpanOrder && evaluator.IsWritableSpan(parameter?.Type) => QueryEvidence.Sorted,
                "Reverse" or "Sort" when parameter?.Name is "array" or "keys" or "items" => QueryEvidence.Sorted,
                "Fill" or "Clear" when parameter?.Name == "array" => QueryEvidence.Both,
                "Copy" or "ConstrainedCopy" when parameter?.Name == "destinationArray" => QueryEvidence.Both,
                _ => QueryEvidence.None
            };
            if (invalidated != QueryEvidence.None)
            {
                Invalidate(state, argument, invalidated);
            }

            if (invalidated == QueryEvidence.Both && evaluator.HasReferenceElements
                && call.Argument("length")?.Value.ConstantValue is not { HasValue: true, Value: 0 or 0L }
                && call.Argument("count")?.Value.ConstantValue is not { HasValue: true, Value: 0 })
            {
                (IOperation? element, IOperation? sequence) = method.Name switch
                {
                    "CopyTo" or "TryCopyTo" => (null, call.Source),
                    "Copy" or "ConstrainedCopy" => (null, call.Argument("sourceArray")),
                    "Fill" => (call.Argument("value"), null),
                    "GetItems" => (null, call.Argument("choices")),
                    "Replace" or "ReplaceAny" or "ReplaceAnyExcept" => (call.Argument("newValue"), parameter?.Name == "destination" ? call.Source : null),
                    _ => (null, null)
                };
                RecordTransferredElements(argument, element, sequence, state);
            }
        }
    }

    private readonly struct Callback(ImmutableArray<QueryValue.CallbackArgument> arguments, bool enumeratesResult, bool returnsResult,
        bool isInitialInvocation = false, bool aggregates = false, bool returnsKey = false, bool preservesTaskResult = false,
        IMethodSymbol? sourceMethod = null, QueryValue.CallbackArgument? boundReceiver = null)
    {
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal bool EnumeratesResult { get; } = enumeratesResult;
        internal bool ReturnsResult { get; } = returnsResult;
        internal bool IsInitialInvocation { get; } = isInitialInvocation;
        internal bool Aggregates { get; } = aggregates;
        internal bool ReturnsKey { get; } = returnsKey;
        internal bool PreservesTaskResult { get; } = preservesTaskResult;
        internal IMethodSymbol? SourceMethod { get; } = sourceMethod;
        internal QueryValue.CallbackArgument? BoundReceiver { get; } = boundReceiver;

        internal Callback ForInvocation(bool initial) =>
            new(Arguments, EnumeratesResult, ReturnsResult, initial, Aggregates, ReturnsKey, PreservesTaskResult, SourceMethod, BoundReceiver);

        internal Callback ForComparer(IMethodSymbol? method) =>
            new(Arguments, EnumeratesResult, ReturnsResult, IsInitialInvocation, Aggregates, ReturnsKey, PreservesTaskResult, method, BoundReceiver);
    }

    internal sealed class Functions
    {
        internal HashSet<IMethodSymbol> Active { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<IMethodSymbol, ControlFlowGraph?> SourceHelpers { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<INamedTypeSymbol, ImmutableArray<ControlFlowGraph>> Initializers { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<INamedTypeSymbol, (bool Explicit, bool MayThrow, ImmutableArray<ControlFlowGraph> Graphs)> TypeInitializers { get; } =
            new(SymbolEqualityComparer.Default);
        internal HashSet<IOperation> ActiveCombinations { get; } = [];
        internal HashSet<IOperation> ActivePrintedRecords { get; } = [];
        internal HashSet<IOperation> ActiveBuffers { get; } = [];
        internal Dictionary<IOperation, IMethodSymbol?> CollectionInsertions { get; } = [];
        internal Dictionary<IFlowAnonymousFunctionOperation, ControlFlowGraph> AnonymousOwners { get; } = [];
        internal Dictionary<IMethodSymbol, ControlFlowGraph> LocalFunctionOwners { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<IInvocationOperation, List<(ControlFlowGraph Body, IMethodSymbol Method, QueryValue Evaluator)>> Iterators { get; } = [];
        internal Dictionary<IInvocationOperation, HashSet<IMethodReferenceOperation>> DeferredMethods { get; } = [];
        internal Dictionary<IMethodReferenceOperation, IOperation?> ReducedReceivers { get; } = [];

        internal void RegisterIterator(IInvocationOperation call, ControlFlowGraph body, IMethodSymbol method, QueryValue evaluator)
        {
            if (!Iterators.TryGetValue(call, out var targets))
            {
                targets = [];
                Iterators.Add(call, targets);
            }

            if (!targets.Any(target => SymbolEqualityComparer.Default.Equals(target.Method, method) && target.Evaluator.SameMethodBindings(evaluator)))
            {
                targets.Add((body, method, evaluator));
            }
        }
    }
}
