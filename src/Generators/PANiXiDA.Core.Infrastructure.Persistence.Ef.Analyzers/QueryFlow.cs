using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class QueryFlow(ControlFlowGraph graph, QueryValue evaluator, QueryFlow.Functions functions,
    CancellationToken cancellationToken)
{
    private const string ValueParameter = "value";
    private readonly struct ReturnedBoolean(IOperation call)
    {
        internal IOperation Call { get; } = call;
    }

    private static readonly ImmutableHashSet<SpecialType> s_throwingArithmeticTypes =
    [
        SpecialType.System_Char, SpecialType.System_SByte, SpecialType.System_Byte, SpecialType.System_Int16,
        SpecialType.System_UInt16, SpecialType.System_Int32, SpecialType.System_UInt32, SpecialType.System_Int64,
        SpecialType.System_UInt64, SpecialType.System_IntPtr, SpecialType.System_UIntPtr, SpecialType.System_Decimal
    ];

    private static readonly ImmutableHashSet<string> s_collectionInsertions =
        ["Add", "AddRange", "Insert", "InsertRange", "UnionWith", "SymmetricExceptWith"];

    private static readonly ImmutableHashSet<OperationKind> s_branchingOperationKinds =
    [
        OperationKind.Conditional, OperationKind.Coalesce, OperationKind.ConditionalAccess, OperationKind.SwitchExpression,
        OperationKind.Throw, OperationKind.Await
    ];

    internal static QueryEvidenceFlags Analyze(ControlFlowGraph graph, IMethodSymbol method, QueryValue evaluator, CancellationToken cancellationToken,
        QueryState? initial = null)
    {
        initial ??= new QueryState();
        initial.AssignReceiver(graph, QueryEvidenceFlags.None, [graph.OriginalOperation]);
        foreach (var reference in graph.OriginalOperation.Descendants().OfType<IParameterReferenceOperation>())
        {
            var parameter = reference.Parameter;
            if (parameter is { RefKind: not RefKind.Out, Type.IsReferenceType: true }
                && PersistenceSymbols.Equal(parameter.ContainingSymbol, method) && !initial.HasValue(parameter))
            {
                initial.Assign(parameter, QueryEvidenceFlags.None, [reference]);
            }
        }

        return new QueryFlow(graph, evaluator, new Functions(), cancellationToken)
            .AnalyzeRegion(graph.Root, initial, validateReturnedSequences: true).Returns
            ?? QueryEvidenceFlags.Both;
    }

    private (QueryEvidenceFlags? Returns, QueryState? Completed, ImmutableHashSet<IOperation> Origins, ImmutableHashSet<object> Storage,
        QueryState? RejectedFilter, QueryState? EscapedException, bool? ConstantBoolean) AnalyzeRegion(
        ControlFlowRegion region, QueryState entry, QueryState? observed = null, bool validateReturnedSequences = false,
        bool returnsReference = false, bool consumeReturnedSequences = false, bool captureExceptions = false, bool returnsBoolean = false)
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
            var mayThrow = (handlers.Length > 0 || filterFailures is not null || captureExceptions)
                && CanThrowBlock(block, field => CanFailStaticFieldAccess(field, input));
            var exceptional = mayThrow ? input.Copy() : null;
            Process(block, input, exceptional, observed, yieldSlot);

            if (exceptional is not null)
            {
                if (filterFailures is not null)
                {
                    filterFailures[block.Ordinal] = exceptional;
                }

                var origin = (block.Ordinal, (ControlFlowRegion?)null);
                DispatchException(handlers, cleanup, origin, exceptional);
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
        QueryEvidenceFlags? result = results.Length > 0
            ? results.Aggregate(QueryEvidenceFlags.Both, (left, right) => left & right) : null;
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
        var boolean = returnsBoolean ? returns.Select(pair => KnownBoolean(pair.Key.Source.BranchValue!, pair.Value)).Distinct().Take(2).ToArray() : [];
        return (result, completed, origins, storage, rejected, escapedExceptions is null ? null : Merge(escapedExceptions.Values),
            boolean.Length == 1 ? boolean[0] : null);

        void DispatchException((ControlFlowRegion Region, ControlFlowRegion[] Cleanup)[] handlers,
            List<ControlFlowRegion> cleanup, (int, ControlFlowRegion?) from, QueryState search)
        {
            foreach (var (Region, Cleanup) in handlers)
            {
                if (Region.Kind == ControlFlowRegionKind.FilterAndHandler)
                {
                    var filter = AnalyzeRegion(Region.NestedRegions[0], search, observed);
                    if (filter.Completed is { } accepted)
                    {
                        QueueHandler(Region.NestedRegions[1].FirstBlockOrdinal, Cleanup, from, accepted);
                    }

                    if (filter.RejectedFilter is { } rejected)
                    {
                        search = Merge([search, rejected])!;
                    }
                }
                else
                {
                    QueueHandler(Region.FirstBlockOrdinal, Cleanup, from, search);
                }
            }

            if (escapedExceptions is not null
                && !handlers.Any(handler => handler.Region.Kind == ControlFlowRegionKind.Catch
                    && evaluator.CatchesAllExceptions(handler.Region.ExceptionType))
                && CompleteCleanup(cleanup, search, observed, captureExceptions: true) is { } escaped)
            {
                escapedExceptions[from] = escaped;
            }
        }

        void QueueHandler(int ordinal, ControlFlowRegion[] cleanup, (int, ControlFlowRegion?) from, QueryState state)
        {
            if (CompleteCleanup(cleanup, state, observed, onException: (failed, thrown) => DispatchCleanupException(from.Item1, failed, thrown))
                is not { } completedState)
            {
                return;
            }

            if (!exceptionalInputs.TryGetValue(ordinal, out var inputs))
            {
                inputs = [];
                exceptionalInputs.Add(ordinal, inputs);
            }

            if (!inputs.TryGetValue(from, out var previous) || !previous.SameAs(completedState))
            {
                inputs[from] = completedState;
                pending.Enqueue(graph.Blocks[ordinal]);
            }
        }

        void Propagate(ControlFlowBranch? branch, QueryState output)
        {
            if (branch is null || !CanTakeBranch(branch, output))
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
                    output.BindStorageTargets(branch, StorageLocations(value, output));
                }
            }

            if (CompleteCleanup(branch.FinallyRegions, output, observed,
                onException: (failed, thrown) => DispatchCleanupException(branch.Source.Ordinal, failed, thrown)) is not { } completedOutput)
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
        }

        void DispatchCleanupException(int ordinal, ControlFlowRegion failed, QueryState state)
        {
            var cleanup = new List<ControlFlowRegion>();
            var handlers = GetHandlers(failed, region, cleanup).ToArray();
            DispatchException(handlers, cleanup, (ordinal, failed), state);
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

    private static bool CanTakeBranch(ControlFlowBranch branch, QueryState state)
    {
        var block = branch.Source;
        return block.ConditionKind == ControlFlowConditionKind.None
            || KnownBoolean(block.BranchValue!, state) is not { } condition
            || branch.IsConditionalSuccessor == (condition == (block.ConditionKind == ControlFlowConditionKind.WhenTrue));
    }

    private static bool? KnownBoolean(IOperation operation, QueryState state)
    {
        if (PersistenceOperations.ConstantValue(operation) is bool value)
        {
            return value;
        }

        return state.Get(new ReturnedBoolean(operation)) switch
        {
            QueryEvidenceFlags.Sorted => true,
            QueryEvidenceFlags.Mapped => false,
            _ => null
        };
    }

    private static bool? KnownBooleanOutcome(ImmutableHashSet<IOperation> origins)
    {
        var first = PersistenceOperations.ConstantValue(origins.FirstOrDefault()) as bool?;
        return first.HasValue && origins.All(origin => Equals(PersistenceOperations.ConstantValue(origin), first.Value)) ? first : null;
    }

    private bool CanThrowBlock(BasicBlock block, Func<IFieldSymbol, bool> mayInitialize) =>
        block.FallThroughSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
        || block.Operations.Concat(block.BranchValue is { } value ? [value] : [])
            .Any(operation => CanThrowTree(operation, mayInitialize));

    private bool CanThrowTree(IOperation operation, Func<IFieldSymbol, bool> mayInitialize) => !IsOmittedPartialCall(operation)
        && (CanThrowOperation(operation, mayInitialize) || operation.ChildOperations.Any(child => CanThrowTree(child, mayInitialize)));

    private static bool IsOmittedPartialCall(IOperation operation) => operation is IInvocationOperation call && IsOmittedPartialMethod(call.TargetMethod);

    private static bool IsOmittedPartialMethod(IMethodSymbol method) => method.OriginalDefinition is
    { IsPartialDefinition: true, ReturnsVoid: true, PartialImplementationPart: null };

    private bool CanThrowOperation(IOperation operation, Func<IFieldSymbol, bool> mayInitialize) => operation.Kind switch
    {
        OperationKind.Invocation or OperationKind.DynamicInvocation or OperationKind.DynamicMemberReference
            or OperationKind.DynamicIndexerAccess or OperationKind.ObjectCreation or OperationKind.TypeParameterObjectCreation
            or OperationKind.ArrayCreation or OperationKind.Await or OperationKind.ArrayElementReference
            or OperationKind.EventAssignment or OperationKind.DeconstructionAssignment or OperationKind.Interpolation => true,
        OperationKind.CollectionExpression => ((ICollectionExpressionOperation)operation).ConstructMethod is not null,
        OperationKind.RecursivePattern => ((IRecursivePatternOperation)operation).DeconstructSymbol is not null,
        OperationKind.ListPattern => ((IListPatternOperation)operation).LengthSymbol is IPropertySymbol length
            && (length.ContainingType.TypeKind == TypeKind.Interface || !length.DeclaringSyntaxReferences.IsEmpty),
        OperationKind.FieldReference => CanReadThrowingField((IFieldReferenceOperation)operation, mayInitialize),
        OperationKind.PropertyReference => CanReadThrowingProperty((IPropertyReferenceOperation)operation),
        OperationKind.Conversion => CanThrowConversion((IConversionOperation)operation),
        OperationKind.Unary => CanThrowUnary((IUnaryOperation)operation),
        OperationKind.Binary => CanThrowBinary((IBinaryOperation)operation),
        OperationKind.CompoundAssignment => CanThrowCompoundAssignment((ICompoundAssignmentOperation)operation),
        OperationKind.Increment or OperationKind.Decrement => CanThrowIncrement((IIncrementOrDecrementOperation)operation),
        _ => false
    };

    private static bool CanReadThrowingField(IFieldReferenceOperation reference, Func<IFieldSymbol, bool> mayInitialize) =>
        reference.Instance is { } receiver
            ? !HasContainingReceiver(receiver, reference.Field.ContainingType)
            : reference.Field.IsStatic && !reference.Field.IsConst && mayInitialize(reference.Field);

    private bool CanReadThrowingProperty(IPropertyReferenceOperation reference)
    {
        var property = reference.Property.PartialImplementationPart ?? reference.Property;
        return !property.IsReadOnly || !HasContainingReceiver(reference.Instance, property.ContainingType)
            || property.GetMethod is not { } getter || QueryValue.DispatchesVirtually(getter)
            || !getter.DeclaringSyntaxReferences.Any(syntax => syntax.GetSyntax(cancellationToken) is AccessorDeclarationSyntax
            { Body: null, ExpressionBody: null, SemicolonToken.IsMissing: false });
    }

    private static bool HasContainingReceiver(IOperation? receiver, ITypeSymbol type) =>
        receiver is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } && type.IsReferenceType;

    private bool CanThrowConversion(IConversionOperation operation) =>
        operation.OperatorMethod is not null || CanOverflowConversion(operation) || CanFailCast(operation);

    private static bool CanThrowUnary(IUnaryOperation operation) =>
        !operation.ConstantValue.HasValue && (!operation.IsLifted || !PersistenceOperations.IsNullConstant(operation.Operand))
        && (operation.OperatorMethod is not null || IsDynamic(operation.Operand)
            || (operation.IsChecked && operation.OperatorKind == UnaryOperatorKind.Minus
                && ArithmeticType(operation.Type) is { SpecialType: not SpecialType.System_Decimal } type && HasThrowingArithmetic(type)));

    private static bool CanThrowBinary(IBinaryOperation operation) => CanThrowArithmetic(operation.OperatorKind, operation.OperatorMethod,
        operation.Type, operation.LeftOperand, operation.RightOperand, operation.IsLifted,
        operation.IsChecked, operation.ConstantValue.HasValue);

    private static bool CanThrowCompoundAssignment(ICompoundAssignmentOperation operation) => CanThrowArithmetic(operation.OperatorKind, operation.OperatorMethod,
        operation.Type, operation.Target, operation.Value, operation.IsLifted, operation.IsChecked, folded: false);

    private static bool CanThrowArithmetic(BinaryOperatorKind kind, IMethodSymbol? method, ITypeSymbol? result, IOperation left,
        IOperation right, bool lifted, bool checkedRange, bool folded)
    {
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

    private bool CanFailStaticFieldAccess(IFieldSymbol field, QueryState input)
    {
        var type = evaluator.ResolveBoundNamedType(field.ContainingType);
        return !type.DeclaringSyntaxReferences.IsEmpty && input.Get(new InitializedType(type)) != QueryEvidenceFlags.Both
            && TypeInitializer(type.OriginalDefinition).MayThrow;
    }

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

    private static bool CanFailCast(IConversionOperation conversion)
    {
        if (UsesDynamicConversion(conversion))
        {
            return true;
        }

        if (conversion is not { IsTryCast: false, Conversion.IsImplicit: false, Operand.Type: { } source, Type: { } target })
        {
            return false;
        }

        if (conversion.Conversion.IsReference)
        {
            return !PersistenceOperations.IsNullConstant(conversion.Operand);
        }

        return (source.IsReferenceType && (target.IsValueType || target.TypeKind == TypeKind.TypeParameter))
            || (source.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && target.IsValueType && target.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T);
    }

    private static bool UsesDynamicConversion(IConversionOperation operation) => operation is
    { IsTryCast: false, Operand.Type.TypeKind: TypeKind.Dynamic, Type: { } target }
        && target.TypeKind != TypeKind.Dynamic && target.SpecialType != SpecialType.System_Object;

    private static bool IsDynamic(IOperation operation) => operation.Type?.TypeKind == TypeKind.Dynamic;

    private static bool HasDynamicOperand(IOperation left, IOperation right) => IsDynamic(left) || IsDynamic(right);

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

        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation || IsOmittedPartialCall(operation))
        {
            return;
        }

        var comparerCollection = operation is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)
            ? expression : null;
        if (comparerCollection is not null)
        {
            state.Assign(new EmptyCollection(comparerCollection), QueryEvidenceFlags.Both, []);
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
                state.ReplaceWith(AnalyzeSourceHelper(method, expressionConstructor, construction, state, receiver: construction,
                    bindArguments: false, exceptional: exceptional));
            }
        }

        if (operation is IObjectCreationOperation dictionary && evaluator.IsDictionary(dictionary.Type))
        {
            state.Assign(new DictionaryValues(dictionary), QueryEvidenceFlags.None, []);
        }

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

        var (initializedType, staticFieldAccess) = InitializationTarget(operation);
        if (initializedType is not null)
        {
            ApplyTypeInitializer(initializedType, state, exceptional, staticFieldAccess);
        }

        ApplyOperation(operation, state, exceptional, observed);
        exceptional?.Intersect(state);
        observed?.Intersect(state);
    }

    private void Assign(QueryState state, object storage, IOperation value) =>
        state.Assign(storage, evaluator.Evaluate(value, state), evaluator.Origins(value, state));

    private ObjectMember[] MemberSlots(ISymbol member, IOperation? owner, QueryState state)
    {
        if (member is IFieldSymbol { ContainingType.IsTupleType: true } tupleField)
        {
            var (root, offset) = QueryValue.TupleRoot(owner);
            if (offset > 0 && root?.Type is INamedTypeSymbol { IsTupleType: true } tuple
                && QueryValue.TupleElementIndex(tupleField) is var index && index >= 0)
            {
                owner = root;
                tupleField = tuple.TupleElements[offset + index];
            }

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
        if (UsesValueMemberStorage(owner.Type))
        {
            var locations = StorageLocations(owner, state);
            if (!locations.IsEmpty)
            {
                return locations;
            }
        }

        return evaluator.InputOrigins(owner, state);
    }

    private static bool UsesValueMemberStorage(ITypeSymbol? type) =>
        ArithmeticType(type) is INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None };

    private static IFieldSymbol TupleMember(IFieldSymbol field) => (field.CorrespondingTupleField ?? field).OriginalDefinition;

    private bool TryTupleElement(IOperation? tuple, int index, QueryState state, out QueryEvidenceFlags evidence, out ImmutableHashSet<IOperation> origins)
    {
        if (QueryValue.TupleVariable(tuple) is CaptureId capture && state.TryGetTupleElement(capture, index, out evidence, out origins))
        {
            return true;
        }

        var tupleType = tuple is IArgumentOperation argument ? argument.Value.Type : tuple?.Type;
        if (tupleType is INamedTypeSymbol { IsTupleType: true } type && index < type.TupleElements.Length)
        {
            var member = TupleMember(type.TupleElements[index]);
            ObjectMember[] slots = tuple is IArgumentOperation ? [new ObjectMember(tuple, member)]
                : [.. StorageLocations(tuple!, state).Select(location => new ObjectMember(location, member))];
            if (TryReadMemberSlots(slots, state, out evidence, out origins))
            {
                return true;
            }
        }

        return evaluator.TryTupleElement(tuple, index, state, out evidence, out origins);
    }

    private void ReadMember(IOperation reference, ISymbol member, IOperation? owner, QueryState state)
    {
        if (TryReadMemberSlots(MemberSlots(member, owner, state), state, out var evidence, out var origins))
        {
            state.StoreSourceResult(reference, evidence, origins);
        }
        else
        {
            state.ForgetSourceResult(reference);
        }
    }

    private static bool TryReadMemberSlots(ObjectMember[] slots, QueryState state, out QueryEvidenceFlags evidence,
        out ImmutableHashSet<IOperation> origins)
    {
        if (!slots.Any(slot => state.HasValue(slot)))
        {
            evidence = QueryEvidenceFlags.None;
            origins = [];
            return false;
        }

        evidence = slots.Aggregate(QueryEvidenceFlags.Both, (known, slot) => known & state.Get(slot));
        origins = [.. slots.SelectMany(slot => state.GetOrigins(slot))];
        return true;
    }

    private void AssignMember(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        var (member, owner) = target switch
        {
            IFieldReferenceOperation field
                when field.Field.ContainingType.IsTupleType || field.Field.Type.IsReferenceType || UsesValueMemberStorage(field.Field.Type)
                => ((ISymbol?)field.Field, field.Instance),
            IPropertyReferenceOperation property when (property.Property.Type.IsReferenceType || UsesValueMemberStorage(property.Property.Type))
                && QueryValue.IsAutoProperty(property.Property)
                => (property.Property, property.Instance),
            IEventReferenceOperation reference => (evaluator.GetFieldLikeEvent(reference.Event), reference.Instance),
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

        AssignMemberSlots(slots, evaluator.Evaluate(value, input), evaluator.Origins(value, input), state);
    }

    private static void AssignMemberSlots(ObjectMember[] slots, QueryEvidenceFlags evidence, ImmutableHashSet<IOperation> origins, QueryState state)
    {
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
                : (Member: TupleMember(field), Evidence: QueryEvidenceFlags.None, Origins: [])).ToArray() : [];
        foreach (var location in locations)
        {
            state.CopyMemberValues(sources, location, original, replaces: locations.Count == 1);
            foreach (var (Member, Evidence, Origins) in components)
            {
                var slot = new ObjectMember(location, Member);
                if (locations.Count == 1)
                {
                    state.Assign(slot, Evidence, Origins);
                }
                else
                {
                    state.Assign(slot, state.Get(slot) & Evidence, state.GetOrigins(slot).Union(Origins));
                }
            }
        }
    }

    private void BindPattern(IPatternOperation pattern, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        switch (pattern.Kind)
        {
            case OperationKind.DeclarationPattern:
                BindLocal(((IDeclarationPatternOperation)pattern).DeclaredSymbol);
                break;
            case OperationKind.ListPattern:
                var list = (IListPatternOperation)pattern;
                BindLocal(list.DeclaredSymbol);
                BindListPattern(list, value, state, exceptional, observed);
                break;
            case OperationKind.RecursivePattern:
                var recursive = (IRecursivePatternOperation)pattern;
                BindLocal(recursive.DeclaredSymbol);
                BindRecursivePattern(recursive, value, state, exceptional, observed);
                break;
            case OperationKind.BinaryPattern:
                var binary = (IBinaryPatternOperation)pattern;
                BindPattern(binary.LeftPattern, value, state, exceptional, observed);
                BindPattern(binary.RightPattern, value, state, exceptional, observed);
                break;
            case OperationKind.NegatedPattern:
                BindPattern(((INegatedPatternOperation)pattern).Pattern, value, state, exceptional, observed);
                break;
        }

        void BindLocal(ISymbol? declared)
        {
            if (declared is ILocalSymbol local)
            {
                Assign(state, local, value);
            }
        }
    }

    private void BindListPattern(IListPatternOperation list, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        var origins = evaluator.InputOrigins(value, state);
        if (AllOriginsNull(origins)
            || (list.Patterns.Length == 1 && list.Patterns[0] is ISlicePatternOperation { Pattern: null }))
        {
            return;
        }

        var length = ApplyListPatternMember(list.LengthSymbol, value, state, exceptional);
        var required = list.Patterns.Count(item => item is not ISlicePatternOperation);
        var hasSlice = required != list.Patterns.Length;
        if (length is { Origins.IsEmpty: false } known && known.Origins.All(origin => PersistenceOperations.ConstantValue(origin) is int count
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
                        sliceOrigins = [slice];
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

                state.StoreSourceResult(item, accessed?.Evidence ?? evidence & QueryEvidenceFlags.Mapped, accessed?.Origins ?? elements);
                BindPattern(item, item, state, exceptional, observed);
            }
        }
    }

    private QueryValue.CallbackArgument? ApplyListPatternMember(ISymbol? member, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        var implementation = member is IPropertySymbol property ? property.GetMethod : member as IMethodSymbol;
        if (implementation is { } candidate && evaluator.ExactReceiverType(receiver, state) is { } actual)
        {
            implementation = QueryValue.VirtualImplementation(actual, candidate);
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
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
        else if (reference.Method.IsExtensionMethod && ReducedReceiver(reference) is { } bound)
        {
            ApplyEffects(bound, state, exceptional, observed);
            Assign(state, reference, bound);
        }
    }

    private IOperation? ReducedReceiver(IMethodReferenceOperation reference)
    {
        if (!functions.ReducedReceivers.TryGetValue(reference, out var receiver))
        {
            receiver = evaluator.ReducedMethodReceiver(reference, cancellationToken);
            functions.ReducedReceivers.Add(reference, receiver);
        }

        return receiver;
    }

    private bool HasBoundExtensionReceiver(IMethodReferenceOperation reference) =>
        reference.Method.IsExtensionMethod && ReducedReceiver(reference) is not null;

    private void StoreElement(IOperation element, IOperation collection, QueryState state) =>
        state.StoreElement(element, evaluator.Evaluate(element, state), evaluator.Origins(collection, state));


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
            state.StoreSourceResult(awaited, QueryEvidenceFlags.None, []);
            return;
        }

        state.ReplaceWith(acquired);
        state.StoreSourceResult(awaited, state.Get(awaited), state.GetOrigins(awaited));
        if (binding.GetResultMethod is { } frameworkResult && evaluator.IsAwaiterAccess(frameworkResult))
        {
            CompleteTasks(awaited, state, exceptional);
            return;
        }

        var awaiterType = evaluator.ResolveTypeParameter(acquisition.ReturnType);
        var completed = AnalyzeAwaiterMember(binding.IsCompletedProperty?.GetMethod, awaited, state, awaited, exceptional);
        if (completed is null)
        {
            InvalidateExposedValue(awaited, state, awaiterType);
        }
        else
        {
            state.ReplaceWith(completed);
        }

        var isCompleted = KnownBooleanOutcome(completed?.GetOrigins(awaited) ?? []);
        if (isCompleted is not true)
        {
            var registered = AnalyzeAwaiterMember(evaluator.AwaitContinuation(awaiterType), awaited, state, awaited, exceptional, [null]);
            if (registered is null)
            {
                InvalidateExposedValue(awaited, state, awaiterType);
            }
            else if (isCompleted is false)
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
            state.StoreSourceResult(awaited, QueryEvidenceFlags.None, []);
        }
    }

    private QueryState? AnalyzeAwaiterMember(IMethodSymbol? implementation, IAwaitOperation awaited, QueryState state, IOperation? receiver,
        QueryState? exceptional, ImmutableArray<IOperation?> arguments = default) =>
        TryGetSourceBody(implementation, out var method, out var body)
            ? AnalyzeFunction(body, method, awaited, state, constructedMethod: implementation, receiver: receiver, valueArguments: arguments,
                exceptional: exceptional)
            : null;

    private void CompleteTasks(IOperation operation, QueryState state, QueryState? exceptional) =>
        CompleteTasks([.. evaluator.AwaitableOrigins(operation, state)], state, evaluator.MaySuppressTaskExceptions(operation, state), exceptional);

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
        ApplyCallbackEffects(call, state, count: 1, exceptional);
        if (evaluator.HasTaskCallbackResult(call.Method))
        {
            state.Assign(call.Operation, pending & state.Get(call.Operation), origins.Union(state.GetOrigins(call.Operation)));
        }
    }

    private IEnumerable<ImmutableHashSet<IOperation>> TaskMembers(IOperation operation, QueryState state)
    {
        switch (operation.Kind)
        {
            case OperationKind.Conversion:
                var conversion = (IConversionOperation)operation;
                if (evaluator.PreservesStorage(conversion))
                {
                    return TaskMembers(conversion.Operand, state);
                }

                break;
            case OperationKind.ArrayCreation:
                var initializer = ((IArrayCreationOperation)operation).Initializer;
                return initializer is null ? [] : initializer.ElementValues.SelectMany(element => TaskMembers(element, state));
            case OperationKind.CollectionExpression:
                var collection = (ICollectionExpressionOperation)operation;
                return collection.Elements.SelectMany(element => TaskMembers(element, state));
            case OperationKind.Spread:
                return state.GetTaskGroup(operation);
        }

        return evaluator.IsTaskExpression(operation)
            ? [evaluator.AwaitableOrigins(operation, state).ToImmutableHashSet()] : [];
    }

    private object? Storage(IOperation operation)
    {
        switch (operation.Kind)
        {
            case OperationKind.LocalReference:
                return ((ILocalReferenceOperation)operation).Local;
            case OperationKind.ParameterReference:
                return ((IParameterReferenceOperation)operation).Parameter;
            case OperationKind.FlowCaptureReference:
                return ((IFlowCaptureReferenceOperation)operation).Id;
            case OperationKind.InstanceReference:
                return operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsValueType: true }
                    ? (graph, InstanceReferenceKind.ContainingTypeInstance) : null;
            case OperationKind.ArrayElementReference:
                return operation;
            case OperationKind.PropertyReference:
                return IsRefCollectionElement(((IPropertyReferenceOperation)operation).Property) ? operation : null;
            case OperationKind.ImplicitIndexerReference:
                var indexer = (IImplicitIndexerReferenceOperation)operation;
                return indexer.IndexerSymbol is IPropertySymbol property && IsRefCollectionElement(property) ? indexer : null;
            case OperationKind.Invocation:
                var method = ((IInvocationOperation)operation).TargetMethod;
                return method.ReturnsByRef || method.ReturnsByRefReadonly ? operation : null;
            case OperationKind.DeclarationExpression:
                return Storage(((IDeclarationExpressionOperation)operation).Expression);
            case OperationKind.Conversion:
                var conversion = (IConversionOperation)operation;
                return conversion.OperatorMethod is null ? Storage(conversion.Operand) : null;
            default:
                return null;
        }
    }

    private ImmutableHashSet<object> StorageLocations(IOperation operation, QueryState state)
    {
        if (ResolvedStorage(operation, state) is { } storage)
        {
            return state.StorageTargets(storage);
        }

        return operation switch
        {
            IConversionOperation { OperatorMethod: null } conversion => StorageLocations(conversion.Operand, state),
            IFieldReferenceOperation field when PersistenceSymbols.IsReferenceType(field.Type) || UsesValueMemberStorage(field.Type) =>
                [.. MemberSlots(field.Field, field.Instance, state)],
            IPropertyReferenceOperation property when UsesValueMemberStorage(property.Type) && QueryValue.IsAutoProperty(property.Property) =>
                [.. MemberSlots(property.Property, property.Instance, state)],
            _ => []
        };
    }

    private object? ResolvedStorage(IOperation operation, QueryState state) => Storage(operation)
        ?? (operation is IPropertyReferenceOperation property && state.HasStorageTargets(property) ? property : null);

    private void BindStorage(QueryState state, object target, IOperation source, bool capturesReference = false)
    {
        if (capturesReference || UsesValueMemberStorage(source.Type))
        {
            var locations = StorageLocations(source, state);
            if (!locations.IsEmpty)
            {
                state.BindStorageTargets(target, locations);
                return;
            }
        }

        state.BindStorage(target, Storage(source));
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

    private static bool WritesArgument(IArgumentOperation argument) => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out;

    private static bool CanBindArgumentStorage(IArgumentOperation argument, RefKind kind) => kind != RefKind.None
        && (kind is RefKind.Ref or RefKind.Out || argument.Value is not IConversionOperation { Conversion.IsIdentity: false });

    private void ForgetReferenceArguments(IEnumerable<IArgumentOperation> arguments, QueryState state)
    {
        foreach (var argument in arguments.Where(WritesArgument))
        {
            if (ResolvedStorage(argument.Value, state) is { } storage)
            {
                state.ForgetStorage(storage);
                continue;
            }

            var members = StorageLocations(argument.Value, state);
            if (members.IsEmpty)
            {
                InvalidateUntrackedWrite(argument.Value, state);
                continue;
            }

            foreach (var member in members)
            {
                state.Forget(member);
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
                    value = PersistenceOperations.UnwrapBuiltInConversions(value);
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

    private ImmutableArray<(QueryEvidenceFlags Evidence, ImmutableHashSet<IOperation> Origins)> AnalyzeDeconstruct(
        IMethodSymbol symbol, IOperation call, IOperation source, QueryState state, QueryState? exceptional)
    {
        if (TryGetSourceBody(symbol.ReducedFrom ?? symbol, out var method, out var body))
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
            ApplyTypeInitializer(staticProperty.ContainingType, state, exceptional, QueryValue.IsAutoProperty(staticProperty));
        }

        if (target is IPropertyReferenceOperation property
            && ApplyAccessor(property, property.Property.SetMethod, property.Instance, state, value, exceptional))
        {
            return;
        }

        var storage = ResolvedStorage(target, input);
        if (storage is not null && UsesValueMemberStorage(target.Type))
        {
            CopyValueMembers(state.StorageTargets(storage), value, state, input, target.Type);
        }

        if (QueryValue.TupleVariable(target) is { } tupleVariable)
        {
            CopyTupleValues(tupleVariable, target.Type, value, state, input);
        }

        if (target is IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } field)
        {
            AssignTupleField(field, value, state, input);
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
                : [.. input.StorageTargets(storage).OfType<IOperation>().SelectMany(input.GetOrigins)];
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
        else
        {
            state.AssignStorage(storage, evaluator.Evaluate(value, input), evaluator.Origins(value, input));
        }
    }

    private void AssignTupleField(IFieldReferenceOperation field, IOperation? value, QueryState state, QueryState input)
    {
        var (root, offset) = QueryValue.TupleRoot(field.Instance);
        var variable = QueryValue.TupleVariable(root);
        var index = QueryValue.TupleElementIndex(field.Field);
        if (index >= 0)
        {
            if (variable is not null)
            {
                state.Assign(state.TupleStorage(variable, offset + index), evaluator.Evaluate(value, input), evaluator.Origins(value, input));
            }

            return;
        }

        var tailOffset = QueryValue.TupleRestOffset(field.Field);
        if (tailOffset >= 0 && root?.Type is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            var start = offset + tailOffset;
            var stored = input.Copy();
            for (var component = start; component < tuple.TupleElements.Length; component++)
            {
                var evidence = TryTupleElement(value, component - start, stored, out var mapped, out var origins)
                    ? mapped : QueryEvidenceFlags.None;

                if (variable is not null)
                {
                    state.Assign(state.TupleStorage(variable, component), evidence, origins);
                }

                AssignMemberSlots(MemberSlots(tuple.TupleElements[component], root, stored), evidence, origins, state);
            }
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
            if (TryTupleElement(value, index, input, out var evidence, out var origins))
            {
                state.Assign(target, evidence, origins);
            }
            else
            {
                state.Forget(target);
            }
        }
    }

    private void Invalidate(QueryState state, IOperation target, QueryEvidenceFlags invalidated) =>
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
            Invalidate(state, collection, QueryEvidenceFlags.Both);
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
            var origins = PersistenceSymbols.IsReferenceType(receiver.Type)
                ? evaluator.ElementCollectionOrigins(receiver, state, requiresMember: !model)
                : model ? ValueElementOrigins(receiver, state) : [];
            if (!origins.IsEmpty)
            {
                state.InvalidateElementOrdering(origins);
                return;
            }
        }
    }

    private ImmutableHashSet<IOperation> ValueElementOrigins(IOperation receiver, QueryState state)
    {
        var locations = state.StorageTargets(Storage(receiver));
        IEnumerable<object> storage = receiver is IInstanceReferenceOperation ? locations.OfType<IOperation>() : locations;
        return [.. storage.SelectMany(location => state.GetOrigins(location))];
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

    private IEnumerable<IOperation> MaterializedOrigins(IEnumerable<IOperation> sources, QueryState state) =>
        evaluator.CollectionElementSources(sources.SelectMany(source => evaluator.InputOrigins(source, state)), state)
            .Where(origin => evaluator.IsMaterializedCollection(origin.Type) || state.HasCopiedElements(origin) || evaluator.ProducesTupleElements(origin, state));

    private void AddKey(IOperation dictionary, IOperation key, QueryState state)
    {
        var evidence = evaluator.Evaluate(key, state) & QueryEvidenceFlags.Mapped;
        var keyOrigins = CapturedKeyOrigins(key, state);
        foreach (var origin in evaluator.InputOrigins(dictionary, state))
        {
            var storage = new KeyedCollectionKeys(origin);
            state.Assign(storage, state.Get(storage) & evidence, state.GetOrigins(storage).Union(keyOrigins));
        }
    }

    private ImmutableHashSet<IOperation> CapturedKeyOrigins(IOperation key, QueryState state) => evaluator.HasReferenceElements
        ? evaluator.ElementCollectionOrigins(key, state).Union(evaluator.InputOrigins(key, state)) : [];

    private ImmutableHashSet<IOperation> DictionaryKeyOrigins(IEnumerable<IOperation> sources, QueryState state)
    {
        var pending = new Queue<IOperation>(sources);
        var visited = new HashSet<IOperation>();
        var keys = ImmutableHashSet.CreateBuilder<IOperation>();
        while (pending.Count > 0)
        {
            var source = pending.Dequeue();
            if (!visited.Add(source))
            {
                continue;
            }

            if (evaluator.PairKey(source) is { } key)
            {
                keys.UnionWith(CapturedKeyOrigins(key, state));
                continue;
            }

            keys.UnionWith(QueryValue.KeyOrigins([source], state));
            var entries = PersistenceOperations.LiteralCollectionElements(source) ?? evaluator.InputOrigins(source, state);
            foreach (var entry in entries)
            {
                pending.Enqueue(entry);
            }
        }

        return keys.ToImmutable();
    }

    private QueryState? AnalyzeLocalFunction(IMethodSymbol method, IOperation call, QueryState state, bool bindArguments = true,
        Callback callback = default, QueryState? exceptional = null, Action<QueryState>? onEscape = null)
    {
        var definition = method.OriginalDefinition;
        var function = LocalFunctionGraph(definition);
        return function is null ? null : AnalyzeFunction(function, definition, call, state, bindArguments: bindArguments, callback: callback,
            constructedMethod: method, exceptional: exceptional, onEscape: onEscape);
    }

    private ControlFlowGraph? LocalFunctionGraph(IMethodSymbol method)
    {
        return functions.LocalFunctionOwners.TryGetValue(method, out var owner)
            ? owner.GetLocalFunctionControlFlowGraph(method, cancellationToken) : null;
    }

    private QueryState? AnalyzeSourceHelper(IMethodSymbol method, IMethodSymbol constructedMethod, IOperation call, QueryState state,
        IOperation? receiver, bool bindArguments = true, Callback callback = default, QueryState? exceptional = null)
    {
        var helper = SourceHelperGraph(method);
        if (helper is not null)
        {
            QueryState? escaped = null;
            return AnalyzeFunction(helper, method, call, state, bindArguments: bindArguments, callback: callback, receiver: receiver,
                constructedMethod: constructedMethod, exceptional: exceptional, onEscape: exit => escaped = exit) ?? escaped;
        }

        return method.MethodKind == MethodKind.Constructor && receiver is not null
            ? AnalyzeConstructorWithoutBody(method, constructedMethod, call, receiver, state, exceptional) : null;
    }

    private QueryState? AnalyzeConstructorWithoutBody(IMethodSymbol method, IMethodSymbol constructedMethod, IOperation call,
        IOperation receiver, QueryState state, QueryState? exceptional)
    {
        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = state.Copy();
            foreach (var (parameter, argument) in BoundArguments(method, call))
            {
                Assign(entry, parameter, argument);
                if (UsesValueMemberStorage(parameter.Type))
                {
                    entry.CopyMemberValues([argument], parameter, state);
                }
            }

            var instance = new QueryValue.CallbackArgument(evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
            AssignPositionalProperties(method, instance.Origins, entry);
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

    private void AssignPositionalProperties(IMethodSymbol constructor, ImmutableHashSet<IOperation> instances, QueryState entry)
    {
        if (constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not RecordDeclarationSyntax { ParameterList: not null })
        {
            return;
        }

        foreach (var parameter in constructor.Parameters)
        {
            var property = constructor.ContainingType.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault(member =>
                member.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax(cancellationToken) is ParameterSyntax));
            if (property is null)
            {
                continue;
            }

            foreach (var instance in instances)
            {
                var slot = new ObjectMember(instance, property.OriginalDefinition);
                entry.Assign(slot, entry.Get(parameter), entry.GetOrigins(parameter));
                if (UsesValueMemberStorage(property.Type))
                {
                    entry.CopyMemberValues([parameter], slot);
                }
            }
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
            ? AnalyzeSourceHelper(method, constructor, creation, state, receiver: creation, bindArguments: false, exceptional: exceptional)
            : state;
    }

    private QueryState? AnalyzeInstanceInitializers(INamedTypeSymbol type, QueryValue bound, QueryState entry,
        QueryValue.CallbackArgument receiver, QueryState? exceptional)
    {
        if (!functions.Initializers.TryGetValue(type, out var initializers))
        {
            initializers = [.. bound.MemberInitializers(type, isStatic: false, cancellationToken)];
            functions.Initializers.Add(type, initializers);
        }

        return AnalyzeInitializers(initializers, bound, entry, exceptional, receiver);
    }

    private void ApplyTypeInitializer(INamedTypeSymbol type, QueryState state, QueryState? exceptional, bool staticFieldAccess = false)
    {
        type = evaluator.ResolveBoundNamedType(type);
        var definition = type.OriginalDefinition;
        var marker = new InitializedType(type);
        if (definition.DeclaringSyntaxReferences.IsEmpty || state.Get(marker) == QueryEvidenceFlags.Both)
        {
            return;
        }

        var (Explicit, MayThrow, Graphs) = TypeInitializer(definition);
        if ((!Explicit && !staticFieldAccess) || Graphs.IsEmpty)
        {
            return;
        }

        state.Assign(marker, QueryEvidenceFlags.Both, []);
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

    private QueryState? AnalyzeInitializers(ImmutableArray<ControlFlowGraph> initializers, QueryValue bound, QueryState entry,
        QueryState? exceptional, QueryValue.CallbackArgument? receiver = null)
    {
        foreach (var initializer in initializers)
        {
            if (receiver is { } instance)
            {
                entry.AssignReceiver(initializer, instance.Evidence, instance.Origins);
            }

            var result = new QueryFlow(initializer, bound, functions, cancellationToken)
                .AnalyzeRegion(initializer.Root, entry, captureExceptions: exceptional is not null);
            if (result.EscapedException is { } escaped)
            {
                exceptional!.Intersect(escaped);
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
        receiver = PersistenceOperations.UnwrapBuiltInConversions(receiver)!;
        state.Forget(call);
        if (AnalyzeVirtualCall(call, receiver, state, exceptional) is { } result)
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
        if (AnalyzeVirtualCall(call, receiver, state, exceptional) is { } result)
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

    private QueryState? AnalyzeVirtualCall(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        if (evaluator.ExactReceiverType(receiver, state) is not { } type)
        {
            return null;
        }

        var implementation = QueryValue.VirtualImplementation(type, call.TargetMethod);
        return TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            ? AnalyzeFunction(body, method, call, state, receiver: receiver, constructedMethod: implementation, exceptional: exceptional) : null;
    }

    private void ApplyStringConversion(IOperation call, IOperation operand, QueryState state, QueryState? exceptional,
        bool formatting = false, bool allowsSpan = true, IOperation? provider = null)
    {
        var value = PersistenceOperations.UnwrapBuiltInConversions(operand)!;
        if (value.Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array or SpecialType.System_String }
            || PersistenceOperations.IsNullConstant(value))
        {
            return;
        }

        var type = evaluator.ExactReceiverType(operand, state);
        if (type is { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            if (HasNullValue(operand, state))
            {
                return;
            }

            type = evaluator.ResolveTypeParameter(nullable.TypeArguments[0]) as INamedTypeSymbol;
        }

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

            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
                && AnalyzeMethodEffects(body, method, call, state, operand, provider is not null && !method.Parameters.IsEmpty ? [provider] : [],
                    implementation, exceptional, bindArguments: false) is { } result)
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
            if (TryTupleElement(tuples, index, state, out _, out var origins) || TryTupleElement(operand, index, state, out _, out origins))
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

        var parent = type.BaseType!;
        if (parent.IsRecord)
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
            [.. RecordMemberSlots(receiver, member, state).SelectMany(slot => state.GetOrigins(slot))];

        ImmutableHashSet<IOperation> ReadProperty(IMethodSymbol getter)
        {
            var implementation = QueryValue.VirtualImplementation(actualType, getter)!;
            return implementation.AssociatedSymbol is IPropertySymbol property && QueryValue.IsAutoProperty(property)
                ? StoredValues(property) : ApplyPrinter(implementation, captureValue: true);
        }

        ImmutableHashSet<IOperation> ApplyPrinter(IMethodSymbol implementation, bool captureValue)
        {
            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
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
                var originType = PersistenceOperations.ArgumentValue(value).Type;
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
        var name = method.Name;
        var isString = method.ContainingType.SpecialType == SpecialType.System_String && method.IsStatic;
        if (evaluator.ConvertsObjectToString(method) && call.Argument(0) is { } converted)
        {
            ApplyObjectStringConversion(call, converted, state, exceptional);
        }
        else if ((name == "Format" && isString) || (name == "AppendFormat" && evaluator.IsStringBuilder(method.ContainingType)))
        {
            ApplyCompositeFormatting(call, state, exceptional);
        }
        else if ((name is "Join" or "Concat" && isString) || (name == "AppendJoin" && evaluator.IsStringBuilder(method.ContainingType)))
        {
            ApplyStringJoining(call, state, exceptional);
        }
        else if (name is "Append" or "Insert" && evaluator.IsStringBuilder(method.ContainingType) && call.Argument(ValueParameter) is { } value
            && PersistenceSymbols.IsSpecialType(call.Parameter(value)!.Type, SpecialType.System_Object))
        {
            ApplyStringConversion(call.Operation, value, state, exceptional);
        }
        else if (name == "AppendFormatted" && evaluator.IsStringBuilderHandler(method.ContainingType) && call.Argument(ValueParameter) is { } formatted)
        {
            ApplyStringConversion(call.Operation, formatted, state, exceptional, formatting: true);
        }
        else if (name is "Write" or "WriteLine" && evaluator.WritesFormattedText(call, state))
        {
            if (call.Argument("format") is not null)
            {
                ApplyCompositeFormatting(call, state, exceptional);
            }
            else if (call.Argument(ValueParameter) is { } text && PersistenceSymbols.IsSpecialType(call.Parameter(text)!.Type, SpecialType.System_Object))
            {
                ApplyStringConversion(call.Operation, text, state, exceptional, formatting: true, allowsSpan: false);
            }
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
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            && AnalyzeMethodEffects(body, method, call.Operation, state, value, method.Parameters.Length == 1 ? [provider] : [null, provider],
                implementation, exceptional, bindArguments: false) is { } result)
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
        var format = evaluator.FormatItems(call, state);
        if (format.IsNull)
        {
            return;
        }

        var provider = call.Argument("provider");
        var (formatters, providerCompleted) = provider is not null && evaluator.MayUseCustomFormatter(provider, state)
            ? ResolveFormatters(call.Operation, provider, state, exceptional) : (ImmutableHashSet<IOperation>.Empty, true);
        if (!providerCompleted || (format.IsKnown && format.Items.IsEmpty))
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
            if (!format.IsKnown)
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

            foreach (var (index, allowsSpan) in format.Items)
            {
                if (index < arguments.Length)
                {
                    Format(arguments[index], path, allowsSpan);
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
            if (!PersistenceOperations.IsNullConstant(formatter))
            {
                if (evaluator.ExactReceiverType(formatter, path) is not { } type)
                {
                    return Invalidate();
                }

                if (evaluator.CustomFormatterMethod(type) is not { } implementation)
                {
                    exceptional?.Intersect(path);
                    return path;
                }

                if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
                {
                    return Invalidate();
                }

                var callback = new Callback([], enumeratesResult: false, returnsResult: true);
                QueryState? escaped = null;
                if (AnalyzeFunction(body, method, call.Operation, path, bindArguments: false, callback: callback, receiver: formatter,
                    valueArguments: [null, argument, provider], constructedMethod: implementation, exceptional: exceptional,
                    onEscape: exit => escaped = exit) is { } formatted)
                {
                    var outputs = formatted.GetOrigins(call.Operation);
                    formatted.Forget(call.Operation);
                    path = formatted;
                    if (!outputs.IsEmpty && outputs.All(output => PersistenceOperations.ConstantValue(output) is string))
                    {
                        return path;
                    }
                }
                else if (escaped is not null)
                {
                    return escaped;
                }
            }

            ApplyStringConversion(call.Operation, argument, path, exceptional, formatting: true, allowsSpan: allowsSpan, provider: provider);
            return path;

            QueryState Invalidate()
            {
                InvalidateDynamicInput(formatter, path);
                InvalidateDynamicInput(argument, path);
                return path;
            }
        }
    }

    private (ImmutableHashSet<IOperation>? Formatters, bool Completed) ResolveFormatters(IInvocationOperation call, IArgumentOperation provider, QueryState state,
        QueryState? exceptional)
    {
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (evaluator.ExactReceiverType(provider.Value, state) is { } type && evaluator.FormatProviderMethod(type) is { } implementation
            && TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            QueryState? escaped = null;
            if (AnalyzeFunction(body, method, call, state, bindArguments: false, callback: callback, receiver: provider,
                constructedMethod: implementation, exceptional: exceptional, onEscape: exit => escaped = exit) is { } formatted)
            {
                var formatters = formatted.GetOrigins(call);
                formatted.Forget(call);
                state.ReplaceWith(formatted);
                return (formatters.IsEmpty ? null : formatters, true);
            }

            if (escaped is not null)
            {
                state.ReplaceWith(escaped);
                return (null, false);
            }
        }

        InvalidateDynamicInput(provider, state);
        return (null, true);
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

        var packedType = call.Parameter(values)!.Type;
        if (evaluator.StringSequenceElement(packedType) is { } element)
        {
            ApplyDeferredEffects(values, state, exceptional);
            ApplyEnumeratedStringValue(call.Operation, values, element, state, exceptional);
            return;
        }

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

        if (element.IsTupleType)
        {
            ApplyTuplePrinting((INamedTypeSymbol)element, call, values, state, exceptional);
        }
        else if (element is INamedTypeSymbol { IsSealed: true } type && evaluator.ObjectToString(type) is { } implementation)
        {
            var receiver = new QueryValue.CallbackArgument(evaluator.InputEvidence(values, state) & QueryEvidenceFlags.Mapped,
                [values]);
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
        var dispatches = !clone.ContainingType.IsSealed && QueryValue.DispatchesVirtually(clone);
        var dispatched = dispatches && evaluator.ExactReceiverType(source, state) is { } receiver
            ? QueryValue.VirtualImplementation(receiver, clone) : null;
        var type = (dispatched ?? clone).ContainingType;
        var opaqueCopy = dispatches && dispatched is null;
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.Length == 1
            && candidate.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, type));
        if (constructor is { IsImplicitlyDeclared: true })
        {
            state.CopyMemberValues(evaluator.InputOrigins(source, state), call);
        }
        else
        {
            state.ForgetMemberValues(call);
            QueryState? copied = null;
            if (TryGetSourceBody(constructor, out var method, out var body))
            {
                copied = AnalyzeMethodEffects(body, method, call, state, call, [source], constructor, exceptional);
            }

            if (copied is null)
            {
                opaqueCopy = true;
            }
            else
            {
                state.ReplaceWith(copied);
            }
        }

        if (opaqueCopy)
        {
            InvalidateExposedValue(source, state);
        }
    }

    private bool TryGetSourceBody(IMethodSymbol? implementation, out IMethodSymbol method, out ControlFlowGraph body,
        bool dispatchResolved = false)
    {
        if (evaluator.SourceHelper(implementation, dispatchResolved) is { } declaration && SourceHelperGraph(declaration) is { } sourceGraph)
        {
            method = declaration;
            body = sourceGraph;
            return true;
        }

        method = null!;
        body = null!;
        return false;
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
        var virtualDispatch = receiver is not null && receiver.Syntax is not BaseExpressionSyntax && QueryValue.DispatchesVirtually(accessor);
        var resolved = !virtualDispatch;
        if (virtualDispatch && evaluator.ExactReceiverType(receiver!, state) is { } type
            && QueryValue.VirtualImplementation(type, accessor!) is { } target)
        {
            implementation = target;
            resolved = true;
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: resolved))
        {
            if (virtualDispatch && (!resolved || implementation!.AssociatedSymbol is not IPropertySymbol property || !QueryValue.IsAutoProperty(property))
                && evaluator.CanRepresentElement(receiver!.Type))
            {
                InvalidateExposedValue(receiver, state);
            }

            return false;
        }

        var values = method.MethodKind == MethodKind.PropertyGet ? [] : ImmutableArray.Create(assignedValue);
        var result = AnalyzeMethodEffects(body, method, call, state, receiver, values, implementation, exceptional);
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
        bool lifted, QueryState? exceptional)
    {
        if (lifted && operands.OfType<IOperation>().Any(operand => HasNullValue(operand, state)))
        {
            state.ForgetSourceResult(operation);
            return;
        }

        if (symbol.IsStatic)
        {
            ApplyTypeInitializer(symbol.ContainingType, state, exceptional);
        }

        var receiver = symbol.IsStatic ? null : operands[0];
        var arguments = symbol.IsStatic ? operands : operands.RemoveAt(0);
        if (TryGetSourceBody(symbol, out var method, out var body)
            && AnalyzeMethodEffects(body, method, operation, state, receiver, arguments, symbol, exceptional) is { } result)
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

        if (receiver is null)
        {
            state.StoreSourceResult(operation, state.Get(operation), state.GetOrigins(operation));
        }
        else
        {
            state.StoreSourceResult(operation, evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
        }
    }

    private static bool ReadsMember(IOperation target)
    {
        while (target.Parent is ITupleOperation or IDeclarationExpressionOperation)
        {
            target = target.Parent;
        }

        return target.Parent is not IAssignmentOperation assignment
            || assignment.Target != target || assignment is not (ISimpleAssignmentOperation or IDeconstructionAssignmentOperation);
    }

    private IEventSymbol? FieldLikeEventForSubscription(IEventReferenceOperation reference, IMethodSymbol? accessor, QueryState state)
    {
        var symbol = reference.Event;
        if (reference.Instance is { } instance && instance.Syntax is not BaseExpressionSyntax
            && QueryValue.DispatchesVirtually(accessor)
            && evaluator.ExactReceiverType(instance, state) is { } receiver
            && QueryValue.VirtualImplementation(receiver, accessor)?.AssociatedSymbol is IEventSymbol implementation)
        {
            symbol = implementation;
        }

        return evaluator.GetFieldLikeEvent(symbol);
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
            case IPropertySymbol property when QueryValue.IsAutoProperty(property):
                ReadMember(operation, property, receiver, state);
                return;
        }

        InvalidateDynamicInput(receiver, state);
    }

    private void ApplyDelegate(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        var targets = evaluator.CallableOrigins(call.Instance!, state);
        var effects = targets.Select(target => AnalyzeDelegateTarget(target, call, state, bindArguments: true, exceptional: exceptional)
            ?? UnknownCallEffects(call, state));
        state.ReplaceWith(Merge(effects) ?? UnknownCallEffects(call, state));
    }

    private static ImmutableArray<IArgumentOperation> CallArguments(IOperation call) => call.Kind switch
    {
        OperationKind.Invocation => ((IInvocationOperation)call).Arguments,
        OperationKind.ObjectCreation => ((IObjectCreationOperation)call).Arguments,
        OperationKind.PropertyReference => ((IPropertyReferenceOperation)call).Arguments,
        _ => []
    };

    private static IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> BoundArguments(IMethodSymbol method, IOperation call)
    {
        foreach (var argument in CallArguments(call))
        {
            if (argument.Parameter is { Ordinal: var index } && index < method.Parameters.Length)
            {
                yield return (method.Parameters[index], argument);
            }
        }
    }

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
        var collections = evaluator.IsCollectionType(value.Type) ? origins : [.. origins.Where(origin => evaluator.IsCollectionType(origin.Type))];
        if (!collections.IsEmpty)
        {
            state.InvalidateContents(collections, QueryEvidenceFlags.Both);
        }

        if (evaluator.HasReferenceElements)
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, state));
        }
    }

    private void InvalidateExposedValue(IOperation operation, QueryState state, ITypeSymbol? valueType = null)
    {
        var value = PersistenceOperations.ArgumentValue(operation);
        valueType ??= value.Type;
        if (evaluator.IsCollectionType(valueType))
        {
            Invalidate(state, operation, QueryEvidenceFlags.Both);
        }

        if (PersistenceSymbols.IsReferenceType(valueType))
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
            _ when PersistenceOperations.IsNullConstant(target) => state.Copy(),
            IFlowAnonymousFunctionOperation anonymous when AnonymousFunctionGraph(anonymous) is { } body =>
                AnalyzeFunction(body, anonymous.Symbol, call, state,
                    bindArguments: bindArguments, callback: callback, exceptional: exceptional),
            IAnonymousFunctionOperation anonymous => AnalyzeUnloweredCallback(anonymous, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local =>
                AnalyzeLocalFunction(local.Method, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation source when !HasBoundExtensionReceiver(source) && evaluator.SourceHelper(source.Method) is { } helper =>
                AnalyzeSourceHelper(helper, source.Method, call, state, source.Method.IsStatic ? null : source, bindArguments, callback, exceptional),
            IMethodReferenceOperation method when call is IInvocationOperation invocation =>
                ApplyMethodGroup(method, invocation, state, bindArguments, callback, exceptional),
            _ => null
        };

        QueryState Invoke(IEnumerable<IOperation> targets, QueryState input) => Merge(targets.Select(candidate =>
            AnalyzeDelegateTarget(candidate, call, input, bindArguments, callback, exceptional) ?? Unresolved(input))) ?? Unresolved(input);

        QueryState Unresolved(QueryState input) => bindArguments ? UnknownCallEffects(call, input) : UnknownCallback(call, input, callback);
    }

    private QueryState AnalyzeUnloweredCallback(IAnonymousFunctionOperation anonymous, IOperation call, QueryState state,
        bool bindArguments, Callback callback, QueryState? exceptional)
    {
        var input = bindArguments ? UnknownCallEffects(call, state) : UnknownCallback(call, state, callback);
        var operations = anonymous.Body.Operations;
        if (anonymous.Symbol.Parameters.IsEmpty && operations.Length == 2 && operations[0] is IExpressionStatementOperation expression
            && operations[1] is IReturnOperation { IsImplicit: true }
            && !expression.DescendantsAndSelf().Any(RequiresFlowGraph))
        {
            ApplyEffects(expression, input, exceptional, null);
            return input;
        }

        foreach (var operation in anonymous.Body.Descendants())
        {
            if (operation is ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation)
            {
                InvalidateDynamicInput(operation, input);
                if (!ReadsMember(operation) && Storage(operation) is { } storage)
                {
                    input.ForgetStorage(storage);
                }
            }
        }

        return input;

        static bool RequiresFlowGraph(IOperation operation) => s_branchingOperationKinds.Contains(operation.Kind)
            || (operation.Kind == OperationKind.Binary
                && ((IBinaryOperation)operation).OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr);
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
            if (PersistenceOperations.IsNullConstant(target))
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

    private bool SameDelegate(IOperation? left, IOperation? right)
    {
        if (left == right)
        {
            return left is not null;
        }

        if (left is not IMethodReferenceOperation first || right is not IMethodReferenceOperation second
            || !PersistenceSymbols.Equal(first.Method, second.Method))
        {
            return false;
        }

        if (first.Method.MethodKind == MethodKind.LocalFunction)
        {
            return true;
        }

        return first.Method.IsStatic
            ? !HasBoundExtensionReceiver(first) && !HasBoundExtensionReceiver(second)
            : first.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                && second.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
    }

    private QueryState ApplyMethodGroup(IMethodReferenceOperation reference, IInvocationOperation call, QueryState state, bool bindArguments,
        Callback callback, QueryState? exceptional)
    {
        var effects = bindArguments ? state.Copy() : UnknownCallback(call, state, callback);
        var mutation = CollectionMutation(reference.Method);
        if (mutation != QueryEvidenceFlags.None)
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
        new(call, reference, HasBoundExtensionReceiver(reference));

    private bool BindCollectionReference(QueryValue.InvocationTarget call, QueryState state)
    {
        if (evaluator.ReferencedDictionary(call) is { } dictionary)
        {
            var owners = evaluator.InputOrigins(dictionary, state).DefaultIfEmpty(dictionary).ToImmutableHashSet();
            var values = StoredDictionaryValues(owners, state).ToImmutableHashSet();
            var evidence = values.Aggregate(QueryEvidenceFlags.Mapped, (known, value) => known & evaluator.Evaluate(value, state));
            if (call.Method.Name == "GetValueRefOrAddDefault")
            {
                foreach (var owner in owners)
                {
                    state.Forget(new EmptyCollection(owner));
                }

                if (call.Method.ReturnType.IsValueType)
                {
                    evidence = QueryEvidenceFlags.None;
                }
            }

            state.StoreDictionaryReference(call.Operation, evidence, owners, values);
            return true;
        }

        if (evaluator.ReferencedCollection(call) is not { } source)
        {
            return false;
        }

        state.StoreElement(call.Operation, evaluator.InputEvidence(source, state) & QueryEvidenceFlags.Mapped, evaluator.InputOrigins(source, state));
        return true;
    }

    private void ApplyInvocationEffects(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        evaluator.RememberBufferedInput(call, state);
        ApplyTextFormatting(call, state, exceptional);
        ApplyDirectDefaultComparer(call, state, exceptional);
        ApplyFrameworkHashing(call, state, exceptional);
        if (call.Method is { Name: nameof(object.Equals), IsStatic: true, ContainingType.SpecialType: SpecialType.System_Object }
            && call.Argument(0) is { } left && call.Argument(1) is { } right)
        {
            ApplyObjectEquality(call.Operation, left, right, state, exceptional);
        }

        if (CapturesTupleInputs(call, state))
        {
            evaluator.CaptureTupleInputs(call, state);
        }

        if (evaluator.RecoversBackingArray(call.Method) && call.Argument(0) is { } memory && call.Argument(1) is { } segment)
        {
            WriteFrameworkOutput(segment.Value, evaluator.Evaluate(memory, state), evaluator.Origins(memory, state), state);
        }

        if (evaluator.CollectionLookupOutput(call) is { } actual)
        {
            var origin = call.Receiver is IMethodReferenceOperation reference ? (IOperation)reference : call.Operation;
            WriteFrameworkOutput(actual.Value, evaluator.InputEvidence(call.Source, state) & QueryEvidenceFlags.Mapped, [origin], state);
        }

        if (evaluator.SetsListCount(call.Method) && call.Argument(0) is { } list && call.Argument(1) is { } requestedCount
            && CountCanGrow(list, requestedCount.Value, state))
        {
            Invalidate(state, list, QueryEvidenceFlags.Both);
        }

        var convertsCollection = evaluator.IsCollectionConversion(call.Method);
        if (evaluator.Selector(call) is { } selector && call.Source is { } selectedFrom)
        {
            var targets = evaluator.CallableOrigins(selector, state);
            var indexed = IsIndexedSequence(selectedFrom, state);
            var identity = targets.Count > 0 && targets.All(target => IsIdentityProjection(target) || indexed && IsIdentityProjection(target, 1));
            var evidence = identity
                ? evaluator.InputEvidence(selectedFrom, state) : QueryEvidenceFlags.None;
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
            if (PersistenceOperations.IntConstant(call.Argument("index")?.Value) is not { } index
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

        ApplyStoredInvocationComparers(call, state, exceptional);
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

    private void WriteFrameworkOutput(IOperation target, QueryEvidenceFlags evidence, ImmutableHashSet<IOperation> origins, QueryState state)
    {
        if (ResolvedStorage(target, state) is { } storage)
        {
            state.AssignStorage(storage, evidence, origins);
            return;
        }

        AssignMemberSlots([.. StorageLocations(target, state).OfType<ObjectMember>()], evidence, origins, state);
    }

    private void ApplyDirectDefaultComparer(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Method.Name is not ("GetHashCode" or nameof(object.Equals) or "Compare") || call.Argument(0) is not { } first)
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
        if (!evaluator.HashesArguments(call.Method))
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
                    hashesOnly: true, comparerContract: call.Parameter(comparer)!.Type)
                    .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method))));
            }

            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
    }

    private QueryValue.CallbackArgument ComparerOperand(IArgumentOperation argument, QueryValue.DefaultComparerCallback method, QueryState state) =>
        new(evaluator.InputEvidence(argument, state), method.Components.IsDefaultOrEmpty ? evaluator.InputOrigins(argument, state) : [argument]);

    private bool HasNullValue(IOperation operation, QueryState state) => PersistenceOperations.IsNullConstant(PersistenceOperations.ArgumentValue(operation))
        || AllOriginsNull(evaluator.InputOrigins(operation, state));

    private static bool AllOriginsNull(ImmutableHashSet<IOperation> origins) =>
        !origins.IsEmpty && origins.All(PersistenceOperations.IsNullConstant);

    private void ApplyObjectEquality(IInvocationOperation call, IArgumentOperation left, IArgumentOperation right, QueryState state,
        QueryState? exceptional)
    {
        var leftOrigins = evaluator.InputOrigins(left, state);
        var rightOrigins = evaluator.InputOrigins(right, state);
        if (AllOriginsNull(leftOrigins) || AllOriginsNull(rightOrigins))
        {
            return;
        }

        var leftValue = PersistenceOperations.UnwrapBuiltInConversions(left.Value);
        var rightValue = PersistenceOperations.UnwrapBuiltInConversions(right.Value);
        if (PersistenceSymbols.IsReferenceType(leftValue!.Type) && PersistenceSymbols.IsReferenceType(rightValue!.Type))
        {
            var storage = QueryValue.TupleVariable(leftValue);
            if ((storage is not null && Equals(storage, QueryValue.TupleVariable(rightValue)))
                || (leftOrigins.Count == 1 && leftOrigins.SetEquals(rightOrigins) && PersistenceSymbols.IsReferenceType(leftOrigins.Single().Type)))
            {
                return;
            }
        }

        if (evaluator.ExactReceiverType(left.Value, state) is { } type && evaluator.ObjectEquals(type) is { } implementation)
        {
            if (type.SpecialType != SpecialType.None || implementation.IsImplicitlyDeclared
                || implementation.ContainingType.SpecialType == SpecialType.System_Object)
            {
                return;
            }

            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
                && AnalyzeMethodEffects(body, method, call, state, left, [right], implementation, exceptional, bindArguments: false) is { } result)
            {
                state.ReplaceWith(result);
                return;
            }
        }

        InvalidateDynamicInput(left, state);
        InvalidateDynamicInput(right, state);
    }

    private void ApplyParallelInvoke(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var effects = evaluator.InputOrigins(call.Argument("actions"), state).Select(group =>
        {
            var input = state.Copy();
            var members = PersistenceOperations.LiteralCollectionElements(group)?.ToArray() ?? [];
            var callbacks = ActionElements(members, input).SelectMany(member => evaluator.CallableOrigins(member, input).DefaultIfEmpty()
                .Select(target => (Target: (IOperation?)target, Callback: default(Callback))));
            var count = members.Length == 1 && members[0] is not ISpreadOperation ? (int?)1 : null;
            ApplyCallbackTargets(call.Operation, input, callbacks, count, exceptional);
            return input;
        });
        if (Merge(effects) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }

    private IEnumerable<IOperation> ActionElements(IEnumerable<IOperation> members, QueryState state)
    {
        var pending = new Queue<IOperation>(members);
        var spreads = new HashSet<ISpreadOperation>();
        while (pending.Count > 0)
        {
            var element = pending.Dequeue();
            if (element is not ISpreadOperation spread)
            {
                yield return element;
                continue;
            }

            if (spreads.Add(spread))
            {
                foreach (var member in evaluator.InputOrigins(spread.Operand, state)
                    .SelectMany(origin => PersistenceOperations.LiteralCollectionElements(origin) ?? []))
                {
                    pending.Enqueue(member);
                }
            }
        }
    }

    private void RecordTransferredElements(IOperation destination, IOperation? element, IOperation? sequence, QueryState state)
    {
        var sources = sequence is not null ? [.. MaterializedOrigins([sequence], state)] : ImmutableHashSet<IOperation>.Empty;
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
        if (PersistenceOperations.IntConstant(value) is <= 0)
        {
            return false;
        }

        var bound = value is IBinaryOperation { OperatorMethod: null, RightOperand.ConstantValue: { HasValue: true, Value: int amount } } arithmetic
            && ((arithmetic.OperatorKind == BinaryOperatorKind.Subtract && amount >= 0)
                || (arithmetic.OperatorKind == BinaryOperatorKind.Add && amount <= 0)) ? arithmetic.LeftOperand : value;
        if (Storage(list.Value) is not ISymbol listVariable
            || bound is not IPropertyReferenceOperation { Instance: { } source } property || !evaluator.IsListCount(property.Property))
        {
            return true;
        }

        if (PersistenceSymbols.Equal(listVariable, Storage(source) as ISymbol))
        {
            return false;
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

    private ControlFlowGraph? AnonymousFunctionGraph(IFlowAnonymousFunctionOperation function) =>
        functions.AnonymousOwners.TryGetValue(function, out var owner) ? owner.GetAnonymousFunctionControlFlowGraph(function, cancellationToken) : null;

    private bool IsIdentityProjection(IOperation target, int? tupleItem = null) => target switch
    {
        IFlowAnonymousFunctionOperation anonymous when AnonymousFunctionGraph(anonymous) is { } body =>
            IdentitySelector.ReturnsElement(body, anonymous.Symbol, tupleItem),
        IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local
            when LocalFunctionGraph(local.Method.OriginalDefinition) is { } function => IdentitySelector.ReturnsElement(function, local.Method.OriginalDefinition, tupleItem),
        IMethodReferenceOperation reference when !HasBoundExtensionReceiver(reference)
            && TryGetSourceBody(reference.Method, out var method, out var body, dispatchResolved: !reference.IsVirtual)
            => IdentitySelector.ReturnsElement(body, method, tupleItem),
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
            state.Assign(keyStorage, QueryEvidenceFlags.Mapped, []);
        }

        var usesCallbackValues = convertsCollection || projectsElements || valueSelector is not null;
        var conversionSorting = QueryEvidenceFlags.None;
        if (convertsCollection || (projectsElements && call.Method.Name == "Select"))
        {
            conversionSorting = count is 0 ? QueryEvidenceFlags.Sorted : state.Get(call.Operation) & QueryEvidenceFlags.Sorted;
        }

        if (usesCallbackValues)
        {
            state.Assign(call.Operation, QueryEvidenceFlags.Mapped, []);
        }
        else if (createsKeyedCollection)
        {
            var groupOrigins = projectsGroups ? evaluator.InputOrigins(call.Source, state) : [];
            state.Assign(call.Operation, evaluator.InputEvidence(call.Source, state) & QueryEvidenceFlags.Mapped, groupOrigins);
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
            state.Assign(call.Operation, QueryEvidenceFlags.Mapped, []);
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

            var evidence = conversionSorting | (state.Get(call.Operation) & QueryEvidenceFlags.Mapped);
            state.Assign(call.Operation, evidence, [call.Operation]);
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
        var source = selectedSource ?? call.Source;
        if ((comparers.Length == 0 && defaultMethods.Length == 0) || source is null)
        {
            return false;
        }

        var arguments = comparedValues.IsDefault ? [] : comparedValues;
        var compareSpanHead = false;
        var compareSpanTail = true;
        if (comparedValues.IsDefault)
        {
            if (evaluator.KeyedEqualityType(call) is not null)
            {
                var keys = new KeyedCollectionKeys(call.Operation);
                var sources = evaluator.InputOrigins(source, state);
                var selected = call.Argument("keySelector") is not null;
                var origins = selected ? state.GetOrigins(keys) : [.. QueryValue.KeyOrigins(sources, state)];
                var evidence = selected ? state.Get(keys) : QueryValue.KeyEvidence(sources, state);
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
                && state.GetOrigins(orderingKey) is var selectedKeys && !selectedKeys.IsEmpty)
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
                    .Where(origin => state.Get(new EmptyCollection(origin)) != QueryEvidenceFlags.Both).ToImmutableHashSet();
                if (populated.IsEmpty || HasNullValue(searchedItem, state))
                {
                    return false;
                }

                arguments = [new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryEvidenceFlags.Mapped, populated), Value(searchedItem)];
            }
            else if (evaluator.IsDictionaryValueSearch(call.Method) && call.Argument(0) is { } searchedValue)
            {
                var values = StoredDictionaryValues(evaluator.InputOrigins(source, state).DefaultIfEmpty(source), state)
                    .Where(value => !PersistenceOperations.IsNullConstant(value)).ToImmutableHashSet();
                if (values.IsEmpty || HasNullValue(searchedValue, state))
                {
                    return false;
                }

                arguments = [new QueryValue.CallbackArgument(QueryEvidenceFlags.None, values), Value(searchedValue)];
            }
            else if (call.Method.Name is "Contains" or "ContainsAsync" or "IndexOf" or "LastIndexOf" or "Remove" && call.SecondInput is { } searched)
            {
                arguments = [Element(source), Value(searched)];
            }
            else if (call.Method.Name is "SequenceEqual" or "SequenceEqualAsync" && (selectedSecond ?? call.SecondInput) is { } second)
            {
                arguments = [Element(source), Element(second)];
            }
            else if (call.Method.Name == "BinarySearch" && (call.Argument("item") ?? call.Argument(ValueParameter)) is { } sought)
            {
                arguments = evaluator.IsMemoryExtension(call.Method) ? [Value(sought), Element(source)] : [Element(source), Value(sought)];
            }
            else
            {
                var selectors = new[] { call.Argument("keySelector"), call.Argument("outerKeySelector"), call.Argument("innerKeySelector") }
                    .OfType<IArgumentOperation>();
                if (selectors.All(selector =>
                    {
                        var targets = evaluator.CallableOrigins(selector, state);
                        return !targets.IsEmpty && targets.All(target => IsIdentityProjection(target));
                    }))
                {
                    var sources = evaluator.EnumerationSources(call).Concat(evaluator.DeferredSecondarySources(call)).Append(source).ToImmutableHashSet();
                    var evidence = sources.Aggregate(QueryEvidenceFlags.Mapped, (known, input) => known & evaluator.InputEvidence(input, state));
                    var element = new QueryValue.CallbackArgument(evidence, sources);
                    arguments = [element, element];
                }
            }
        }

        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false);
        var targets = comparers.SelectMany(argument => evaluator.ComparerCallbacks(call, argument, state))
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
        if (arguments.Length == 2)
        {
            if (compareSpanHead)
            {
                targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[1], arguments[0], state));
            }

            if (compareSpanTail)
            {
                targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[0], arguments[1], state));
            }
        }

        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);

        QueryValue.CallbackArgument Element(IOperation sequence) =>
            evaluator.ElementArgument(sequence, state);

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
            ? DictionaryKeyOrigins(evaluator.InputOrigins(source, state), state) : [source];
        var element = new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryEvidenceFlags.Mapped, origins);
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

        ApplyStoredComparers(collection, [collection], spread ?? element, state, exceptional, bulk: count != 1);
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

        if (insertion is null || IsOmittedPartialMethod(insertion) || evaluator.SourceHelper(insertion, dispatchResolved: true) is null)
        {
            return;
        }

        var spread = (element as ISpreadOperation)?.Operand;
        var count = spread is null ? 1 : evaluator.KnownElementCount(spread);
        if (count == 0)
        {
            return;
        }

        var receiver = new QueryValue.CallbackArgument(QueryEvidenceFlags.None, [collection]);
        var value = spread is null ? new QueryValue.CallbackArgument(evaluator.InputEvidence(element, state), evaluator.InputOrigins(element, state))
            : new QueryValue.CallbackArgument(evaluator.InputEvidence(spread, state) & QueryEvidenceFlags.Mapped, [spread]);
        var arguments = insertion.IsExtensionMethod ? ImmutableArray.Create(receiver, value) : [value];
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false, sourceMethod: insertion,
            boundReceiver: insertion.IsStatic ? null : receiver);
        ApplyCallbackTargets(collection, state, [(element, callback)], count, exceptional);
    }

    private void ApplyCollectionBuilder(ICollectionExpressionOperation collection, QueryState state, QueryState? exceptional)
    {
        if (collection.ConstructMethod is not { IsStatic: true } factory || !TryGetSourceBody(factory, out var method, out var body))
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
                        evidence = QueryEvidenceFlags.None;
                    }
                }
                else if (TryTupleElement(value, index, state, out var componentEvidence, out var componentOrigins))
                {
                    origins.UnionWith(componentOrigins);
                    evidence &= componentEvidence;
                }
                else
                {
                    evidence = QueryEvidenceFlags.None;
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

            var sources = PersistenceOperations.LiteralCollectionElements(value)
                ?? evaluator.InputOrigins(evaluator.ElementSource(value) ?? value, state).Concat(state.CopiedElementOrigins(value));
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
            ? QueryEvidenceFlags.Both : QueryEvidenceFlags.None, []);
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
        if (call.Method.Name == nameof(Array.Clear) && owners.Count == 1)
        {
            var owner = owners.Single();
            state.Assign(new EmptyCollection(owner), QueryEvidenceFlags.Both, []);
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

    private void ApplyStoredInvocationComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Receiver is not { } receiver || !evaluator.IsComparerCollection(call.Method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(receiver, state);
        if (call.Method.Name == nameof(Array.Clear) && owners.Count == 1)
        {
            var owner = owners.Single();
            state.Assign(new EmptyCollection(owner), QueryEvidenceFlags.Both, []);
            state.Forget(new KeyedCollectionKeys(owner));
            if (evaluator.IsDictionary(call.Method.ContainingType))
            {
                state.Assign(new DictionaryValues(owner), QueryEvidenceFlags.None, []);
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
            owners = [.. owners.Where(owner => state.Get(new EmptyCollection(owner)) != QueryEvidenceFlags.Both)];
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
                    state.Assign(keys, QueryEvidenceFlags.Mapped, state.GetOrigins(keys).Add(value));
                }
            }
        }
    }

    private static IEnumerable<IOperation> StoredDictionaryValues(IEnumerable<IOperation> owners, QueryState state) =>
        owners.SelectMany(owner => state.HasValue(new DictionaryValues(owner)) ? state.GetOrigins(new DictionaryValues(owner)) : [owner]);

    private void RecordDictionaryValues(IOperation owner, IOperation value, QueryState state, QueryState input)
    {
        var origins = evaluator.InputOrigins(value, input);
        foreach (var dictionary in evaluator.InputOrigins(owner, input))
        {
            var slot = new DictionaryValues(dictionary);
            state.Assign(slot, QueryEvidenceFlags.None, state.GetOrigins(slot).Union(origins));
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
            if (QueryValue.HasBufferedInput(receiver, input))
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
                ApplyStoredComparers(call.Operation, [receiver], value, input, exceptional, bulk: false);
                return input;
            }

            var implementation = evaluator.CollectionContainsImplementation(receiver, call.Method, input);
            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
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
        var candidate = new QueryValue.CallbackArgument(evaluator.InputEvidence(value, state) & QueryEvidenceFlags.Mapped,
            evaluator.InputOrigins(value, state));
        ApplyCallbackTargets(call, state, owners.SelectMany(Callbacks), count: null, exceptional);

        IEnumerable<(IOperation? Target, Callback Callback)> Callbacks(IOperation owner)
        {
            var compare = bulk || state.Get(new EmptyCollection(owner)) != QueryEvidenceFlags.Both;
            var entries = evaluator.IsDictionary(owner.Type) ? QueryValue.KeyOrigins([owner], state).ToImmutableHashSet() : [owner];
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
                var equalityMethod = method.Name == nameof(object.Equals) || method.ExplicitInterfaceImplementations.Any(member => member.Name == nameof(object.Equals));
                var key = target.Components.IsDefaultOrEmpty ? candidate
                    : new QueryValue.CallbackArgument(candidate.Evidence, [value]);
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

        var possible = Invoke(state, initial: true);
        if (count is null)
        {
            possible.Intersect(state);
        }

        if (count != 1)
        {
            while (true)
            {
                var next = Invoke(possible, initial: false);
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

        QueryState Invoke(QueryState input, bool initial) => Merge(targets.Select(target =>
        {
            var callback = target.Callback.ForInvocation(initial);
            return (target.Target is { } operation ? AnalyzeCallbackTarget(operation, call, input, callback, exceptional) : null)
                ?? UnknownCallback(call, input, callback);
        }))!;
    }

    private QueryState? AnalyzeCallbackTarget(IOperation operation, IOperation call, QueryState state, Callback callback, QueryState? exceptional)
    {
        if (callback.SourceMethod is not { } implementation)
        {
            return AnalyzeDelegateTarget(operation, call, state, bindArguments: false, callback: callback, exceptional: exceptional);
        }

        return TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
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
            unknown.Assign(call, QueryEvidenceFlags.None, unknown.GetOrigins(call));
        }

        if (callback.ReturnsKey)
        {
            var storage = new KeyedCollectionKeys(call);
            unknown.Assign(storage, QueryEvidenceFlags.None, unknown.GetOrigins(storage));
        }

        return unknown;
    }

    private QueryState? AnalyzeMethodEffects(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        IOperation? receiver, ImmutableArray<IOperation?> arguments, IMethodSymbol? constructedMethod, QueryState? exceptional,
        bool bindArguments = true)
    {
        QueryState? escaped = null;
        return AnalyzeFunction(function, method, call, state, bindArguments: bindArguments, receiver: receiver,
            valueArguments: arguments, constructedMethod: constructedMethod, exceptional: exceptional, onEscape: exit => escaped = exit) ?? escaped;
    }

    private QueryState? AnalyzeFunction(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        bool enumerate = false, bool bindArguments = true, Callback callback = default, IOperation? receiver = null,
        ImmutableArray<IOperation?> valueArguments = default, IMethodSymbol? constructedMethod = null, QueryState? exceptional = null,
        Action<QueryState>? onEscape = null)
    {
        var boundEvaluator = evaluator.WithMethodBinding(constructedMethod);
        var declaration = function.OriginalOperation.Syntax;
        var invocation = call as IInvocationOperation;
        var deferred = invocation is not null && IsIteratorBody(declaration);
        var arguments = bindArguments ? BoundArguments(method, call) : [];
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
        if (deferred && !enumerate)
        {
            var captured = state.Copy();
            if (!bindArguments)
            {
                return captured;
            }

            functions.RegisterIterator(invocation!, function, method, boundEvaluator);
            captured.Assign(call, QueryEvidenceFlags.Both, [call]);
            foreach (var (parameter, argument) in arguments)
            {
                Assign(captured, (call, parameter), argument);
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

            if (method.MethodKind == MethodKind.UserDefinedOperator && receiver is { Type.IsValueType: true })
            {
                entry.BindStorageTargets((function, InstanceReferenceKind.ContainingTypeInstance), StorageLocations(receiver, state));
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
                        entry.Assign(parameter, QueryEvidenceFlags.None, []);
                    }
                }
            }

            foreach (var (parameter, argument) in arguments)
            {
                if (enumerate)
                {
                    entry.Assign(parameter, state.Get((call, parameter)), state.GetOrigins((call, parameter)));
                }
                else if (CanBindArgumentStorage(argument, parameter.RefKind) && StorageLocations(argument.Value, state) is var locations && !locations.IsEmpty)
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

                    if (parameter.RefKind == RefKind.Ref)
                    {
                        Assign(entry, parameter, argument.Value);
                        continue;
                    }

                    Assign(entry, parameter, argument);
                    if (UsesValueMemberStorage(parameter.Type))
                    {
                        entry.CopyMemberValues([argument], parameter, state);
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
                        if (UsesValueMemberStorage(parameter.Type))
                        {
                            CopyValueMembers([parameter], value, entry, state, parameter.Type);
                        }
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
            var result = new QueryFlow(function, boundEvaluator, functions, cancellationToken)
                .AnalyzeRegion(function.Root, entry, observed ?? possibleCompletion, returnsReference: returnsReference,
                    consumeReturnedSequences: callback.EnumeratesResult,
                    captureExceptions: trackTaskFault || onEscape is not null || (exceptional is not null && !method.IsAsync),
                    returnsBoolean: method.ReturnType.SpecialType == SpecialType.System_Boolean);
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
                var evidence = result.Returns ?? QueryEvidenceFlags.Both;
                if (!ReadQueries.PreservesIteratorOrder(function.OriginalOperation, cancellationToken))
                {
                    evidence &= QueryEvidenceFlags.Mapped;
                }

                observed.Assign(call, evidence, [call]);
                observed.RecordCopiedElements(call, result.Origins);
                return observed;
            }
            if (deferredCompletion)
            {
                var possible = state.Copy();
                possible.Intersect(completion ?? possibleCompletion!);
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
                completion.Assign(new KeyedCollectionKeys(call), result.Returns ?? QueryEvidenceFlags.None, result.Origins);
            }

            if ((bindArguments || callback.ReturnsResult || callback.Aggregates) && completion is not null)
            {
                completion.Assign(call, result.Returns ?? QueryEvidenceFlags.None, result.Origins);
                if (bindArguments && PersistenceSymbols.IsSpecialType(call.Type, SpecialType.System_Boolean))
                {
                    var boolean = result.ConstantBoolean switch
                    {
                        true => QueryEvidenceFlags.Sorted,
                        false => QueryEvidenceFlags.Mapped,
                        null => QueryEvidenceFlags.None
                    };
                    completion.Assign(new ReturnedBoolean(call), boolean, []);
                }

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
            if (PersistenceOperations.IsNullConstant(left) || PersistenceOperations.IsNullConstant(right))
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
                    var size = leftArray ? indexedSize ?? rightSize : indexedSize;
                    return indexed is null ? counted : CompareByIndex(left, right, leftItem, rightItem, indexed, size);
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
            var constant = PersistenceOperations.IntConstant(sizes.FirstOrDefault());
            if (constant is { } known && sizes.All(origin => PersistenceOperations.IntConstant(origin) == known))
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
            value = new QueryValue.CallbackArgument(evaluator.InputEvidence(receiver, input) & QueryEvidenceFlags.Mapped,
                origins.IsEmpty ? [receiver] : origins);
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
        var inputType = source is IArgumentOperation argument ? argument.Parameter!.Type : operation.Parameters[0].Type;
        var origins = evaluator.InputOrigins(source, state);
        var terminal = !buffersSource && !origins.OfType<IInvocationOperation>()
            .Any(call => !QueryValue.HasBufferedInput(call, state) && evaluator.IsDeferredCallbackApi(call.TargetMethod))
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
                    if (countsBeforeEnumerating && (!skipsEmptySource || sizes.IsEmpty || sizes.Any(size => PersistenceOperations.IntConstant(size) != 0)))
                    {
                        mayEnumerate = true;
                        ApplyDeferredEffects([origin], measured, exceptional, inputType, readsElements, atMostOne);
                    }

                    var proceeds = operation.Name == "ElementAt" || sizes.IsEmpty || sizes.Any(CanAccess);
                    return access is not null && proceeds
                        ? ReadCollectionAccessor(access, origin, measured, exceptional, returnsResult: false, out _, index) ?? measured : measured;
                }
            }
            else if (operation.Name != "TryGetNonEnumeratedCount" || QueryValue.HasBufferedInput(origin, input))
            {
                mayEnumerate = true;
                ApplyDeferredEffects([origin], input, exceptional, inputType, readsElements, atMostOne, terminal);
            }

            return input;
        }

        bool CanAccess(IOperation size)
        {
            if (PersistenceOperations.IntConstant(size) is not { } length)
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
        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return input;
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
        var arguments = implementation.AssociatedSymbol is IPropertySymbol { IsIndexer: true } && PersistenceSymbols.IsSpecialType(index?.Value.Type, SpecialType.System_Int32)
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

    private (int? Offset, bool? FromEnd) IndexArgument(IOperation? index)
    {
        if (PersistenceSymbols.IsSpecialType(index?.Type, SpecialType.System_Int32))
        {
            return (PersistenceOperations.IntConstant(index), false);
        }

        if (index is null || !evaluator.IsSystemIndex(index.Type))
        {
            return (null, null);
        }

        return index switch
        {
            IDefaultValueOperation => (0, false),
            IObjectCreationOperation creation => ConstructedIndex(creation),
            IUnaryOperation end when end.OperatorKind == UnaryOperatorKind.Hat => (PersistenceOperations.IntConstant(end.Operand), true),
            IConversionOperation conversion when PersistenceSymbols.IsSpecialType(conversion.Operand.Type, SpecialType.System_Int32) =>
                (PersistenceOperations.IntConstant(conversion.Operand), false),
            IInvocationOperation factory when factory.TargetMethod.Name is "FromStart" or "FromEnd"
                && evaluator.IsSystemIndex(factory.TargetMethod.ContainingType) =>
                (PersistenceOperations.IntConstant(factory.Arguments[0].Value), factory.TargetMethod.Name == "FromEnd"),
            IPropertyReferenceOperation bound when bound.Property.Name is "Start" or "End"
                && evaluator.IsSystemIndex(bound.Property.ContainingType) =>
                (0, bound.Property.Name == "End"),
            _ => (null, null)
        };

        static (int? Offset, bool? FromEnd) ConstructedIndex(IObjectCreationOperation creation)
        {
            if (creation.Arguments.IsEmpty)
            {
                return (0, false);
            }

            var first = creation.Arguments[0];
            var second = creation.Arguments[1];
            var (value, fromEnd) = first.Parameter!.Ordinal == 0 ? (first.Value, second.Value) : (second.Value, first.Value);
            return (PersistenceOperations.IntConstant(value), PersistenceOperations.ConstantValue(fromEnd) as bool?);
        }
    }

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
            if (input.Get(initialized) == QueryEvidenceFlags.Both)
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
                    evaluated?.Assign(property, QueryEvidenceFlags.None, [property]);
                }
            }

            if (evaluated is null)
            {
                return input;
            }

            evaluated.Assign(value, evaluated.Get(property), evaluated.GetOrigins(property));
            evaluated.Assign(initialized, QueryEvidenceFlags.Both, []);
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
            source is IArgumentOperation argument ? argument.Parameter!.Type : source.Type, readsElements, atMostOne);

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

            if (origin is IObjectCreationOperation creation)
            {
                if (evaluator.EnumerationImplementation(creation.Constructor!.ContainingType, inputType) is { } implementation
                    && TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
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
                            else if (result is IObjectCreationOperation enumerator)
                            {
                                var enumeratorType = enumerator.Constructor!.ContainingType;
                                if (evaluator.EnumeratorAdvance(enumeratorType) is { } advance)
                                {
                                    var current = readsElements ? QueryValue.EnumeratorCurrent(enumeratorType, implementation.ReturnType as INamedTypeSymbol) : null;
                                    ApplyEnumerationCursor(enumerator, enumeratorType, advance, current, state, exceptional, singleAdvance);
                                }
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
            var source = call.Source;
            if (evaluator.IsBufferedEnumerable(call.Method) && source is not null)
            {
                ApplyBufferedSource(call, source, consumer, state, exceptional);
                return;
            }

            var localCallback = evaluator.IsDeferredCallbackApi(call.Method) && evaluator.ExecutesCallbacksLocally(call, state);
            var tupleSource = CapturesTupleInputs(call, state);
            var chunkSource = evaluator.IsChunk(call.Method) ? source : null;
            var visitInputsImmediately = localCallback || tupleSource;
            if (visitInputsImmediately || chunkSource is not null)
            {
                foreach (var input in evaluator.InputOrigins(source, state))
                {
                    if (IsDeferredOrigin(input))
                    {
                        VisitOperation(input);
                    }
                }
            }

            foreach (var argument in evaluator.DeferredSecondarySources(call))
            {
                foreach (var input in evaluator.Origins(argument, state))
                {
                    if (!IsDeferredOrigin(input))
                    {
                        continue;
                    }

                    if (visitInputsImmediately)
                    {
                        VisitOperation(input);
                    }
                    else
                    {
                        pending.Enqueue(input);
                    }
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

            if (chunkSource is not null)
            {
                state.Assign(call.Operation, evaluator.InputEvidence(chunkSource, state), [call.Operation]);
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
            var name = terminal?.Name;
            var countOnly = name is "TryGetNonEnumeratedCount" or "Count";
            var firstOrLast = name is "First" or "FirstOrDefault" or "Last" or "LastOrDefault";
            var canCount = name == "Any" && CanCountBufferedSource(source, terminal!, state);
            if (call.Method.Name is "ThenBy" or "ThenByDescending")
            {
                ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional, terminal: terminal);
            }
            else if (countOnly || name == "Any")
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
                    atMostOne: name is "Last" or "LastOrDefault");
            }
            else
            {
                ApplyCollectionFastPath(call.Method, source, state, exceptional, readsElements: true, atMostOne: false, buffersSource: true);
            }

            if (!reverse && !countOnly && !canCount)
            {
                var count = name is "ToArray" or "ToList" && evaluator.KnownElementCount(source) is < 2 ? 0 : (int?)null;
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

            var buffered = QueryValue.GetBufferedInput(origin, state);
            if (!buffered.IsEmpty)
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
            var hasItem = KnownBooleanOutcome(outcomes);
            if (hasItem is not true)
            {
                completed = Merge(new[] { completed, advanced }.OfType<QueryState>());
            }

            if (hasItem is false)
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
            if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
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

        var evidence = QueryEvidenceFlags.Both;
        foreach (var (Body, Method, Evaluator) in targets)
        {
            var effects = new QueryFlow(graph, Evaluator, functions, cancellationToken)
                .AnalyzeFunction(Body, Method, call, state, enumerate: true, exceptional: exceptional);
            evidence &= effects?.Get(call) ?? QueryEvidenceFlags.None;
            state.Intersect(effects ?? new QueryState());
        }

        state.InvalidateContents([call], QueryEvidenceFlags.Both & ~evidence);
    }

    private void ApplyCollectionMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var mutation = CollectionMutation(call.Method);
        if (mutation != QueryEvidenceFlags.None && call.Receiver is { } collection)
        {
            Invalidate(state, collection, mutation);
        }

        ApplyArrayMutation(call, state);
    }

    private QueryEvidenceFlags CollectionMutation(IMethodSymbol method)
    {
        if (method is { Name: "SetValue", IsStatic: false, ContainingType.SpecialType: SpecialType.System_Array }
            || (method.Name is "Fill" or nameof(Array.Clear) && evaluator.IsWritableSpan(method.ContainingType))
            || (method.Name == "TryAdd" && evaluator.IsDictionary(method.ContainingType))
            || evaluator.IsQueueStackInsertion(method) || evaluator.IsLinkedListInsertion(method))
        {
            return QueryEvidenceFlags.Both;
        }

        var mutation = s_collectionInsertions.Contains(method.Name) ? QueryEvidenceFlags.Both
            : method.Name is "Reverse" or "Sort" ? QueryEvidenceFlags.Sorted : QueryEvidenceFlags.None;
        return mutation != QueryEvidenceFlags.None && (method.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            || evaluator.IsNonGenericList(method.ContainingType)) ? mutation : QueryEvidenceFlags.None;
    }

    private void ApplyArrayMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var name = method.Name;
        var isArray = method.ContainingType.SpecialType == SpecialType.System_Array;
        if (evaluator.CopiesToCollection(method) && HasExtent())
        {
            foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsCopyDestination(method, call.Parameter(argument))))
            {
                Write(destination, QueryEvidenceFlags.Both, sequence: call.Source);
            }
        }
        else if (name is "Replace" or "ReplaceAny" or "ReplaceAnyExcept" && evaluator.IsMemoryExtension(method))
        {
            var replacement = call.Argument("newValue");
            if (call.Argument("destination") is { } destination)
            {
                Write(destination, QueryEvidenceFlags.Both, replacement, call.Source);
            }
            else
            {
                Write(call.Source, QueryEvidenceFlags.Both, replacement);
            }
        }
        else if (name is "Write" or "TryWrite" && method.IsStatic && evaluator.IsMemoryMarshal(method))
        {
            Write(call.Argument(0), QueryEvidenceFlags.Both);
        }
        else if (name == "Shuffle" && evaluator.IsRandom(method))
        {
            Write(call.Argument(0), QueryEvidenceFlags.Sorted);
        }
        else if (name == "GetItems" && evaluator.SamplesIntoSpan(method))
        {
            var choices = call.Argument("choices");
            var target = call.Argument("destination");
            if (evaluator.KnownElementCount(choices) is not 0 && evaluator.KnownElementCount(target) is not 0)
            {
                Write(target, QueryEvidenceFlags.Both, sequence: choices);
            }
        }
        else if (name is "Reverse" or "Sort")
        {
            if (isArray && HasExtent())
            {
                Write(call.Argument("array"), QueryEvidenceFlags.Sorted);
                Write(call.Argument("keys"), QueryEvidenceFlags.Sorted);
                Write(call.Argument("items"), QueryEvidenceFlags.Sorted);
            }
            else if (evaluator.IsMemoryExtension(method))
            {
                foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsWritableSpan(call.Parameter(argument)?.Type)))
                {
                    Write(destination, QueryEvidenceFlags.Sorted);
                }
            }
        }
        else if (name is "Fill" or nameof(Array.Clear) && isArray && HasExtent())
        {
            Write(call.Argument("array"), QueryEvidenceFlags.Both, call.Argument(ValueParameter));
        }
        else if (name is "Copy" or "ConstrainedCopy" && isArray && HasExtent())
        {
            Write(call.Argument("destinationArray"), QueryEvidenceFlags.Both, sequence: call.Argument("sourceArray"));
        }

        bool HasExtent() =>
            PersistenceOperations.ConstantValue((call.Argument("length") ?? call.Argument("count"))?.Value) is not (0 or 0L);

        void Write(IOperation? destination, QueryEvidenceFlags evidence, IOperation? element = null, IOperation? sequence = null)
        {
            if (destination is null)
            {
                return;
            }

            Invalidate(state, destination, evidence);
            if (evaluator.HasReferenceElements && (element is not null || sequence is not null))
            {
                RecordTransferredElements(destination, element, sequence, state);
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
