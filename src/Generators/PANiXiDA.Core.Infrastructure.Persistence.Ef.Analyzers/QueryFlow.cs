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

    internal static QueryGuarantees Analyze(ControlFlowGraph graph, IMethodSymbol method, QueryValue evaluator, CancellationToken cancellationToken,
        QueryState? initial = null)
    {
        initial ??= new QueryState();
        initial.AssignReceiver(graph, QueryGuarantees.None, [graph.OriginalOperation]);
        foreach (var reference in graph.OriginalOperation.Descendants().OfType<IParameterReferenceOperation>())
        {
            var parameter = reference.Parameter;
            if (parameter is { RefKind: not RefKind.Out, Type.IsReferenceType: true }
                && PersistenceSymbols.Equal(parameter.ContainingSymbol, method) && !initial.HasValue(parameter))
            {
                initial.Assign(parameter, QueryGuarantees.None, [reference]);
            }
        }

        return new QueryFlow(graph, evaluator, new Functions(), cancellationToken)
            .AnalyzeRegion(graph.Root, initial, options: new RegionOptions(validateReturnedSequences: true)).Returns
            ?? QueryGuarantees.Both;
    }

    private QueryState? CompleteCleanup(IEnumerable<ControlFlowRegion> regions, QueryState state, QueryState? observed, bool captureExceptions = false,
        Action<ControlFlowRegion, QueryState>? onException = null)
    {
        foreach (var cleanup in regions)
        {
            var exits = AnalyzeRegion(cleanup, state, observed, new RegionOptions(captureExceptions: captureExceptions || onException is not null));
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
            QueryGuarantees.Sorted => true,
            QueryGuarantees.Mapped => false,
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

    private bool CanFailStaticFieldAccess(IFieldSymbol field, QueryState input)
    {
        var type = evaluator.ResolveBoundNamedType(field.ContainingType);
        return !type.DeclaringSyntaxReferences.IsEmpty && input.Get(new InitializedType(type)) != QueryGuarantees.Both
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

        var (comparerCollection, construction) = BeginCollectionConstruction(operation, state, exceptional);
        ApplyChildEffects(operation, state, exceptional, observed, comparerCollection, construction);

        var (initializedType, staticFieldAccess) = InitializationTarget(operation);
        if (initializedType is not null)
        {
            ApplyTypeInitializer(initializedType, state, exceptional, staticFieldAccess);
        }

        ApplyOperation(operation, state, exceptional, observed);
        exceptional?.Intersect(state);
        observed?.Intersect(state);
    }

    private (ICollectionExpressionOperation? ComparerCollection, ICollectionExpressionOperation? Construction) BeginCollectionConstruction(
        IOperation operation, QueryState state, QueryState? exceptional)
    {
        var comparerCollection = operation is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)
            ? expression : null;
        if (comparerCollection is not null)
        {
            state.Assign(new EmptyCollection(comparerCollection), QueryGuarantees.Both, []);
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
                state.ReplaceWith(AnalyzeSourceHelper(method, construction, state,
                    inputs: new FunctionInputs(receiver: construction, constructedMethod: expressionConstructor, bindArguments: false),
                    exceptional: exceptional));
            }
        }

        if (operation is IObjectCreationOperation concurrent && evaluator.IsConcurrentDictionary(concurrent.Type))
        {
            var startsEmpty = concurrent.Arguments.All(argument => argument.Parameter?.Name != "collection");
            state.Assign(new DictionaryValues(concurrent), startsEmpty ? QueryGuarantees.Both : QueryGuarantees.None, []);
        }
        else if (operation is IObjectCreationOperation dictionary && evaluator.IsDictionary(dictionary.Type))
        {
            state.Assign(new DictionaryValues(dictionary), QueryGuarantees.None, []);
        }

        return (comparerCollection, construction);
    }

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

    private bool TryTupleElement(IOperation? tuple, int index, QueryState state, out QueryGuarantees evidence, out ImmutableHashSet<IOperation> origins)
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

    private static bool TryReadMemberSlots(ObjectMember[] slots, QueryState state, out QueryGuarantees evidence,
        out ImmutableHashSet<IOperation> origins)
    {
        if (!slots.Any(slot => state.HasValue(slot)))
        {
            evidence = QueryGuarantees.None;
            origins = [];
            return false;
        }

        evidence = slots.Aggregate(QueryGuarantees.Both, (known, slot) => known & state.Get(slot));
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

    private static void AssignMemberSlots(ObjectMember[] slots, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state)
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

    private void CopyValueMembers(ImmutableHashSet<object> locations, IOperation? value, QueryState state, QueryState input, ITypeSymbol? type)
    {
        if (locations.Count == 0)
        {
            return;
        }

        var sources = value is null ? [] : MemberOwners(value, input).ToArray();
        var original = locations.Count > 1 && ReferenceEquals(state, input) ? input.Copy() : input;
        var components = GetTupleValues(type, value, input);
        foreach (var location in locations)
        {
            state.CopyMemberValues(sources, location, original, replaces: locations.Count == 1);
        }

        foreach (var (member, evidence, origins) in components)
        {
            AssignMemberSlots([.. locations.Select(location => new ObjectMember(location, member))], evidence, origins, state);
        }
    }

    private (IFieldSymbol Member, QueryGuarantees Evidence, ImmutableHashSet<IOperation> Origins)[] GetTupleValues(ITypeSymbol? type,
        IOperation? value, QueryState input) => type is INamedTypeSymbol { IsTupleType: true } tuple && value is not null
        ? [.. tuple.TupleElements.Select((field, index) => TryTupleElement(value, index, input, out var evidence, out var origins)
            ? (TupleMember(field), evidence, origins) : (TupleMember(field), QueryGuarantees.None, ImmutableHashSet<IOperation>.Empty))] : [];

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
        var source = new QueryValue.CallbackArgument(evidence, origins);
        foreach (var item in list.Patterns)
        {
            if (item is ISlicePatternOperation slice)
            {
                BindListSlice(slice, list.InputType, value, source, state, exceptional, observed);
            }
            else if (!BindListItem(item, list.IndexerSymbol, value, new QueryValue.CallbackArgument(evidence, elements),
                state, exceptional, observed))
            {
                return;
            }
        }
    }

    private void BindListSlice(ISlicePatternOperation slice, ITypeSymbol inputType, IOperation value, QueryValue.CallbackArgument source,
        QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (slice.Pattern is not { } slicePattern)
        {
            return;
        }

        if (ApplyListPatternMember(slice.SliceSymbol, value, state, exceptional) is { } accessed)
        {
            state.StoreSourceResult(slice, accessed.Evidence, accessed.Origins);
        }
        else
        {
            var sliceOrigins = source.Origins;
            if (inputType is IArrayTypeSymbol || slice.SliceSymbol is IMethodSymbol method && evaluator.IsListSlice(method))
            {
                RecordCopiedElements(slice, [value], state);
                sliceOrigins = [slice];
            }

            state.StoreSourceResult(slice, source.Evidence, sliceOrigins);
        }

        BindPattern(slicePattern, slice, state, exceptional, observed);
    }

    private bool BindListItem(IPatternOperation item, ISymbol? indexer, IOperation value, QueryValue.CallbackArgument source,
        QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (item is IDiscardPatternOperation)
        {
            return true;
        }

        var accessed = ApplyListPatternMember(indexer, value, state, exceptional);
        if (accessed is { Origins.IsEmpty: false } knownItem && item is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var expected } }
            && knownItem.Origins.All(origin => origin.ConstantValue is { HasValue: true, Value: var actual } && !Equals(actual, expected)))
        {
            return false;
        }

        state.StoreSourceResult(item, accessed?.Evidence ?? source.Evidence & QueryGuarantees.Mapped, accessed?.Origins ?? source.Origins);
        BindPattern(item, item, state, exceptional, observed);
        return true;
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
        if (AnalyzeFunction(body, method, token, state,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional)) is not { } result)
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
            state.StoreSourceResult(awaited, QueryGuarantees.None, []);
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
            state.StoreSourceResult(awaited, QueryGuarantees.None, []);
        }
    }

    private QueryState? AnalyzeAwaiterMember(IMethodSymbol? implementation, IAwaitOperation awaited, QueryState state, IOperation? receiver,
        QueryState? exceptional, ImmutableArray<IOperation?> arguments = default) =>
        TryGetSourceBody(implementation, out var method, out var body)
            ? AnalyzeFunction(body, method, awaited, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: arguments),
                effects: new FunctionEffects(exceptional: exceptional))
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
        CompleteTaskGroup(task, state, suppressThrowing, exceptional);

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

    private void CompleteTaskGroup(IOperation task, QueryState state, bool suppressThrowing, QueryState? exceptional)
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
        foreach (var value in arguments.Where(WritesArgument).Select(argument => argument.Value))
        {
            if (ResolvedStorage(value, state) is { } storage)
            {
                state.ForgetStorage(storage);
                continue;
            }

            var members = StorageLocations(value, state);
            if (members.IsEmpty)
            {
                InvalidateUntrackedWrite(value, state);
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
        var context = (Call: (IOperation)deconstruction, State: state, Exceptional: exceptional);
        CollectDeconstructionAssignments(deconstruction.Target, deconstruction.Value, evaluator.Deconstruction(deconstruction), context, assignments);
        var original = state.Copy();
        foreach (var (target, value) in assignments)
        {
            AssignTarget(target, value, state, original, exceptional);
        }
    }

    private void CollectDeconstructionAssignments(IOperation target, IOperation? value, DeconstructionInfo info,
        (IOperation Call, QueryState State, QueryState? Exceptional) context, List<(IOperation Target, IOperation? Value)> assignments)
    {
        switch (target)
        {
            case ITupleOperation tuple:
                CollectTupleAssignments(tuple, value, info, context, assignments);
                break;
            case IDeclarationExpressionOperation declaration:
                CollectDeconstructionAssignments(declaration.Expression, value, info, context, assignments);
                break;
            default:
                assignments.Add((target, value));
                break;
        }
    }

    private void CollectTupleAssignments(ITupleOperation tuple, IOperation? value, DeconstructionInfo info,
        (IOperation Call, QueryState State, QueryState? Exceptional) context, List<(IOperation Target, IOperation? Value)> assignments)
    {
        value = PersistenceOperations.UnwrapBuiltInConversions(value);
        var source = value == tuple ? null : value as ITupleOperation;
        var outputs = info.Method is { } method && value is not null
            ? AnalyzeDeconstruct(method, context.Call, value, context.State, context.Exceptional) : [];
        for (var index = 0; index < outputs.Length && index < tuple.Elements.Length; index++)
        {
            context.State.StoreEvaluation(tuple.Elements[index], outputs[index].Evidence, outputs[index].Origins);
        }

        for (var index = 0; index < tuple.Elements.Length; index++)
        {
            var element = tuple.Elements[index];
            var nested = info.Nested.IsDefaultOrEmpty ? default : info.Nested.ElementAtOrDefault(index);
            var input = TupleAssignmentInput(element, index, info.Method, (value, source, outputs.Length), context.State);
            CollectDeconstructionAssignments(element, input, nested, context, assignments);
        }
    }

    private IOperation? TupleAssignmentInput(IOperation element, int index, IMethodSymbol? method,
        (IOperation? Value, ITupleOperation? Source, int ResolvedOutputs) inputs, QueryState state)
    {
        if (index < inputs.ResolvedOutputs)
        {
            return element;
        }

        if (method is null && inputs.Source is null && inputs.Value is not null && Storage(element) is not null
            && TryTupleElement(inputs.Value, index, state, out var evidence, out var origins))
        {
            state.StoreEvaluation(element, evidence, origins);
            return element;
        }

        return inputs.Source is { } source && index < source.Elements.Length ? source.Elements[index] : null;
    }

    private ImmutableArray<(QueryGuarantees Evidence, ImmutableHashSet<IOperation> Origins)> AnalyzeDeconstruct(
        IMethodSymbol symbol, IOperation call, IOperation source, QueryState state, QueryState? exceptional)
    {
        if (TryGetSourceBody(symbol.ReducedFrom ?? symbol, out var method, out var body))
        {
            var values = new IOperation?[method.Parameters.Length];
            if (method.IsExtensionMethod)
            {
                values[0] = source;
            }

            if (AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: method.IsExtensionMethod ? null : source, constructedMethod: symbol.ReducedFrom ?? symbol, valueArguments: [.. values]),
                effects: new FunctionEffects(exceptional: exceptional)) is { } result)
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
        InitializeAssignmentTarget(target, state, exceptional);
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
            AssignDictionaryIndexer(indexer, value, state, input, exceptional);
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

    private void InitializeAssignmentTarget(IOperation target, QueryState state, QueryState? exceptional)
    {
        if (target is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } staticField })
        {
            ApplyTypeInitializer(staticField.ContainingType, state, exceptional, staticFieldAccess: true);
        }
        else if (target is IPropertyReferenceOperation { Property: { IsStatic: true } staticProperty })
        {
            ApplyTypeInitializer(staticProperty.ContainingType, state, exceptional, QueryValue.IsAutoProperty(staticProperty));
        }
    }

    private void AssignDictionaryIndexer(IPropertyReferenceOperation indexer, IOperation? value, QueryState state, QueryState input,
        QueryState? exceptional)
    {
        ApplyDictionaryIndexerComparers(indexer, state, exceptional, writes: true);
        var owner = indexer.Property.ContainingType;
        if (value is not null && indexer is { Property.IsIndexer: true, Instance: { } dictionary }
            && evaluator.IsDictionary(owner))
        {
            RecordDictionaryValues(dictionary, value, state, input);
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
                    ? mapped : QueryGuarantees.None;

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

    private void Invalidate(QueryState state, IOperation target, QueryGuarantees invalidated) =>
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
            Invalidate(state, collection, QueryGuarantees.Both);
            return;
        }

        for (var receiver = MemberInstance(target); receiver is not null; receiver = MemberInstance(receiver))
        {
            if (target is IDynamicMemberReferenceOperation)
            {
                InvalidateDynamicInput(receiver, state);
                continue;
            }

            var origins = MemberReceiverElementOrigins(receiver, state);
            if (!origins.IsEmpty)
            {
                state.InvalidateElementOrdering(origins);
                return;
            }
        }
    }

    private ImmutableHashSet<IOperation> MemberReceiverElementOrigins(IOperation receiver, QueryState state)
    {
        var model = evaluator.CanRepresentElement(receiver.Type);
        if (PersistenceSymbols.IsReferenceType(receiver.Type))
        {
            return evaluator.ElementCollectionOrigins(receiver, state, requiresMember: !model);
        }

        return model ? ValueElementOrigins(receiver, state) : [];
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
        var evidence = evaluator.Evaluate(key, state) & QueryGuarantees.Mapped;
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
        return function is null ? null : AnalyzeFunction(function, definition, call, state,
            inputs: new FunctionInputs(constructedMethod: method, callback: callback, bindArguments: bindArguments),
            effects: new FunctionEffects(exceptional: exceptional, onEscape: onEscape));
    }

    private ControlFlowGraph? LocalFunctionGraph(IMethodSymbol method)
    {
        return functions.LocalFunctionOwners.TryGetValue(method, out var owner)
            ? owner.GetLocalFunctionControlFlowGraph(method, cancellationToken) : null;
    }

    private QueryState? AnalyzeSourceHelper(IMethodSymbol method, IOperation call, QueryState state, FunctionInputs inputs,
        QueryState? exceptional = null, bool includeEscapedEffects = true)
    {
        var helper = SourceHelperGraph(method);
        if (helper is not null)
        {
            return includeEscapedEffects ? AnalyzeMethodEffects(helper, method, call, state, inputs, exceptional)
                : AnalyzeFunction(helper, method, call, state, inputs, new FunctionEffects(exceptional: exceptional));
        }

        return method.MethodKind == MethodKind.Constructor && inputs.Receiver is { } receiver
            ? AnalyzeConstructorWithoutBody(method, inputs.ConstructedMethod!, call, receiver, state, exceptional) : null;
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
                    return AnalyzeFunction(baseBody, baseMethod, call, entry,
                        inputs: new FunctionInputs(receiver: receiver, constructedMethod: baseConstructor, bindArguments: false),
                        effects: new FunctionEffects(exceptional: exceptional));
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

    private QueryState? AnalyzeDefaultConstruction(INamedTypeSymbol type, IOperation creation, QueryState state, QueryState? exceptional,
        bool includeEscapedEffects = true)
    {
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.IsEmpty
            && candidate.DeclaredAccessibility == Accessibility.Public);
        if (constructor is null || (type.IsValueType && constructor.IsImplicitlyDeclared))
        {
            return state;
        }

        ApplyTypeInitializer(type, state, exceptional);
        return evaluator.SourceHelper(constructor) is { } method
            ? AnalyzeSourceHelper(method, creation, state,
                inputs: new FunctionInputs(receiver: creation, constructedMethod: constructor, bindArguments: false),
                exceptional: exceptional, includeEscapedEffects: includeEscapedEffects)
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
                .AnalyzeRegion(initializer.Root, entry, options: new RegionOptions(captureExceptions: exceptional is not null));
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
            ? AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation),
                effects: new FunctionEffects(exceptional: exceptional)) : null;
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

        if (type is not null && (formatting ? evaluator.FormattingMethod(type, allowsSpan) : evaluator.ObjectToString(type)) is { } implementation
            && ApplyStringConversionMethod(type, implementation, call, operand, state, exceptional, provider))
        {
            return;
        }

        InvalidateExposedValue(operand, state, value.Type);
    }

    private bool ApplyStringConversionMethod(INamedTypeSymbol type, IMethodSymbol implementation, IOperation call, IOperation operand,
        QueryState state, QueryState? exceptional, IOperation? provider)
    {
        if (implementation.IsImplicitlyDeclared || implementation.ContainingType.SpecialType == SpecialType.System_Object)
        {
            if (implementation.IsImplicitlyDeclared && implementation.Name == nameof(object.ToString) && type.IsRecord)
            {
                ApplySynthesizedRecordPrinting(type, call, operand, state, exceptional);
            }

            return true;
        }

        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            && AnalyzeMethodEffects(body, method, call, state,
                inputs: new FunctionInputs(receiver: operand, constructedMethod: implementation, valueArguments: provider is not null && !method.Parameters.IsEmpty ? [provider] : [], bindArguments: false),
                exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
            return true;
        }

        return false;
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
            ApplyPrinter(print, call, receiver, state, exceptional, element, captureValue: false);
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
                ? StoredValues(property) : ApplyPrinter(implementation, call, receiver, state, exceptional, element, captureValue: true);
        }

    }

    private ImmutableHashSet<IOperation> ApplyPrinter(IMethodSymbol implementation, IOperation call, IOperation receiver, QueryState state,
        QueryState? exceptional, QueryValue.CallbackArgument? element, bool captureValue)
    {
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            var token = captureValue ? body.OriginalOperation : call;
            var callback = new Callback([], enumeratesResult: false, returnsResult: captureValue, binding: (null, element));
            if (AnalyzeFunction(body, method, token, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional)) is { } result)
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
        var isString = method.ContainingType.SpecialType == SpecialType.System_String && method.IsStatic;
        if (evaluator.ConvertsObjectToString(method) && call.Argument(0) is { } converted)
        {
            ApplyObjectStringConversion(call, converted, state, exceptional);
            return;
        }

        switch (method.Name)
        {
            case "Create" when isString && method.Arity == 1:
                ApplyStringCreationCallback(call, state, exceptional);
                break;
            case "Format" when isString:
            case "AppendFormat" when evaluator.IsStringBuilder(method.ContainingType):
                ApplyCompositeFormatting(call, state, exceptional);
                break;
            case "Join" or "Concat" when isString:
            case "AppendJoin" when evaluator.IsStringBuilder(method.ContainingType):
                ApplyStringJoining(call, state, exceptional);
                break;
            case "Append" or "Insert" when evaluator.IsStringBuilder(method.ContainingType) && ObjectFormattingArgument(call) is { } value:
                ApplyStringConversion(call.Operation, value, state, exceptional);
                break;
            case "AppendFormatted" when evaluator.IsStringBuilderHandler(method.ContainingType) && call.Argument(ValueParameter) is { } formatted:
                ApplyStringConversion(call.Operation, formatted, state, exceptional, formatting: true);
                break;
            case "Write" or "WriteLine" when evaluator.WritesFormattedText(call, state):
                ApplyConsoleFormatting(call, state, exceptional);
                break;
        }
    }

    private void ApplyStringCreationCallback(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var length = PersistenceOperations.IntConstant(call.Argument("length")!.Value);
        if (length is <= 0)
        {
            return;
        }

        var buffer = new QueryValue.CallbackArgument(QueryGuarantees.None, []);
        var callback = new Callback([buffer, CallbackValue(call.Argument("state"), state)], enumeratesResult: false, returnsResult: false);
        var targets = evaluator.CallableOrigins(call.Argument("action")!, state).DefaultIfEmpty()
            .Select(target => (Target: (IOperation?)target, Callback: callback));
        var skipped = length is null ? state.Copy() : null;
        ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        if (skipped is not null)
        {
            state.Intersect(skipped);
        }
    }

    private void ApplyConsoleFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Argument("format") is not null)
        {
            ApplyCompositeFormatting(call, state, exceptional);
        }
        else if (ObjectFormattingArgument(call) is { } text)
        {
            ApplyStringConversion(call.Operation, text, state, exceptional, formatting: true, allowsSpan: false);
        }
    }

    private static IArgumentOperation? ObjectFormattingArgument(QueryValue.InvocationTarget call) =>
        call.Argument(ValueParameter) is { } value && PersistenceSymbols.IsSpecialType(call.Parameter(value)!.Type, SpecialType.System_Object)
            ? value : null;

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
            && AnalyzeMethodEffects(body, method, call.Operation, state,
                inputs: new FunctionInputs(receiver: value, constructedMethod: implementation, valueArguments: method.Parameters.Length == 1 ? [provider] : [null, provider], bindArguments: false),
                exceptional: exceptional) is { } result)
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

        var invocation = new CompositeFormatting(call.Operation, provider, exceptional, formatters, format);
        if ((call.Argument("args") ?? call.Argument("arg")) is not { } packed)
        {
            var arguments = new[] { call.Argument("arg0"), call.Argument("arg1"), call.Argument("arg2") }.OfType<IOperation>().ToImmutableArray();
            ApplyCompositeArguments(arguments, state, invocation);
            return;
        }

        ApplyPackedStringValues(packed, state, (arguments, path) => ApplyCompositeArguments(arguments, path, invocation));
    }

    private readonly struct CompositeFormatting(IInvocationOperation call, IArgumentOperation? provider, QueryState? exceptional,
        ImmutableHashSet<IOperation>? formatters, QueryValue.CompositeFormatPlan format)
    {
        internal IInvocationOperation Call { get; } = call;
        internal IArgumentOperation? Provider { get; } = provider;
        internal QueryState? Exceptional { get; } = exceptional;
        internal ImmutableHashSet<IOperation>? Formatters { get; } = formatters;
        internal QueryValue.CompositeFormatPlan Format { get; } = format;
    }

    private void ApplyCompositeArguments(ImmutableArray<IOperation> arguments, QueryState path, CompositeFormatting invocation)
    {
        if (!invocation.Format.IsKnown)
        {
            foreach (var argument in arguments)
            {
                var aligned = path.Copy();
                ApplyCompositeArgument(argument, aligned, invocation, allowsSpan: false);
                ApplyCompositeArgument(argument, path, invocation, allowsSpan: true);
                path.Intersect(aligned);
            }

            return;
        }

        foreach (var (index, allowsSpan) in invocation.Format.Items)
        {
            if (index < arguments.Length)
            {
                ApplyCompositeArgument(arguments[index], path, invocation, allowsSpan);
            }
        }
    }

    private void ApplyCompositeArgument(IOperation argument, QueryState path, CompositeFormatting invocation, bool allowsSpan)
    {
        if (invocation.Formatters is not { } formatters)
        {
            InvalidateDynamicInput(argument, path);
            return;
        }

        if (formatters.IsEmpty)
        {
            ApplyStringConversion(invocation.Call, argument, path, invocation.Exceptional, formatting: true, allowsSpan: allowsSpan,
                provider: invocation.Provider);
            return;
        }

        path.ReplaceWith(Merge(formatters.Select(formatter => FormatWithProvider(formatter, argument, path, invocation, allowsSpan))));
    }

    private QueryState FormatWithProvider(IOperation formatter, IOperation argument, QueryState input, CompositeFormatting invocation, bool allowsSpan)
    {
        var path = input.Copy();
        if (PersistenceOperations.IsNullConstant(formatter))
        {
            return ApplyDefaultFormatter(argument, path, invocation, allowsSpan);
        }

        if (evaluator.ExactReceiverType(formatter, path) is not { } type)
        {
            return InvalidateFormatterInputs();
        }

        if (evaluator.CustomFormatterMethod(type) is not { } implementation)
        {
            invocation.Exceptional?.Intersect(path);
            return path;
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return InvalidateFormatterInputs();
        }

        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        QueryState? escaped = null;
        if (AnalyzeFunction(body, method, invocation.Call, path,
            inputs: new FunctionInputs(receiver: formatter, constructedMethod: implementation, valueArguments: [null, argument, invocation.Provider], callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: invocation.Exceptional, onEscape: exit => escaped = exit)) is { } formatted)
        {
            var outputs = formatted.GetOrigins(invocation.Call);
            formatted.Forget(invocation.Call);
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

        return ApplyDefaultFormatter(argument, path, invocation, allowsSpan);

        QueryState InvalidateFormatterInputs()
        {
            InvalidateDynamicInput(formatter, path);
            InvalidateDynamicInput(argument, path);
            return path;
        }
    }

    private QueryState ApplyDefaultFormatter(IOperation argument, QueryState path, CompositeFormatting invocation, bool allowsSpan)
    {
        ApplyStringConversion(invocation.Call, argument, path, invocation.Exceptional, formatting: true, allowsSpan: allowsSpan,
            provider: invocation.Provider);
        return path;
    }

    private (ImmutableHashSet<IOperation>? Formatters, bool Completed) ResolveFormatters(IInvocationOperation call, IArgumentOperation provider, QueryState state,
        QueryState? exceptional)
    {
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (evaluator.ExactReceiverType(provider.Value, state) is { } type && evaluator.FormatProviderMethod(type) is { } implementation
            && TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            QueryState? escaped = null;
            if (AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: provider, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional, onEscape: exit => escaped = exit)) is { } formatted)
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
            var receiver = new QueryValue.CallbackArgument(evaluator.InputEvidence(values, state) & QueryGuarantees.Mapped,
                [values]);
            if (implementation.IsImplicitlyDeclared && type.IsRecord)
            {
                ApplySynthesizedRecordPrinting(type, call, values, state, exceptional, receiver);
            }
            else if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not null)
            {
                var callback = new Callback([], enumeratesResult: false, returnsResult: false, binding: (implementation, receiver));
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
                copied = AnalyzeMethodEffects(body, method, call, state,
                    inputs: new FunctionInputs(receiver: call, constructedMethod: constructor, valueArguments: [source]),
                    exceptional: exceptional);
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
        var result = AnalyzeMethodEffects(body, method, call, state,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: values),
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
            && AnalyzeMethodEffects(body, method, operation, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: symbol, valueArguments: arguments),
                exceptional: exceptional) is { } result)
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
            state.InvalidateContents(collections, QueryGuarantees.Both);
        }

        if (evaluator.HasReferenceElements)
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, state));
        }
    }

    private void InvalidateExposedValue(IOperation operation, QueryState state, ITypeSymbol? valueType = null)
    {
        var value = PersistenceOperations.ArgumentValue(operation);
        ForgetExposedCollections(value, state);
        valueType ??= value.Type;
        if (evaluator.IsCollectionType(valueType))
        {
            Invalidate(state, operation, QueryGuarantees.Both);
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
            return AnalyzeDelegateCombination(target, call, state, bindArguments, callback, exceptional, combination);
        }

        return target switch
        {
            _ when PersistenceOperations.IsNullConstant(target) => state.Copy(),
            IFlowAnonymousFunctionOperation anonymous when AnonymousFunctionGraph(anonymous) is { } body =>
                AnalyzeFunction(body, anonymous.Symbol, call, state,
                    inputs: new FunctionInputs(callback: callback, bindArguments: bindArguments),
                    effects: new FunctionEffects(exceptional: exceptional)),
            IAnonymousFunctionOperation anonymous => AnalyzeUnloweredCallback(anonymous, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local =>
                AnalyzeLocalFunction(local.Method, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation source when !HasBoundExtensionReceiver(source) && evaluator.SourceHelper(source.Method) is { } helper =>
                AnalyzeSourceHelper(helper, call, state,
                    inputs: new FunctionInputs(receiver: source.Method.IsStatic ? null : source, constructedMethod: source.Method, callback: callback, bindArguments: bindArguments),
                    exceptional: exceptional),
            IMethodReferenceOperation method when call is IInvocationOperation invocation =>
                ApplyMethodGroup(method, invocation, state, bindArguments, callback, exceptional),
            _ => null
        };

    }

    private QueryState? AnalyzeDelegateCombination(IOperation target, IOperation call, QueryState state, bool bindArguments, Callback callback,
        QueryState? exceptional, QueryState.DelegateCombination combination)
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

        foreach (var operation in anonymous.Body.Descendants().Where(operation =>
            operation is ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation))
        {
            InvalidateDynamicInput(operation, input);
            if (!ReadsMember(operation) && Storage(operation) is { } storage)
            {
                input.ForgetStorage(storage);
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
                foreach (var list in CombineDelegateInvocationLists(target, combination, state, active))
                {
                    yield return list;
                }
            }
            else
            {
                yield return [null];
            }
        }
    }

    private IEnumerable<ImmutableArray<IOperation?>> CombineDelegateInvocationLists(IOperation target, QueryState.DelegateCombination combination,
        QueryState state, HashSet<IOperation> active)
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
        if (mutation != QueryGuarantees.None)
        {
            effects.InvalidateContents(state.GetOrigins(reference), mutation);
        }

        if (bindArguments)
        {
            var invocation = BindMethodGroup(call, reference);
            if (ApplyLazyInitialization(invocation, effects, exceptional))
            {
                return effects;
            }

            ApplyArrayMutation(invocation, effects, exceptional);
            ForgetReferenceArguments(call.Arguments, effects);
            ApplyInvocationEffects(invocation, effects, exceptional);
            if (!BindCollectionReference(invocation, effects) && effects.GetSourceResult(call) is null)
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
            var evidence = values.Aggregate(QueryGuarantees.Mapped, (known, value) => known & evaluator.Evaluate(value, state));
            if (call.Method.Name == "GetValueRefOrAddDefault")
            {
                foreach (var owner in owners)
                {
                    state.Forget(new EmptyCollection(owner));
                }

                if (call.Method.ReturnType.IsValueType)
                {
                    evidence = QueryGuarantees.None;
                }
            }

            state.StoreDictionaryReference(call.Operation, evidence, owners, values);
            return true;
        }

        if (evaluator.ReferencedCollection(call) is not { } source)
        {
            return false;
        }

        state.StoreElement(call.Operation, evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped, evaluator.InputOrigins(source, state));
        return true;
    }

    private void ApplyInvocationEffects(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        foreach (var argument in call.Operation.Arguments)
        {
            ForgetExposedCollections(argument.Value, state);
        }

        evaluator.RememberBufferedInput(call, state);
        ApplyTextFormatting(call, state, exceptional);
        ApplyDirectDefaultComparer(call, state, exceptional);
        ApplyFrameworkHashing(call, state, exceptional);
        if (call.Method is { Name: nameof(object.Equals), IsStatic: true, ContainingType.SpecialType: SpecialType.System_Object }
            && call.Argument(0) is { } left && call.Argument(1) is { } right)
        {
            ApplyObjectEquality(call.Operation, left, right, state, exceptional);
        }

        ApplyInvocationOutputs(call, state);
        CaptureInvocationProjection(call, state);
        CompleteInvocationTasks(call, state, exceptional);

        if (ApplyCollectionSearch(call, state, exceptional))
        {
            return;
        }

        if (evaluator.UsesSequenceEqualFastPath(call.Method) && call.Source is { } first && call.SecondInput is { } second)
        {
            ApplySequenceEqual(call, first, second, state, exceptional);
            return;
        }

        var asyncTerminal = evaluator.IsAsyncSequenceTerminal(call.Method);
        var emptyDictionary = ApplyInvocationEnumeration(call, state, exceptional, asyncTerminal);
        ApplyInvocationTransfers(call, state, exceptional);
        ApplyInvocationCallbacks(call, state, exceptional, asyncTerminal, emptyDictionary);
    }

    private void ApplyInvocationOutputs(QueryValue.InvocationTarget call, QueryState state)
    {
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
            WriteFrameworkOutput(actual.Value, evaluator.InputEvidence(call.Source, state) & QueryGuarantees.Mapped, [origin], state);
        }

        if (evaluator.SetsListCount(call.Method) && call.Argument(0) is { } list && call.Argument(1) is { } requestedCount
            && CountCanGrow(list, requestedCount.Value, state))
        {
            Invalidate(state, list, QueryGuarantees.Both);
        }
    }

    private void CaptureInvocationProjection(QueryValue.InvocationTarget call, QueryState state)
    {
        var convertsCollection = evaluator.IsCollectionConversion(call.Method);
        if (evaluator.Selector(call) is { } selector && call.Source is { } selectedFrom)
        {
            var targets = evaluator.CallableOrigins(selector, state);
            var indexed = IsIndexedSequence(selectedFrom, state);
            var identity = targets.Count > 0 && targets.All(target => IsIdentityProjection(target) || indexed && IsIdentityProjection(target, 1));
            var evidence = identity
                ? evaluator.InputEvidence(selectedFrom, state) : QueryGuarantees.None;
            var origins = convertsCollection ? [] : evaluator.InputOrigins(selectedFrom, state).Add(call.Operation);
            state.Assign(call.Operation, evidence, origins);
        }
    }

    private void CompleteInvocationTasks(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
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
    }

    private bool ApplyInvocationEnumeration(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, bool asyncTerminal)
    {
        var asyncEnumeration = asyncTerminal || (call.Method.Name == "MoveNextAsync" && evaluator.IsTaskExpression(call.Operation));
        if (evaluator.UsesCollectionFastPath(call.Method) && call.Source is { } fastPathSource)
        {
            return ApplyCollectionFastPath(call.Method, fastPathSource, state, exceptional, QueryValue.ReadsEnumeratedElements(call),
                QueryValue.AdvancesAtMostOnce(call), new FastPathAccess(index: call.Argument("index")));
        }
        if (evaluator.IsListRangeInsertion(call.Method) && call.Argument("collection") is { } collection)
        {
            if (CanInsertListRange(call))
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

        return false;
    }

    private bool CanInsertListRange(QueryValue.InvocationTarget call) =>
        PersistenceOperations.IntConstant(call.Argument("index")?.Value) is not { } index
        || (index >= 0 && (evaluator.KnownElementCount(call.Receiver) is not { } length || index <= length));

    private void ApplyInvocationTransfers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        ApplyStoredInvocationComparers(call, state, exceptional);
        UpdateSequentialCollectionState(call, state);
        ApplyConcurrentDictionaryWrite(call, state, exceptional);
        ApplyPriorityQueueCall(call, state, exceptional);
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
    }

    private void ApplyInvocationCallbacks(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, bool asyncTerminal,
        bool emptyDictionary)
    {
        if (evaluator.RunsCallbackAsTask(call.Method))
        {
            StartInvocationCallbackTask(call, state);
            return;
        }

        if (call.Method.Name == "Invoke" && evaluator.IsSynchronousParallel(call.Method))
        {
            ApplyParallelInvoke(call, state, exceptional);
            return;
        }

        if (evaluator.ConcurrentDictionaryFactories(call) is { } factories)
        {
            ApplyConcurrentDictionaryFactories(call, factories, state, exceptional);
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

    private void ApplyConcurrentDictionaryFactories(QueryValue.InvocationTarget call,
        (IArgumentOperation? Add, IArgumentOperation? Update) factories, QueryState state, QueryState? exceptional)
    {
        var key = CallbackValue(call.Argument("key"), state);
        var arguments = call.Argument("factoryArgument") is { } input
            ? ImmutableArray.Create(key, CallbackValue(input, state)) : [key];
        var owners = evaluator.InputOrigins(call.Receiver, state).DefaultIfEmpty(call.Receiver!).ToImmutableHashSet();
        var stored = ReadConcurrentDictionaryValues(owners, state);
        var empty = stored.Origins.IsEmpty && stored.Evidence == QueryGuarantees.Both;
        var supplied = ConcurrentDictionaryAddValue(call, factories.Update, stored, empty, state);
        state.Assign(call.Operation, supplied.Evidence, supplied.Origins);

        var targets = FactoryTargets(factories.Add, arguments, state);
        if (empty)
        {
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
        else if (factories.Update is { } update)
        {
            ApplyCallbackTargets(call.Operation, state, FactoriesFor(stored), count: null, exceptional, maySkip: factories.Add is null,
                repeatTargets: inputState => FactoriesFor(ReadConcurrentDictionaryValues(owners, inputState)));

            IEnumerable<(IOperation? Target, Callback Callback)> FactoriesFor(QueryValue.CallbackArgument previous) =>
                targets.Concat(FactoryTargets(update, arguments.Insert(1, previous), state));
        }
        else
        {
            var skipped = state.Copy();
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
            state.Intersect(skipped);
        }

        foreach (var owner in owners)
        {
            RecordConcurrentDictionaryValue(owner, new QueryValue.CallbackArgument(state.Get(call.Operation), state.GetOrigins(call.Operation)), state);
        }
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> FactoryTargets(IArgumentOperation? factory,
        ImmutableArray<QueryValue.CallbackArgument> arguments, QueryState state)
    {
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: true);
        return factory is null ? []
            : evaluator.CallableOrigins(factory, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
    }

    private void StartInvocationCallbackTask(QueryValue.InvocationTarget call, QueryState state)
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
    }

    private void WriteFrameworkOutput(IOperation target, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state)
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

        if (ObjectEqualsSameReference(left, right, leftOrigins, rightOrigins))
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

            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
                && AnalyzeMethodEffects(body, method, call, state,
                    inputs: new FunctionInputs(receiver: left, constructedMethod: implementation, valueArguments: [right], bindArguments: false),
                    exceptional: exceptional) is { } result)
            {
                state.ReplaceWith(result);
                return;
            }
        }

        InvalidateDynamicInput(left, state);
        InvalidateDynamicInput(right, state);
    }

    private static bool ObjectEqualsSameReference(IArgumentOperation left, IArgumentOperation right,
        ImmutableHashSet<IOperation> leftOrigins, ImmutableHashSet<IOperation> rightOrigins)
    {
        var leftValue = PersistenceOperations.UnwrapBuiltInConversions(left.Value);
        var rightValue = PersistenceOperations.UnwrapBuiltInConversions(right.Value);
        if (!PersistenceSymbols.IsReferenceType(leftValue!.Type) || !PersistenceSymbols.IsReferenceType(rightValue!.Type))
        {
            return false;
        }

        var storage = QueryValue.TupleVariable(leftValue);
        return (storage is not null && Equals(storage, QueryValue.TupleVariable(rightValue)))
            || (leftOrigins.Count == 1 && leftOrigins.SetEquals(rightOrigins) && PersistenceSymbols.IsReferenceType(leftOrigins.Single().Type));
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
        var pipeline = DescribeCallbackPipeline(call);
        if (pipeline.Aggregates)
        {
            evaluator.StoreAggregateSeed(call, state);
        }

        var sorting = PrepareCallbackResult(call, state, count, pipeline);
        var returnsResult = pipeline.ConvertsCollection || (pipeline.ProjectsElements && pipeline.ProjectionSelector is null)
            || evaluator.HasTaskCallbackResult(call.Method);
        var invoked = count != 0 && ApplyPrimaryCallbacks(call, state, count, exceptional, pipeline, returnsResult);
        if ((pipeline.FlattensElements || pipeline.ProjectsGroups) && pipeline.ResultSelector is { } selector && count != 0)
        {
            invoked |= ApplyNestedResultSelector(call, state, count, exceptional, selector);
        }

        CompleteCallbackResult(call, state, pipeline, sorting);
        return pipeline.Aggregates && pipeline.ResultSelector is { } resultSelector
            ? ApplyCallbacks(call, state, [resultSelector], count: 1, exceptional, new CallbackOutputs(ReturnsResult: true)) : invoked;
    }

    private CallbackPipeline DescribeCallbackPipeline(QueryValue.InvocationTarget call)
    {
        var method = call.Method;
        var aggregates = evaluator.IsSupportedAggregate(method);
        var flattens = evaluator.IsFlatteningProjection(method);
        var groups = evaluator.IsDeferredGrouping(method);
        var result = aggregates || flattens || groups ? call.Argument("resultSelector") : null;
        var converts = evaluator.IsCollectionConversion(method);
        var projects = evaluator.IsDeferredProjection(method);
        var projection = projects && !flattens ? call.Argument("resultSelector") : null;
        var keyed = evaluator.IsKeyedMaterialization(method) || groups;
        var value = keyed ? call.Argument("elementSelector") : null;
        var key = keyed || evaluator.IsKeyedSetOperator(method) ? call.Argument("keySelector") : evaluator.OrderingSelector(call);
        return new CallbackPipeline((aggregates, flattens, groups, converts, projects, keyed), (result, projection, value, key));
    }

    private readonly struct CallbackPipeline(
        (bool Aggregates, bool Flattens, bool Groups, bool Converts, bool Projects, bool Keyed) shape,
        (IArgumentOperation? Result, IArgumentOperation? Projection, IArgumentOperation? Value, IArgumentOperation? Key) selectors)
    {
        internal bool Aggregates => shape.Aggregates;
        internal bool FlattensElements => shape.Flattens;
        internal bool GroupsElements => shape.Groups;
        internal bool ConvertsCollection => shape.Converts;
        internal bool ProjectsElements => shape.Projects;
        internal bool CreatesKeyedCollection => shape.Keyed;
        internal IArgumentOperation? ResultSelector => selectors.Result;
        internal IArgumentOperation? ProjectionSelector => selectors.Projection;
        internal IArgumentOperation? ValueSelector => selectors.Value;
        internal IArgumentOperation? KeySelector => selectors.Key;
        internal bool ProjectsGroups => GroupsElements && ResultSelector is not null;
        internal bool UsesCallbackValues => ConvertsCollection || ProjectsElements || ValueSelector is not null;
    }

    private QueryGuarantees PrepareCallbackResult(QueryValue.InvocationTarget call, QueryState state, int? count, CallbackPipeline pipeline)
    {
        if (pipeline.KeySelector is not null)
        {
            state.Assign(new KeyedCollectionKeys(call.Operation), QueryGuarantees.Mapped, []);
        }

        var sorting = QueryGuarantees.None;
        if (pipeline.ConvertsCollection || (pipeline.ProjectsElements && call.Method.Name == "Select"))
        {
            sorting = count is 0 ? QueryGuarantees.Sorted : state.Get(call.Operation) & QueryGuarantees.Sorted;
        }

        if (pipeline.UsesCallbackValues)
        {
            state.Assign(call.Operation, QueryGuarantees.Mapped, []);
        }
        else if (pipeline.CreatesKeyedCollection)
        {
            var origins = pipeline.ProjectsGroups ? evaluator.InputOrigins(call.Source, state) : [];
            state.Assign(call.Operation, evaluator.InputEvidence(call.Source, state) & QueryGuarantees.Mapped, origins);
        }

        return sorting;
    }

    private bool ApplyPrimaryCallbacks(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional,
        CallbackPipeline pipeline, bool returnsResult)
    {
        var callbacks = call.Operation.Arguments.Where(argument => argument != pipeline.ResultSelector && evaluator.IsCallbackParameter(call.Parameter(argument)));
        var outputs = new CallbackOutputs(returnsResult, pipeline.Aggregates, pipeline.ValueSelector ?? pipeline.ProjectionSelector, pipeline.KeySelector);
        var invoked = ApplyCallbacks(call, state, callbacks, count, exceptional, outputs);
        return ApplyComparers(call, state, exceptional) || invoked;
    }

    private bool ApplyNestedResultSelector(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional,
        IArgumentOperation selector)
    {
        var selection = (call.Operation, selector);
        state.Assign(selection, state.Get(call.Operation), state.GetOrigins(call.Operation));
        state.Assign(call.Operation, QueryGuarantees.Mapped, []);
        var invoked = ApplyCallbacks(call, state, [selector], count, exceptional, new CallbackOutputs(ReturnsResult: true));
        state.Forget(selection);
        return invoked;
    }

    private void CompleteCallbackResult(QueryValue.InvocationTarget call, QueryState state, CallbackPipeline pipeline, QueryGuarantees sorting)
    {
        if (pipeline.KeySelector is not null && evaluator.HasReferenceElements)
        {
            var key = new KeyedCollectionKeys(call.Operation);
            state.Assign(key, state.Get(key), evaluator.ElementCollectionOrigins(state.GetOrigins(key), state));
        }

        if (pipeline.UsesCallbackValues || pipeline.ProjectsGroups)
        {
            if (evaluator.HasReferenceElements)
            {
                state.RecordCopiedElements(call.Operation, evaluator.ElementCollectionOrigins(state.GetOrigins(call.Operation), state));
            }

            if (pipeline.ProjectsElements)
            {
                sorting &= evaluator.InputEvidence(call.Source, state);
            }

            var evidence = sorting | (state.Get(call.Operation) & QueryGuarantees.Mapped);
            state.Assign(call.Operation, evidence, [call.Operation]);
        }
        else if (pipeline.GroupsElements && call.Source is { } source)
        {
            RecordCopiedElements(call.Operation, [source], state);
        }
    }

    private readonly struct CallbackOutputs(bool ReturnsResult, bool Aggregates = false, IArgumentOperation? Value = null, IArgumentOperation? Key = null)
    {
        internal bool ReturnsValue(IArgumentOperation argument) => ReturnsResult || argument == Value;
        internal bool ReturnsKey(IArgumentOperation argument) => argument == Key;
        internal bool Accumulates => Aggregates;
    }

    private bool ApplyCallbacks(QueryValue.InvocationTarget call, QueryState state, IEnumerable<IArgumentOperation> callbacks,
        int? count, QueryState? exceptional, CallbackOutputs outputs)
    {
        var targets = callbacks.SelectMany(argument =>
            {
                var callback = new Callback(evaluator.CallbackArguments(call, argument, state), evaluator.EnumeratesCallbackResult(call, argument),
                    outputs.ReturnsValue(argument), aggregates: outputs.Accumulates, returnsKey: outputs.ReturnsKey(argument),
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
            return ApplySpanComparable(call, comparable, span, state, count, exceptional);
        }

        var comparers = call.Operation.Arguments.Where(argument => evaluator.UsesComparer(call, call.Parameter(argument))).ToArray();
        var defaultMethods = evaluator.DefaultComparerMethods(call, state).ToArray();
        var source = selectedSource ?? call.Source;
        if ((comparers.Length == 0 && defaultMethods.Length == 0) || source is null)
        {
            return false;
        }

        var operands = comparedValues.IsDefault
            ? FindComparerOperands(call, source, selectedSecond, state, comparers.Length == 0) : new ComparerOperands(comparedValues);
        if (operands is not { } comparison)
        {
            return false;
        }

        var targets = ComparerTargets(call, source, state, comparers, defaultMethods, comparison);
        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }

    private bool ApplySpanComparable(QueryValue.InvocationTarget call, IArgumentOperation comparable, IOperation span, QueryState state,
        int? count, QueryState? exceptional)
    {
        var spanOrigins = evaluator.InputOrigins(span, state);
        if (spanOrigins.Count > 0 && spanOrigins.All(origin => evaluator.KnownElementCount(origin) == 0))
        {
            return false;
        }

        var comparison = new Callback([evaluator.ElementArgument(span, state)], enumeratesResult: false, returnsResult: false);
        var comparisons = evaluator.SpanComparableCallbacks(call, comparable, state)
            .Select(target => (Target: (IOperation?)target.Operation, Callback: comparison.ForComparer(target.Method)));
        return ApplyCallbackTargets(call.Operation, state, comparisons, count, exceptional);
    }

    private readonly struct ComparerOperands(ImmutableArray<QueryValue.CallbackArgument> arguments, bool compareHead = false, bool compareTail = true)
    {
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal bool CompareHead { get; } = compareHead;
        internal bool CompareTail { get; } = compareTail;
    }

    private ComparerOperands? FindComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond,
        QueryState state, bool defaultComparerOnly)
    {
        if (evaluator.KeyedEqualityType(call) is not null)
        {
            return KeyedComparerOperands(call, source, state);
        }

        var orderingKey = new KeyedCollectionKeys(call.Operation);
        if (evaluator.OrderingSelector(call) is not null && state.GetOrigins(orderingKey) is var selectedKeys && !selectedKeys.IsEmpty)
        {
            var key = new QueryValue.CallbackArgument(state.Get(orderingKey), selectedKeys);
            return new ComparerOperands([key, key]);
        }

        if (evaluator.IsSpanComparison(call.Method) && call.SecondInput is { } compared)
        {
            return SpanComparisonOperands(call, source, compared, state);
        }

        if (evaluator.IsSpanSearch(call.Method) && call.SecondInput is { } searched)
        {
            return SpanSearchOperands(call, source, searched, state, defaultComparerOnly);
        }

        return CollectionComparerOperands(call, source, selectedSecond, state);
    }

    private ComparerOperands KeyedComparerOperands(QueryValue.InvocationTarget call, IOperation source, QueryState state)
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

        if (origins.IsEmpty)
        {
            return new ComparerOperands([]);
        }

        var key = new QueryValue.CallbackArgument(evidence, origins);
        return new ComparerOperands([key, key]);
    }

    private ComparerOperands? SpanComparisonOperands(QueryValue.InvocationTarget call, IOperation source, IOperation compared, QueryState state)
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
            return null;
        }

        return new ComparerOperands([evaluator.ElementArgument(source, state),
            sequence ? evaluator.ElementArgument(compared, state) : CallbackValue(compared, state)]);
    }

    private ComparerOperands? SpanSearchOperands(QueryValue.InvocationTarget call, IOperation source, IOperation searched, QueryState state,
        bool defaultComparerOnly)
    {
        var pattern = evaluator.HasSpanSecondOperand(call.Method);
        var sourceLength = evaluator.KnownElementCount(source);
        var patternLength = pattern ? evaluator.KnownElementCount(searched) : 1;
        if (sourceLength == 0 || patternLength == 0 || (sourceLength is { } size && patternLength > size)
            || (!pattern && defaultComparerOnly && HasNullValue(searched, state)))
        {
            return null;
        }

        var head = call.Method.Parameters.Length == 2;
        var tail = !head || pattern && patternLength != 1;
        return new ComparerOperands([evaluator.ElementArgument(source, state),
            pattern ? evaluator.ElementArgument(searched, state) : CallbackValue(searched, state)], head, tail);
    }

    private ComparerOperands? CollectionComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond, QueryState state)
    {
        if (evaluator.IsSequentialCollectionSearch(call.Method) && call.Argument(0) is { } searchedItem)
        {
            var populated = evaluator.InputOrigins(source, state).DefaultIfEmpty(source)
                .Where(origin => state.Get(new EmptyCollection(origin)) != QueryGuarantees.Both).ToImmutableHashSet();
            var evidence = evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped;
            return StoredComparerOperands(searchedItem, populated, evidence, state);
        }

        if (evaluator.IsDictionaryValueSearch(call.Method) && call.Argument(0) is { } searchedValue)
        {
            var values = StoredDictionaryValues(evaluator.InputOrigins(source, state).DefaultIfEmpty(source), state)
                .Where(value => !PersistenceOperations.IsNullConstant(value)).ToImmutableHashSet();
            return StoredComparerOperands(searchedValue, values, QueryGuarantees.None, state);
        }

        return SequenceComparerOperands(call, source, selectedSecond, state);
    }

    private ComparerOperands? StoredComparerOperands(IOperation searched, ImmutableHashSet<IOperation> values, QueryGuarantees evidence, QueryState state) =>
        values.IsEmpty || HasNullValue(searched, state) ? null
            : new ComparerOperands([new QueryValue.CallbackArgument(evidence, values), CallbackValue(searched, state)]);

    private ComparerOperands SequenceComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond, QueryState state)
    {
        if (call.Method.Name is "Contains" or "ContainsAsync" or "IndexOf" or "LastIndexOf" or "Remove" && call.SecondInput is { } searched)
        {
            return new ComparerOperands([evaluator.ElementArgument(source, state), CallbackValue(searched, state)]);
        }

        if (call.Method.Name is "SequenceEqual" or "SequenceEqualAsync" && (selectedSecond ?? call.SecondInput) is { } second)
        {
            return new ComparerOperands([evaluator.ElementArgument(source, state), evaluator.ElementArgument(second, state)]);
        }

        if (call.Method.Name == "BinarySearch" && (call.Argument("item") ?? call.Argument(ValueParameter)) is { } sought)
        {
            var element = evaluator.ElementArgument(source, state);
            var value = CallbackValue(sought, state);
            return new ComparerOperands(evaluator.IsMemoryExtension(call.Method) ? [value, element] : [element, value]);
        }

        return IdentityComparerOperands(call, source, state);
    }

    private ComparerOperands IdentityComparerOperands(QueryValue.InvocationTarget call, IOperation source, QueryState state)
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
            var evidence = sources.Aggregate(QueryGuarantees.Mapped, (known, input) => known & evaluator.InputEvidence(input, state));
            var element = new QueryValue.CallbackArgument(evidence, sources);
            return new ComparerOperands([element, element]);
        }

        return new ComparerOperands([]);
    }

    private QueryValue.CallbackArgument CallbackValue(IOperation? value, QueryState state) =>
        new(evaluator.InputEvidence(value, state), evaluator.InputOrigins(value, state));

    private IEnumerable<(IOperation? Target, Callback Callback)> ComparerTargets(QueryValue.InvocationTarget call, IOperation source,
        QueryState state, IArgumentOperation[] comparers, QueryValue.DefaultComparerCallback[] defaultMethods, ComparerOperands comparison)
    {
        var arguments = comparison.Arguments;
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false);
        var targets = comparers.SelectMany(argument => evaluator.ComparerCallbacks(call, argument, state))
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
        if (arguments.Length != 2)
        {
            return targets;
        }

        if (comparison.CompareHead)
        {
            targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[1], arguments[0], state));
        }

        if (comparison.CompareTail)
        {
            targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[0], arguments[1], state));
        }

        return targets;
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
        var element = new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped, origins);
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

        var receiver = new QueryValue.CallbackArgument(QueryGuarantees.None, [collection]);
        var value = spread is null ? new QueryValue.CallbackArgument(evaluator.InputEvidence(element, state), evaluator.InputOrigins(element, state))
            : new QueryValue.CallbackArgument(evaluator.InputEvidence(spread, state) & QueryGuarantees.Mapped, [spread]);
        var arguments = insertion.IsExtensionMethod ? ImmutableArray.Create(receiver, value) : [value];
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false, binding: (insertion, insertion.IsStatic ? null : receiver));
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
        if (AnalyzeFunction(body, method, collection, state,
            inputs: new FunctionInputs(constructedMethod: factory, valueArguments: [collection], callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional)) is { } result)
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
        return new Callback(operands, enumeratesResult: false, returnsResult: false, binding: (target.Method, ComparerComponent(receiver, target.Components, state)));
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
                        evidence = QueryGuarantees.None;
                    }
                }
                else if (TryTupleElement(value, index, state, out var componentEvidence, out var componentOrigins))
                {
                    origins.UnionWith(componentOrigins);
                    evidence &= componentEvidence;
                }
                else
                {
                    evidence = QueryGuarantees.None;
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
            ? QueryGuarantees.Both : QueryGuarantees.None, []);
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
            state.Assign(new EmptyCollection(owner), QueryGuarantees.Both, []);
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
            ClearStoredComparerEntries(owners.Single(), call.Method.ContainingType, state);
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
            owners = [.. owners.Where(owner => state.Get(new EmptyCollection(owner)) != QueryGuarantees.Both)];
        }

        var keys = StoredComparerInputs(call, value, state);
        foreach (var key in keys)
        {
            ApplyStoredComparers(call.Operation, owners, key, state, exceptional, bulk);
        }

        if (!keys.IsEmpty && call.Method.Name is "Add" or "TryAdd" or "UnionWith" or "SymmetricExceptWith" or "GetOrAdd" or "AddOrUpdate")
        {
            UpdateStoredComparerEntries(owners, value, state);
            if (evaluator.IsConcurrentDictionary(call.Method.ContainingType))
            {
                AddKey(receiver, value, state);
            }
        }
    }

    private void ClearStoredComparerEntries(IOperation owner, INamedTypeSymbol type, QueryState state)
    {
        state.Assign(new EmptyCollection(owner), QueryGuarantees.Both, []);
        state.Forget(new KeyedCollectionKeys(owner));
        if (evaluator.IsDictionary(type))
        {
            var empty = evaluator.IsConcurrentDictionary(type) ? QueryGuarantees.Both : QueryGuarantees.None;
            state.Assign(new DictionaryValues(owner), empty, []);
        }
    }

    private ImmutableArray<IArgumentOperation> StoredComparerInputs(QueryValue.InvocationTarget call, IArgumentOperation value, QueryState state)
    {
        if (!evaluator.IsConcurrentDictionary(call.Method.ContainingType))
        {
            return [value];
        }

        if (HasNullValue(value, state))
        {
            return [];
        }

        return call.Method is { Name: "TryRemove", Parameters.Length: 1 }
            ? [.. evaluator.InputOrigins(value, state).Select(evaluator.PairKey).OfType<IArgumentOperation>()
                .DefaultIfEmpty(value).Where(key => !HasNullValue(key, state))]
            : [value];
    }

    private static void UpdateStoredComparerEntries(ImmutableHashSet<IOperation> owners, IArgumentOperation value, QueryState state)
    {
        foreach (var owner in owners)
        {
            state.Forget(new EmptyCollection(owner));
            if (value.Value.Type is INamedTypeSymbol { IsTupleType: true })
            {
                var keys = new KeyedCollectionKeys(owner);
                state.Assign(keys, QueryGuarantees.Mapped, state.GetOrigins(keys).Add(value));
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
            if (evaluator.IsConcurrentDictionary(dictionary.Type))
            {
                RecordConcurrentDictionaryValue(dictionary, new QueryValue.CallbackArgument(evaluator.InputEvidence(value, input), origins), state);
            }
            else
            {
                var slot = new DictionaryValues(dictionary);
                state.Assign(slot, QueryGuarantees.None, state.GetOrigins(slot).Union(origins));
            }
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

    private bool ApplyCollectionSearch(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.UsesCollectionSearchDispatch(call.Method) || call.Source is not { } source || call.SecondInput is not { } value)
        {
            return false;
        }

        var bufferedSources = new HashSet<IOperation>();
        state.ReplaceWith(Merge(evaluator.InputOrigins(source, state).DefaultIfEmpty(source).Select(receiver =>
            AnalyzeCollectionSearch(call, value, receiver, state.Copy(), exceptional, bufferedSources))));
        return true;
    }

    private QueryState AnalyzeCollectionSearch(QueryValue.InvocationTarget call, IOperation value, IOperation receiver,
        QueryState input, QueryState? exceptional, HashSet<IOperation> bufferedSources)
    {
        if (QueryValue.HasBufferedInput(receiver, input))
        {
            if (bufferedSources.Add(receiver))
            {
                var sources = QueryValue.GetBufferedInput(receiver, input);
                input.ReplaceWith(Merge(sources.Select(origin => AnalyzeCollectionSearch(call, value, origin, input.Copy(), exceptional, bufferedSources))));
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

        var implementation = evaluator.CollectionSearchImplementation(receiver, call.Method, input);
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return AnalyzeFunction(body, method, call.Operation, input,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: [value], bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional)) ?? input;
        }

        if (implementation is null && call.Method.IsStatic)
        {
            ApplyDeferredEffects([receiver], input, exceptional, call.Method.Parameters[0].Type);
        }

        if (call.Method.IsStatic || (evaluator.KnownElementCount(receiver) != 0 && !HasNullValue(value, input)))
        {
            ApplyComparers(call, input, exceptional, receiver);
        }
        return input;
    }

    private void ApplyStoredComparers(IOperation call, ImmutableHashSet<IOperation> owners, IOperation value, QueryState state,
        QueryState? exceptional, bool bulk)
    {
        var candidate = new QueryValue.CallbackArgument(evaluator.InputEvidence(value, state) & QueryGuarantees.Mapped,
            evaluator.InputOrigins(value, state));
        ApplyCallbackTargets(call, state, owners.SelectMany(owner => StoredComparerCallbacks(owner, value, candidate, state, bulk)),
            count: null, exceptional);
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> StoredComparerCallbacks(IOperation owner, IOperation value,
        QueryValue.CallbackArgument candidate, QueryState state, bool bulk)
    {
        var compare = bulk || state.Get(new EmptyCollection(owner)) != QueryGuarantees.Both;
        var entries = evaluator.IsDictionary(owner.Type) ? QueryValue.KeyOrigins([owner], state).ToImmutableHashSet() : [owner];
        var explicitCallbacks = evaluator.IsConcurrentDictionary(owner.Type)
            ? ConcurrentKeyComparerCallbacks(owner, candidate, new QueryValue.CallbackArgument(candidate.Evidence, entries), state, compare)
            : StoredExplicitComparerCallbacks(owner, new QueryValue.CallbackArgument(candidate.Evidence, candidate.Origins.Union(entries)), state, compare);
        return explicitCallbacks.Concat(evaluator.DefaultCollectionComparerMethods(owner, state, compare)
            .Select(target => (Target: (IOperation?)owner, Callback: BindStoredComparer(target, owner, value, candidate, entries, state))));
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> StoredExplicitComparerCallbacks(IOperation owner,
        QueryValue.CallbackArgument item, QueryState state, bool compare)
    {
        var callback = new Callback([item, item], enumeratesResult: false, returnsResult: false);
        var equality = evaluator.ComparerCallbacks(state.GetOrigins(new CollectionComparer(owner, equality: true)), state, equality: true,
            hashesOnly: !compare);
        var explicitCallbacks = compare ? equality.Concat(evaluator.ComparerCallbacks(
            state.GetOrigins(new CollectionComparer(owner, equality: false)), state, equality: false)) : equality;
        return explicitCallbacks.Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> ConcurrentKeyComparerCallbacks(IOperation owner, QueryValue.CallbackArgument candidate,
        QueryValue.CallbackArgument incumbent, QueryState state, bool compare)
    {
        var comparer = state.GetOrigins(new CollectionComparer(owner, equality: true));
        var contract = evaluator.ConcurrentDictionaryKeyComparerContract(owner.Type!);
        var hash = new Callback([candidate], enumeratesResult: false, returnsResult: false);
        foreach (var target in evaluator.ComparerCallbacks(comparer, state, equality: true, hashesOnly: true, comparerContract: contract))
        {
            yield return (target.Operation, hash.ForComparer(target.Method));
        }

        if (compare)
        {
            var equality = new Callback([incumbent, candidate], enumeratesResult: false, returnsResult: false);
            foreach (var target in evaluator.ComparerCallbacks(comparer, state, equality: true, comparesOnly: true, comparerContract: contract))
            {
                yield return (target.Operation, equality.ForComparer(target.Method));
            }
        }
    }

    private Callback BindStoredComparer(QueryValue.DefaultComparerCallback target, IOperation owner, IOperation value,
        QueryValue.CallbackArgument candidate, ImmutableHashSet<IOperation> entries, QueryState state)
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
        return DefaultComparerTarget(target, equalityMethod ? incumbent : key, equalityMethod ? key : incumbent, state);
    }

    private bool ApplyCallbackTargets(IOperation call, QueryState state,
        IEnumerable<(IOperation? Target, Callback Callback)> callbacks, int? count, QueryState? exceptional, bool maySkip = true,
        Func<QueryState, IEnumerable<(IOperation? Target, Callback Callback)>>? repeatTargets = null)
    {
        var targets = callbacks.ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        var possible = Invoke(state, initial: true);
        if (count is null && maySkip)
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

        QueryState Invoke(QueryState input, bool initial)
        {
            var applicable = !initial && repeatTargets is not null ? repeatTargets(input) : targets;
            return Merge(applicable.Select(target =>
            {
                var callback = target.Callback.ForInvocation(initial);
                return (target.Target is { } operation ? AnalyzeCallbackTarget(operation, call, input, callback, exceptional) : null)
                    ?? UnknownCallback(call, input, callback);
            }))!;
        }
    }

    private QueryState? AnalyzeCallbackTarget(IOperation operation, IOperation call, QueryState state, Callback callback, QueryState? exceptional)
    {
        if (callback.SourceMethod is not { } implementation)
        {
            return AnalyzeDelegateTarget(operation, call, state, bindArguments: false, callback: callback, exceptional: exceptional);
        }

        var receiver = callback.BoundReceiver is null ? operation : null;
        return TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            ? AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional))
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
            unknown.Assign(call, QueryGuarantees.None, unknown.GetOrigins(call));
        }

        if (callback.ReturnsKey)
        {
            var storage = new KeyedCollectionKeys(call);
            unknown.Assign(storage, QueryGuarantees.None, unknown.GetOrigins(storage));
        }

        return unknown;
    }

    private static bool IsIteratorBody(SyntaxNode declaration) => declaration.DescendantNodes(node => node == declaration
        || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<YieldStatementSyntax>().Any();

    private void ApplySequenceEqual(QueryValue.InvocationTarget call, IOperation first, IOperation second, QueryState state, QueryState? exceptional)
    {
        var firstOrigins = evaluator.InputOrigins(first, state).DefaultIfEmpty(first);
        var secondOrigins = evaluator.InputOrigins(second, state).DefaultIfEmpty(second);
        var paths = firstOrigins.SelectMany(left => secondOrigins.Select(right => CompareSequencePair(call, left, right, state, exceptional)));
        state.ReplaceWith(Merge(paths));
    }

    private readonly struct SequenceOperand(IOperation value, IMethodSymbol? count, IMethodSymbol? index)
    {
        internal IOperation Value { get; } = value;
        internal IMethodSymbol? Count { get; } = count;
        internal IMethodSymbol? Index { get; } = index;
        internal bool IsArray => Value.Type is IArrayTypeSymbol { IsSZArray: true };
        internal bool HasCount => Count is not null || IsArray;
        internal bool HasIndex => Index is not null || IsArray;
    }

    private QueryState CompareSequencePair(QueryValue.InvocationTarget call, IOperation left, IOperation right, QueryState state, QueryState? exceptional)
    {
        var input = state.Copy();
        if (PersistenceOperations.IsNullConstant(left) || PersistenceOperations.IsNullConstant(right))
        {
            return input;
        }

        var (leftCount, leftIndex) = evaluator.CollectionFastPath(left, call.Method, input);
        var (rightCount, rightIndex) = evaluator.CollectionFastPath(right, call.Method, input);
        var first = new SequenceOperand(left, leftCount, leftIndex);
        var second = new SequenceOperand(right, rightCount, rightIndex);
        if (first.HasCount && second.HasCount)
        {
            var measured = ReadSequenceCount(first, input, exceptional, out var leftSize);
            if (measured is null || ReadSequenceCount(second, measured, exceptional, out var rightSize) is not { } counted)
            {
                return input;
            }

            if (leftSize is not null && rightSize is not null && leftSize != rightSize)
            {
                return counted;
            }

            if (first.HasIndex && second.HasIndex)
            {
                return CompareMeasuredSequences(call, first, second, counted, exceptional, rightSize);
            }

            input = counted;
        }

        ApplyDeferredEffects([left], input, exceptional, call.Method.Parameters[0].Type);
        ApplyDeferredEffects([right], input, exceptional, call.Method.Parameters[1].Type);
        ApplyComparers(call, input, exceptional, left, right);
        return input;
    }

    private QueryState CompareMeasuredSequences(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState counted,
        QueryState? exceptional, int? rightSize)
    {
        var indexed = ReadSequenceCount(left, counted, exceptional, out var indexedSize);
        var size = left.IsArray ? indexedSize ?? rightSize : indexedSize;
        return indexed is null ? counted : CompareSequenceIndices(call, left, right, indexed, exceptional, size);
    }

    private QueryState? ReadSequenceCount(SequenceOperand operand, QueryState input, QueryState? exceptional, out int? size)
    {
        size = evaluator.KnownElementCount(operand.Value);
        if (operand.Count is not { } getter)
        {
            return input;
        }

        var measured = ReadCollectionAccessor(getter, operand.Value, input, exceptional, returnsResult: true, out var sizes);
        var constant = PersistenceOperations.IntConstant(sizes.FirstOrDefault());
        if (constant is { } known && sizes.All(origin => PersistenceOperations.IntConstant(origin) == known))
        {
            size = known;
        }

        return measured;
    }

    private QueryState CompareSequenceIndices(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState input,
        QueryState? exceptional, int? size)
    {
        if (size is <= 0 || CompareSequenceItems(call, left, right, input, exceptional) is not { } compared)
        {
            return input;
        }

        if (size is null)
        {
            compared.Intersect(input);
        }

        for (var index = 1; (size is null || index < size) && CompareSequenceItems(call, left, right, compared, exceptional) is { } next; index++)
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
    }

    private QueryState? CompareSequenceItems(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState input,
        QueryState? exceptional)
    {
        var path = ReadSequenceItem(left, input.Copy(), exceptional, out var leftValue);
        if (path is null || ReadSequenceItem(right, path, exceptional, out var rightValue) is not { } pair)
        {
            return null;
        }

        ApplyComparers(call, pair, exceptional, left.Value, right.Value, [leftValue, rightValue], count: 1);
        return pair;
    }

    private QueryState? ReadSequenceItem(SequenceOperand operand, QueryState input, QueryState? exceptional, out QueryValue.CallbackArgument value)
    {
        ImmutableHashSet<IOperation> origins = [];
        var read = operand.Index is { } getter
            ? ReadCollectionAccessor(getter, operand.Value, input, exceptional, returnsResult: true, out origins) : input;
        value = new QueryValue.CallbackArgument(evaluator.InputEvidence(operand.Value, input) & QueryGuarantees.Mapped,
            origins.IsEmpty ? [operand.Value] : origins);
        return read;
    }

    private readonly struct FastPathAccess(IArgumentOperation? index = null, bool buffersSource = false)
    {
        internal IArgumentOperation? Index { get; } = index;
        internal bool BuffersSource { get; } = buffersSource;
    }

    private readonly struct FastPathTraversal(IMethodSymbol operation, ITypeSymbol inputType, FastPathAccess access,
        QueryState? exceptional, (bool ReadsElements, bool AtMostOne) enumeration, (bool NeedsCount, bool CountsFirst, bool SkipsEmpty) counting,
        (int? Offset, bool? FromEnd) index)
    {
        internal IMethodSymbol Operation { get; } = operation;
        internal ITypeSymbol InputType { get; } = inputType;
        internal FastPathAccess Access { get; } = access;
        internal QueryState? Exceptional { get; } = exceptional;
        internal bool ReadsElements => enumeration.ReadsElements;
        internal bool AtMostOne => enumeration.AtMostOne;
        internal bool NeedsCount => counting.NeedsCount;
        internal bool CountsFirst => counting.CountsFirst;
        internal bool SkipsEmpty => counting.SkipsEmpty;

        internal bool CanAccess(IOperation size)
        {
            if (PersistenceOperations.IntConstant(size) is not { } length)
            {
                return true;
            }

            return Operation.Name switch
            {
                "Single" or "SingleOrDefault" => length == 1,
                "ElementAtOrDefault" when index.Offset is { } position && index.FromEnd is { } end
                    => (uint)(end ? length - position : position) < (uint)length,
                _ => length > 0
            };
        }
    }

    private bool ApplyCollectionFastPath(IMethodSymbol operation, IOperation source, QueryState state, QueryState? exceptional,
        bool readsElements, bool atMostOne, FastPathAccess access = default)
    {
        var (offset, fromEnd) = IndexArgument(access.Index?.Value);
        var needsCount = operation.Name != "ElementAt" || fromEnd is not false;
        var countsFirst = evaluator.CountsBeforeConstructorEnumeration(operation) || evaluator.IsEnumerableToDictionary(operation);
        var skipsEmpty = evaluator.DictionarySkipsEmptySource(operation);
        var inputType = source is IArgumentOperation argument ? argument.Parameter!.Type : operation.Parameters[0].Type;
        var traversal = new FastPathTraversal(operation, inputType, access, exceptional, (readsElements, atMostOne),
            (needsCount, countsFirst, skipsEmpty), (offset, fromEnd));
        var origins = evaluator.InputOrigins(source, state);
        var terminal = !access.BuffersSource && !origins.OfType<IInvocationOperation>()
            .Any(call => !QueryValue.HasBufferedInput(call, state) && evaluator.IsDeferredCallbackApi(call.TargetMethod))
            ? operation : null;

        var mayEnumerate = false;
        var paths = origins.DefaultIfEmpty(source).Select(origin =>
            {
                var (result, enumerates) = TraverseFastPath(origin, state.Copy(), traversal, terminal);
                mayEnumerate |= enumerates;
                return result;
            });
        state.ReplaceWith(Merge(paths));
        return skipsEmpty && !mayEnumerate;
    }

    private (QueryState State, bool Enumerates) TraverseFastPath(IOperation origin, QueryState input, FastPathTraversal traversal, IMethodSymbol? terminal)
    {
        var (count, indexer) = evaluator.CollectionFastPath(origin, traversal.Operation, input, traversal.Access.BuffersSource);
        if (count is not null || indexer is not null)
        {
            return ReadFastPathCollection(origin, input, traversal, count, indexer);
        }

        if (traversal.Operation.Name != "TryGetNonEnumeratedCount" || QueryValue.HasBufferedInput(origin, input))
        {
            ApplyDeferredEffects([origin], input, traversal.Exceptional, traversal.InputType, traversal.ReadsElements, traversal.AtMostOne, terminal);
            return (input, true);
        }

        return (input, false);
    }

    private (QueryState State, bool Enumerates) ReadFastPathCollection(IOperation origin, QueryState input, FastPathTraversal traversal,
        IMethodSymbol? count, IMethodSymbol? indexer)
    {
        ImmutableHashSet<IOperation> sizes = [];
        var measured = count is not null && traversal.NeedsCount
            ? ReadCollectionAccessor(count, origin, input, traversal.Exceptional, returnsResult: indexer is not null || traversal.SkipsEmpty, out sizes)
            : input;
        if (measured is null)
        {
            return (input, false);
        }

        var enumerates = traversal.CountsFirst && (!traversal.SkipsEmpty || sizes.IsEmpty || sizes.Any(size => PersistenceOperations.IntConstant(size) != 0));
        if (enumerates)
        {
            ApplyDeferredEffects([origin], measured, traversal.Exceptional, traversal.InputType, traversal.ReadsElements, traversal.AtMostOne);
        }

        var proceeds = traversal.Operation.Name == "ElementAt" || sizes.IsEmpty || sizes.Any(traversal.CanAccess);
        var result = indexer is not null && proceeds
            ? ReadCollectionAccessor(indexer, origin, measured, traversal.Exceptional, returnsResult: false, out _, traversal.Access.Index) ?? measured
            : measured;
        return (result, enumerates);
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
        var result = AnalyzeFunction(body, method, token, input,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: arguments, callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional));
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

    private void ApplyDeferredEffects(IOperation source, QueryState state, QueryState? exceptional, bool readsElements = true, bool atMostOne = false) =>
        ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional,
            source is IArgumentOperation argument ? argument.Parameter!.Type : source.Type, readsElements, atMostOne);

    private void ApplyDeferredEffects(IEnumerable<IOperation> origins, QueryState state, QueryState? exceptional = null, ITypeSymbol? inputType = null,
        bool readsElements = true, bool atMostOne = false, IMethodSymbol? terminal = null) =>
        new DeferredEvaluation(this, evaluator, functions, state, exceptional, origins).Run(inputType, readsElements, atMostOne, terminal);

    private void ApplyBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state, QueryState? exceptional)
    {
        if (!functions.ActiveBuffers.Add(call.Operation))
        {
            return;
        }

        try
        {
            ConsumeBufferedSource(call, source, terminal, state, exceptional);
        }
        finally
        {
            functions.ActiveBuffers.Remove(call.Operation);
        }
    }

    private void ConsumeBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state,
        QueryState? exceptional)
    {
        var reverse = call.Method.Name == "Reverse";
        var name = terminal?.Name;
        var countOnly = name is "TryGetNonEnumeratedCount" or "Count";
        var canCount = name == "Any" && CanCountBufferedSource(source, terminal!, state);
        EnumerateBufferedSource(call, source, terminal, state, exceptional, (reverse, countOnly));

        if (!reverse && !countOnly && !canCount)
        {
            var count = name is "ToArray" or "ToList" && evaluator.KnownElementCount(source) is < 2 ? 0 : (int?)null;
            ApplyCallbackEffects(call, state, count, exceptional);
        }
    }

    private void EnumerateBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state,
        QueryState? exceptional, (bool Reverse, bool CountOnly) flags)
    {
        var name = terminal?.Name;
        var (reverse, countOnly) = flags;
        var firstOrLast = name is "First" or "FirstOrDefault" or "Last" or "LastOrDefault";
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
            ApplyCollectionFastPath(call.Method, source, state, exceptional, readsElements: true, atMostOne: false, new FastPathAccess(buffersSource: true));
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
        while (RunCursorMethod(receiver, advance, entry, capture, returnsResult: true, out var outcomes) is { } advanced)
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

            if (RunCursorMethod(receiver, current, advanced, capture, returnsResult: false, out _) is not { } next)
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

        CompleteEnumerationCursor(receiver, type, advance, state, completed, failed, ReportFailure);

        void CaptureFailure(QueryState escaped) => failed = Merge(new[] { failed, escaped }.OfType<QueryState>());
        void ReportFailure(QueryState escaped) => exceptional?.Intersect(escaped);
    }

    private void CompleteEnumerationCursor(IOperation receiver, INamedTypeSymbol type, IMethodSymbol advance, QueryState state,
        QueryState? completed, QueryState? failed, Action<QueryState> reportFailure)
    {
        var dispose = evaluator.EnumeratorDisposal(type, advance);
        if (completed is not null && RunCursorMethod(receiver, dispose, completed, reportFailure, returnsResult: false, out _) is { } cleaned)
        {
            state.ReplaceWith(cleaned);
        }

        if (failed is not null && RunCursorMethod(receiver, dispose, failed, reportFailure, returnsResult: false, out _) is { } unwound)
        {
            reportFailure(unwound);
        }
    }

    private QueryState? RunCursorMethod(IOperation receiver, IMethodSymbol? implementation, QueryState input, Action<QueryState>? escaped, bool returnsResult,
        out ImmutableHashSet<IOperation> resultOrigins)
    {
        resultOrigins = [];
        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return input.Copy();
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
        var result = AnalyzeFunction(body, method, token, input,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
            effects: new FunctionEffects(onEscape: escaped));
        if (returnsResult && result is not null)
        {
            resultOrigins = result.GetOrigins(token);
            result.Forget(token);
        }

        return result;
    }

    private void ApplyIteratorEvidence(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        if (!functions.Iterators.TryGetValue(call, out var targets))
        {
            return;
        }

        var evidence = QueryGuarantees.Both;
        foreach (var (Body, Method, Evaluator) in targets)
        {
            var effects = new QueryFlow(graph, Evaluator, functions, cancellationToken)
                .AnalyzeFunction(Body, Method, call, state,
                    effects: new FunctionEffects(exceptional: exceptional, enumerate: true));
            evidence &= effects?.Get(call) ?? QueryGuarantees.None;
            state.Intersect(effects ?? new QueryState());
        }

        state.InvalidateContents([call], QueryGuarantees.Both & ~evidence);
    }

    private void ApplyCollectionMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var mutation = CollectionMutation(call.Method);
        if (mutation != QueryGuarantees.None && call.Receiver is { } collection)
        {
            Invalidate(state, collection, mutation);
        }

        ApplyArrayMutation(call, state, exceptional);
    }

    private QueryGuarantees CollectionMutation(IMethodSymbol method)
    {
        if (method is { Name: "SetValue", IsStatic: false, ContainingType.SpecialType: SpecialType.System_Array }
            || (method.Name is "Fill" or nameof(Array.Clear) && evaluator.IsWritableSpan(method.ContainingType))
            || (method.Name == "TryAdd" && evaluator.IsDictionary(method.ContainingType))
            || evaluator.IsQueueStackInsertion(method) || evaluator.IsLinkedListInsertion(method))
        {
            return QueryGuarantees.Both;
        }

        var mutation = NamedCollectionMutation(method.Name);
        return mutation != QueryGuarantees.None && (method.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            || evaluator.IsNonGenericList(method.ContainingType)) ? mutation : QueryGuarantees.None;
    }

    private static QueryGuarantees NamedCollectionMutation(string name)
    {
        if (s_collectionInsertions.Contains(name))
        {
            return QueryGuarantees.Both;
        }

        return name is "Reverse" or "Sort" ? QueryGuarantees.Sorted : QueryGuarantees.None;
    }

    private void ApplyArrayMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        var isArray = method.ContainingType.SpecialType == SpecialType.System_Array;
        if (evaluator.CopiesToCollection(method) && HasMutationExtent(call))
        {
            foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsCopyDestination(method, call.Parameter(argument))))
            {
                MarkCollectionWrite(state, destination, QueryGuarantees.Both, sequence: call.Source);
            }

            return;
        }

        switch (method.Name)
        {
            case "Replace" or "ReplaceAny" or "ReplaceAnyExcept" when evaluator.IsMemoryExtension(method):
                ApplyReplacementMutation(call, state, exceptional);
                break;
            case "Write" or "TryWrite" when method.IsStatic && evaluator.IsMemoryMarshal(method):
                MarkCollectionWrite(state, call.Argument(0), QueryGuarantees.Both);
                break;
            case "Shuffle" when evaluator.IsRandom(method):
                MarkCollectionWrite(state, call.Argument(0), QueryGuarantees.Sorted);
                break;
            case "GetItems" when evaluator.SamplesIntoSpan(method):
                ApplySamplingMutation(call, state);
                break;
            case "Reverse" or "Sort":
                ApplyOrderingMutation(call, state, isArray);
                break;
            case "Fill" or nameof(Array.Clear) when isArray && HasMutationExtent(call):
                MarkCollectionWrite(state, call.Argument("array"), QueryGuarantees.Both, call.Argument(ValueParameter));
                break;
            case "Copy" or "ConstrainedCopy" when isArray && HasMutationExtent(call):
                MarkCollectionWrite(state, call.Argument("destinationArray"), QueryGuarantees.Both, sequence: call.Argument("sourceArray"));
                break;
        }
    }

    private void ApplyReplacementMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        ApplyReplacementComparers(call, state, exceptional);
        var replacement = call.Argument("newValue");
        if (call.Argument("destination") is { } destination)
        {
            MarkCollectionWrite(state, destination, QueryGuarantees.Both, replacement, call.Source);
        }
        else
        {
            MarkCollectionWrite(state, call.Source, QueryGuarantees.Both, replacement);
        }
    }

    private void ApplyReplacementComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Argument("oldValue") is not { } oldValue)
        {
            return;
        }

        var source = call.Source!;
        var count = evaluator.KnownElementCount(source);
        if (count == 0 || count > evaluator.KnownElementCount(call.Argument("destination")))
        {
            return;
        }

        var element = CollectionElementArgument(source, state);
        var old = CallbackValue(oldValue, state);
        var comparer = call.Argument("comparer");
        var (receiver, argument) = comparer is null ? (old, element) : (element, old);
        var targets = HasNullValue(oldValue, state) ? []
            : DefaultComparerTargets(source, evaluator.DefaultReplacementComparers(call, state), receiver, argument, state);
        if (comparer is not null)
        {
            var callback = new Callback([element, old], enumeratesResult: false, returnsResult: false);
            targets = targets.Concat(evaluator.ComparerCallbacks(call, comparer, state)
                .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method))));
        }

        ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }

    private QueryValue.CallbackArgument CollectionElementArgument(IOperation source, QueryState state)
    {
        var element = evaluator.ElementArgument(source, state);
        var origins = evaluator.InputOrigins(source, state)
            .SelectMany(origin => state.CopiedElementOrigins(origin).Union(PersistenceOperations.LiteralCollectionElements(origin) ?? []))
            .SelectMany(item => evaluator.InputOrigins(item, state));
        return new QueryValue.CallbackArgument(element.Evidence, element.Origins.Union(origins));
    }

    private void ApplySamplingMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var choices = call.Argument("choices");
        var target = call.Argument("destination");
        if (evaluator.KnownElementCount(choices) is not 0 && evaluator.KnownElementCount(target) is not 0)
        {
            MarkCollectionWrite(state, target, QueryGuarantees.Both, sequence: choices);
        }
    }

    private void ApplyOrderingMutation(QueryValue.InvocationTarget call, QueryState state, bool isArray)
    {
        if (isArray && HasMutationExtent(call))
        {
            MarkCollectionWrite(state, call.Argument("array"), QueryGuarantees.Sorted);
            MarkCollectionWrite(state, call.Argument("keys"), QueryGuarantees.Sorted);
            MarkCollectionWrite(state, call.Argument("items"), QueryGuarantees.Sorted);
        }
        else if (evaluator.IsMemoryExtension(call.Method))
        {
            foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsWritableSpan(call.Parameter(argument)?.Type)))
            {
                MarkCollectionWrite(state, destination, QueryGuarantees.Sorted);
            }
        }
    }

    private static bool HasMutationExtent(QueryValue.InvocationTarget call) =>
        PersistenceOperations.ConstantValue((call.Argument("length") ?? call.Argument("count"))?.Value) is not (0 or 0L);

    private void MarkCollectionWrite(QueryState state, IOperation? destination, QueryGuarantees evidence, IOperation? element = null,
        IOperation? sequence = null)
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

    private readonly struct Callback(ImmutableArray<QueryValue.CallbackArgument> arguments, bool enumeratesResult, bool returnsResult,
        bool aggregates = false, bool returnsKey = false, bool preservesTaskResult = false,
        (IMethodSymbol? Method, QueryValue.CallbackArgument? Receiver) binding = default)
    {
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal bool EnumeratesResult { get; } = enumeratesResult;
        internal bool ReturnsResult { get; } = returnsResult;
        internal bool IsInitialInvocation { get; }
        internal bool Aggregates { get; } = aggregates;
        internal bool ReturnsKey { get; } = returnsKey;
        internal bool PreservesTaskResult { get; } = preservesTaskResult;
        internal IMethodSymbol? SourceMethod { get; } = binding.Method;
        internal QueryValue.CallbackArgument? BoundReceiver { get; } = binding.Receiver;

        private Callback(Callback original, bool initial, IMethodSymbol? method)
            : this(original.Arguments, original.EnumeratesResult, original.ReturnsResult, original.Aggregates, original.ReturnsKey,
                original.PreservesTaskResult, (method, original.BoundReceiver))
        {
            IsInitialInvocation = initial;
        }

        internal Callback ForInvocation(bool initial) => new(this, initial, SourceMethod);

        internal Callback ForComparer(IMethodSymbol? method) => new(this, IsInitialInvocation, method);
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
