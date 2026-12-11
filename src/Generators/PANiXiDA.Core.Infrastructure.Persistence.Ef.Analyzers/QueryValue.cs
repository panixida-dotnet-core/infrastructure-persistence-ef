using System.Collections.Immutable;
using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed class QueryValue(PersistenceModule module, ITypeSymbol model, ITypeSymbol? sortModel, INamedTypeSymbol? repository,
    QueryGuarantees pagination, QueryGuarantees basePagination, QueryValue.RepositoryReceiver? repositoryReceiver = null)
{
    private const string ComparerType = "System.Collections.Generic.Comparer`1";
    private const string SequenceCompareToMethod = "SequenceCompareTo";
    private const string ComparerContract = "System.Collections.Generic.IComparer`1";
    private const string AsSpanMethod = "AsSpan";
    private const string SelectorParameter = "selector";
    private const string GenericTaskType = "System.Threading.Tasks.Task`1";
    private const string KeyValuePairType = "System.Collections.Generic.KeyValuePair`2";
    private const string ResultSelectorParameter = "resultSelector";
    private const string TaskType = "System.Threading.Tasks.Task";
    private const string PredicateParameter = "predicate";
    private const string DefaultValueParameter = "defaultValue";
    private const string EnumerableType = "System.Linq.Enumerable";
    private const string SequenceEqualAsyncMethod = "SequenceEqualAsync";
    private const string ExceptByMethod = "ExceptBy";
    private const string IntersectByMethod = "IntersectBy";
    private const string MoveNextAsyncMethod = "MoveNextAsync";

    private static readonly ImmutableHashSet<MethodKind> s_analyzableMethodKinds =
    [
        MethodKind.Ordinary, MethodKind.Constructor, MethodKind.StaticConstructor, MethodKind.PropertyGet, MethodKind.PropertySet,
        MethodKind.EventAdd, MethodKind.EventRemove, MethodKind.Conversion, MethodKind.UserDefinedOperator, MethodKind.ExplicitInterfaceImplementation
    ];

    private readonly ImmutableDictionary<ITypeParameterSymbol, ITypeSymbol> _typeArguments =
        ImmutableDictionary.Create<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);

    private static readonly HashSet<string> s_sequenceMaterializers = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.ToArray), "ToArrayAsync", "ToList", "ToListAsync", "ToHashSet", "ToHashSetAsync"
    };

    private static readonly HashSet<string> s_sequenceOperators = new(s_sequenceMaterializers, StringComparer.Ordinal)
    {
        "Where", "Take", "Skip", "AsQueryable",
        "AsAsyncEnumerable", "ToAsyncEnumerable", "AsEnumerable", "OfType", "Cast", "TakeWhile", "SkipWhile", "TakeLast", "SkipLast",
        nameof(Enumerable.DefaultIfEmpty)
    };

    private static readonly HashSet<string> s_elementOperators = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.First), "FirstAsync", nameof(Enumerable.FirstOrDefault), "FirstOrDefaultAsync", "Single", "SingleAsync", "SingleOrDefault",
        "SingleOrDefaultAsync", "Last", "LastAsync", "LastOrDefault", "LastOrDefaultAsync", "ElementAt",
        "ElementAtAsync", "ElementAtOrDefault", "ElementAtOrDefaultAsync", "MinBy", "MaxBy", "MinByAsync", "MaxByAsync"
    };

    private static readonly HashSet<string> s_deferredOperators = new(StringComparer.Ordinal)
    {
        "Where", "Take", "Skip", "AsQueryable", "AsAsyncEnumerable", "ToAsyncEnumerable", "AsEnumerable",
        "OfType", "Cast", "TakeWhile", "SkipWhile", "TakeLast", "SkipLast", nameof(Enumerable.DefaultIfEmpty)
    };

    private static readonly HashSet<string> s_primaryOrdering = new(StringComparer.Ordinal)
    {
        "Order", "OrderDescending", "OrderBy", "OrderByDescending", "Reverse"
    };

    private static readonly HashSet<string> s_orderingExtrema = new(StringComparer.Ordinal)
    {
        "Min", "Max", "MinBy", "MaxBy", "MinAsync", "MaxAsync", "MinByAsync", "MaxByAsync"
    };

    private static readonly HashSet<string> s_predicateElementReaders = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Count), "LongCount", "Any", "CountAsync", "LongCountAsync", "AnyAsync"
    };

    private static readonly HashSet<string> s_singleAdvanceOperators = new(StringComparer.Ordinal)
    {
        "Any", "AnyAsync", nameof(Enumerable.First), "FirstAsync", nameof(Enumerable.FirstOrDefault), "FirstOrDefaultAsync", nameof(System.Collections.IEnumerator.MoveNext), MoveNextAsyncMethod
    };

    private static readonly HashSet<string> s_deferredElementReaders = new(StringComparer.Ordinal)
    {
        "Where", "TakeWhile", "SkipWhile", "Distinct", "DistinctBy", "Union", "UnionBy", "Intersect", IntersectByMethod, "Except", ExceptByMethod
    };

    private static readonly HashSet<string> s_defaultEqualityOperators = new(StringComparer.Ordinal)
    {
        "Distinct", "Union", "Intersect", "Except", "ToHashSet", "ToHashSetAsync", nameof(Enumerable.Contains), "ContainsAsync", nameof(Enumerable.SequenceEqual), SequenceEqualAsyncMethod
    };

    private static readonly HashSet<string> s_eagerSequenceOperators = new(s_sequenceMaterializers, StringComparer.Ordinal)
    {
        "Aggregate", "All", "Any", "Average", nameof(Enumerable.Contains), nameof(Enumerable.Count), "CountAsync", "LongCount", "LongCountAsync", "Max", "MaxAsync",
        "Min", "MinAsync", "Sum", "ToDictionary", "ToDictionaryAsync", "ToLookup"
    };

    private static readonly HashSet<string> s_collectionCallbackOperators = new(StringComparer.Ordinal)
    {
        nameof(System.Threading.Tasks.Parallel.ForEach), "Exists", "Find", "FindAll", "FindIndex", nameof(List<>.FindLast), "FindLastIndex", "TrueForAll",
        "RemoveAll", nameof(Array.ConvertAll), "Sort", nameof(Array.BinarySearch)
    };

    private static readonly HashSet<string> s_eagerSetOperators = new(StringComparer.Ordinal)
    {
        "UnionWith", "IntersectWith", "ExceptWith", "SymmetricExceptWith", "IsSubsetOf", "IsProperSubsetOf",
        "IsSupersetOf", "IsProperSupersetOf", "Overlaps", "SetEquals"
    };

    private static readonly HashSet<string> s_storedComparerOperators = new(StringComparer.Ordinal)
    {
        "Add", "TryAdd", nameof(Enumerable.Contains), "ContainsKey", "TryGetValue", nameof(List<>.Remove)
    };

    private const string ConfiguredAsyncEnumerable = "System.Runtime.CompilerServices.ConfiguredCancelableAsyncEnumerable`1";
    private const string CollectionsMarshal = "System.Runtime.InteropServices.CollectionsMarshal";
    private const string EqualityComparerContract = "System.Collections.Generic.IEqualityComparer`1";
    private const int SuppressTaskExceptionsFlag = 2;

    private static readonly HashSet<string> s_efQueryOptions = new(StringComparer.Ordinal)
    {
        "AsNoTracking", "AsNoTrackingWithIdentityResolution", "AsTracking", "IgnoreAutoIncludes",
        "IgnoreQueryFilters", "Include", "ThenInclude", "TagWith", "TagWithCallSite"
    };

    internal void CaptureEvaluation(IOperation operation, QueryState state)
    {
        var value = PersistenceOperations.ArgumentValue(operation);
        state.StoreEvaluation(operation, EvaluateCurrent(value, state), CurrentOrigins(value, state));
    }

    internal ImmutableHashSet<IOperation> Origins(IOperation? operation, QueryState state) =>
        operation is null ? [] : state.GetEvaluationOrigins(operation) ?? CurrentOrigins(operation, state);

    internal ImmutableHashSet<IOperation> CallableOrigins(IOperation operation, QueryState state)
    {
        var origins = Origins(operation, state);
        return origins.Except(origins.OfType<IInvocationOperation>().Where(call => IsInvocationMarker(call, state)));
    }

    private bool IsInvocationMarker(IInvocationOperation call, QueryState state)
    {
        if (IsAnalyzedCall(call))
        {
            var result = state.GetOrigins(call);
            return !result.IsEmpty && !result.Contains(call);
        }

        return call.TargetMethod.Name == nameof(System.Threading.Tasks.Task.FromResult) && IsAwaitable(call.TargetMethod.ContainingType);
    }

    private ImmutableHashSet<IOperation> CurrentOrigins(IOperation operation, QueryState state)
    {
        if (state.GetSourceResult(operation) is { } result)
        {
            return result.Origins;
        }

        if (ValueOperand(operation) is { } operand)
        {
            return Origins(operand, state);
        }

        return operation switch
        {
            ILocalReferenceOperation local => state.GetOrigins(local.Local),
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } instance => state.ReceiverOrigins(instance),
            IParameterReferenceOperation parameter => ParameterOrigins(parameter, state),
            IFlowCaptureReferenceOperation capture => state.GetOrigins(capture.Id),
            IDelegateCreationOperation creation => Origins(creation.Target, state),
            IPropertyReferenceOperation { Instance: { } owner } property when IsValueProperty(property.Property) => Origins(owner, state),
            IImplicitIndexerReferenceOperation { IndexerSymbol: IMethodSymbol method } indexer when IsStorageView(method) => Origins(indexer.Instance, state),
            IObjectCreationOperation creation => CreationOrigins(creation, state),
            IInvocationOperation call => CurrentInvocationOrigins(call, state),
            _ => [operation]
        };
    }

    private static ImmutableHashSet<IOperation> ParameterOrigins(IParameterReferenceOperation parameter, QueryState state)
    {
        var origins = state.GetOrigins(parameter.Parameter);
        return origins.IsEmpty && PersistenceSymbols.IsDelegate(parameter.Type) ? [parameter] : origins;
    }

    private ImmutableHashSet<IOperation> CreationOrigins(IObjectCreationOperation creation, QueryState state)
    {
        if (creation.Arguments.Length == 1 && (IsValueTask(creation.Type) || IsTaskValueTaskWrapper(creation) || PersistenceSymbols.IsNullable(creation.Type)))
        {
            return Origins(creation.Arguments[0], state);
        }

        return BackingCollection(creation) is { } collection ? Origins(collection, state) : [creation];
    }

    private ImmutableHashSet<IOperation> CurrentInvocationOrigins(IInvocationOperation call, QueryState state)
    {
        if (!IsAnalyzedCall(call))
        {
            return InvocationOrigins(new InvocationTarget(call), state);
        }

        var result = state.GetOrigins(call);
        return state.ForwardsTask(call) ? result : result.Add(call);
    }

    internal QueryGuarantees Evaluate(IOperation? operation, QueryState state) =>
        operation is null ? QueryGuarantees.None : state.GetEvaluation(operation) ?? EvaluateCurrent(operation, state);

    private QueryGuarantees EvaluateCurrent(IOperation operation, QueryState state)
    {
        if (state.GetSourceResult(operation) is { } result)
        {
            return result.Evidence;
        }

        if (ValueOperand(operation) is { } operand)
        {
            return Evaluate(operand, state);
        }

        switch (operation.Kind)
        {
            case OperationKind.LocalReference:
                return state.Get(((ILocalReferenceOperation)operation).Local);
            case OperationKind.InstanceReference:
                if (((IInstanceReferenceOperation)operation).ReferenceKind == InstanceReferenceKind.ContainingTypeInstance)
                {
                    return state.ReceiverEvidence();
                }

                break;
            case OperationKind.ParameterReference:
                return state.Get(((IParameterReferenceOperation)operation).Parameter);
            case OperationKind.FlowCaptureReference:
                return state.Get(((IFlowCaptureReferenceOperation)operation).Id);
            case OperationKind.Invocation:
                var call = (IInvocationOperation)operation;
                return IsAnalyzedCall(call) ? state.Get(call) : Invocation(new InvocationTarget(call), state);
            case OperationKind.ObjectCreation:
                return Creation((IObjectCreationOperation)operation, state);
            case OperationKind.ArrayElementReference:
                var element = (IArrayElementReferenceOperation)operation;
                return Evaluate(element.ArrayReference, state) & (IsArraySlice(element) ? QueryGuarantees.Both : QueryGuarantees.Mapped);
            case OperationKind.PropertyReference:
                return EvaluateProperty((IPropertyReferenceOperation)operation, state);
            case OperationKind.ImplicitIndexerReference:
                return EvaluateIndexer((IImplicitIndexerReferenceOperation)operation, state);
            case OperationKind.FieldReference:
                var field = (IFieldReferenceOperation)operation;
                if (field.Field.ContainingType.IsTupleType)
                {
                    return state.Get(field);
                }

                break;
            case OperationKind.ArrayCreation:
                return ArrayCreation((IArrayCreationOperation)operation, state);
            case OperationKind.CollectionExpression:
                var collection = (ICollectionExpressionOperation)operation;
                return Collection(collection.Elements, state, collection.Type);
            case OperationKind.Spread:
                return Evaluate(((ISpreadOperation)operation).Operand, state);
        }

        return NullEvidence(operation);
    }

    private IOperation? ValueOperand(IOperation operation) => operation.Kind switch
    {
        OperationKind.Argument => ((IArgumentOperation)operation).Value,
        OperationKind.Await => ((IAwaitOperation)operation).Operation,
        OperationKind.TranslatedQuery => ((ITranslatedQueryOperation)operation).Operation,
        OperationKind.SimpleAssignment => ((ISimpleAssignmentOperation)operation).Value,
        OperationKind.Conversion when PreservesStorage((IConversionOperation)operation) => ((IConversionOperation)operation).Operand,
        _ => null
    };

    private QueryGuarantees EvaluateProperty(IPropertyReferenceOperation operation, QueryState state)
    {
        var property = operation.Property;
        if (IsCollectionIndexer(property) || IsLinkedListNodeValue(property))
        {
            return Evaluate(operation.Instance, state) & QueryGuarantees.Mapped;
        }

        if (IsKeyProjection(property))
        {
            return KeyEvidence(state.GetOrigins(operation), state);
        }

        return IsValueProperty(property) ? Evaluate(operation.Instance, state) : NullEvidence(operation);
    }

    private QueryGuarantees EvaluateIndexer(IImplicitIndexerReferenceOperation operation, QueryState state) => operation.IndexerSymbol switch
    {
        IPropertySymbol property when IsCollectionIndexer(property) => Evaluate(operation.Instance, state) & QueryGuarantees.Mapped,
        IMethodSymbol method when IsListSlice(method) || IsStorageView(method) => Evaluate(operation.Instance, state),
        _ => NullEvidence(operation)
    };

    private static QueryGuarantees NullEvidence(IOperation operation) =>
        PersistenceOperations.IsNullConstant(operation) ? QueryGuarantees.Both : QueryGuarantees.None;

    private bool IsAnalyzedCall(IInvocationOperation call) =>
        call.TargetMethod.MethodKind is MethodKind.LocalFunction or MethodKind.DelegateInvoke
        || IsDisposal(call.TargetMethod) || SourceHelper(call.TargetMethod, dispatchResolved: !call.IsVirtual) is not null;

    internal bool IsDisposal(IMethodSymbol method) => method.Parameters.IsEmpty && method.Name switch
    {
        "Dispose" => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.IDisposable")),
        "DisposeAsync" => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.IAsyncDisposable")),
        _ => false
    };

    internal IMethodSymbol? SourceHelper(IMethodSymbol? method, bool dispatchResolved = false)
    {
        if (method is not { IsAbstract: false, IsExtern: false } || !s_analyzableMethodKinds.Contains(method.MethodKind)
            || (!dispatchResolved && DispatchesVirtually(method) && !method.ContainingType.IsSealed))
        {
            return null;
        }

        var definition = method.OriginalDefinition;
        var implementation = definition.PartialImplementationPart ?? definition;
        var declarations = method is
        {
            MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true, Parameters.IsEmpty: true,
            ContainingType.TypeKind: TypeKind.Class
        } ? method.ContainingType.DeclaringSyntaxReferences : implementation.DeclaringSyntaxReferences;
        if (!declarations.Any(reference => module.Compilation.ContainsSyntaxTree(reference.SyntaxTree) && module.Options.IsAuthorSource(reference.SyntaxTree))
            || (method.Name == "ProjectTo" && MatchesMapper(method.ContainingType, method))
            || (method.Name == "ApplySorting" && MatchesSorter(method.ContainingType, method)))
        {
            return null;
        }

        return implementation;
    }

    internal static bool DispatchesVirtually(IMethodSymbol? method) => method is { IsSealed: false }
        && (method.IsVirtual || method.IsOverride || method.IsAbstract);

    internal bool CatchesAllExceptions(ITypeSymbol? type) => type is null or { SpecialType: SpecialType.System_Object }
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Exception"));

    internal INamedTypeSymbol? ExactReceiverType(IOperation receiver, QueryState state)
    {
        var operand = PersistenceOperations.UnwrapBuiltInConversions(receiver)!;
        if (operand.Type is { } declaredType && ResolveTypeParameter(declaredType) is INamedTypeSymbol { IsSealed: true } type)
        {
            return type;
        }

        var origins = InputOrigins(receiver, state);
        if (repositoryReceiver is { } context && origins.Count == 1 && origins.Contains(context.Origin))
        {
            return context.Type;
        }

        return origins.FirstOrDefault()?.Type is INamedTypeSymbol originType
            && origins.All(origin => (originType.IsSealed || origin is IObjectCreationOperation) && PersistenceSymbols.Equal(origin.Type, originType))
            ? originType : null;
    }

    internal bool IsStandardDynamicConversion(IConversionOperation conversion, QueryState state) =>
        conversion.Type is { } target && ExactReceiverType(conversion.Operand, state) is { } source
        && module.Compilation.ClassifyCommonConversion(source, target) is { IsImplicit: true, IsUserDefined: false };

    internal bool CanOverflowLiftedOrEnumConversion(IConversionOperation conversion, ITypeSymbol? source, ITypeSymbol? target)
    {
        var sourceUnderlying = (source as INamedTypeSymbol)?.EnumUnderlyingType;
        var targetUnderlying = (target as INamedTypeSymbol)?.EnumUnderlyingType;
        if ((sourceUnderlying is null && targetUnderlying is null && !conversion.Conversion.IsNullable) || source is null || target is null
            || module.Compilation.ClassifyCommonConversion(sourceUnderlying ?? source, targetUnderlying ?? target)
                is not { IsNumeric: true, IsImplicit: false })
        {
            return false;
        }

        var arithmeticContext = conversion.Syntax.Ancestors().FirstOrDefault(node => node is CheckedExpressionSyntax or CheckedStatementSyntax);
        return arithmeticContext is null ? module.Compilation.Options.CheckOverflow
            : arithmeticContext.IsKind(SyntaxKind.CheckedExpression) || arithmeticContext.IsKind(SyntaxKind.CheckedStatement);
    }

    internal static IMethodSymbol? VirtualImplementation(INamedTypeSymbol type, IMethodSymbol? target)
    {
        if (target is null)
        {
            return null;
        }

        if (target.ContainingType.TypeKind == TypeKind.Interface)
        {
            return Construct(type.FindImplementationForInterfaceMember(target.ConstructedFrom) as IMethodSymbol);
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(target.Name).OfType<IMethodSymbol>())
            {
                for (var method = candidate; method is not null; method = method.OverriddenMethod)
                {
                    if (SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, target.OriginalDefinition))
                    {
                        return Construct(candidate);
                    }
                }
            }
        }

        return null;

        IMethodSymbol? Construct(IMethodSymbol? implementation) => implementation is { IsGenericMethod: true }
            ? implementation.ConstructedFrom.Construct([.. target.TypeArguments]) : implementation;
    }

    internal ISymbol? DynamicInstanceMember(IOperation receiver, string name, QueryState state)
    {
        for (var type = ExactReceiverType(receiver, state); type is not null; type = type.BaseType)
        {
            var members = type.GetMembers(name);
            if (!members.IsEmpty)
            {
                return members.FirstOrDefault(member => !member.IsStatic && member.DeclaredAccessibility == Accessibility.Public
                    && (member is IFieldSymbol || member is IPropertySymbol { IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public }));
            }
        }

        return null;
    }

    internal IMethodSymbol? ObjectToString(INamedTypeSymbol type) => ObjectVirtualMethod(type, nameof(object.ToString), parameterCount: 0);

    internal IMethodSymbol? RecordPrintMembers(INamedTypeSymbol type) => type.GetMembers("PrintMembers").OfType<IMethodSymbol>()
        .FirstOrDefault(method => method is { IsStatic: false, ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 1 }
            && PersistenceSymbols.IsDefinition(method.Parameters[0].Type, module.Type("System.Text.StringBuilder")));

    internal IMethodSymbol? ObjectEquals(INamedTypeSymbol type)
    {
        var implementation = ObjectVirtualMethod(type, nameof(object.Equals), parameterCount: 1);
        return type.IsRecord && implementation is { IsImplicitlyDeclared: true }
            ? DefaultEqualityMethods(type, hashes: false, compares: true).SingleOrDefault() ?? implementation : implementation;
    }

    private IMethodSymbol? ObjectVirtualMethod(INamedTypeSymbol type, string name, int parameterCount)
    {
        var target = module.Compilation.GetSpecialType(SpecialType.System_Object).GetMembers(name).OfType<IMethodSymbol>()
            .SingleOrDefault(method => !method.IsStatic && method.Parameters.Length == parameterCount);
        return VirtualImplementation(type, target);
    }

    internal ITypeSymbol? StringSequenceElement(ITypeSymbol? values) =>
        values is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T } sequence
            ? ResolveTypeParameter(sequence.TypeArguments[0]) : null;

    internal bool IsStringBuilder(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Text.StringBuilder"));

    internal bool IsStringBuilderHandler(INamedTypeSymbol type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Text.StringBuilder+AppendInterpolatedStringHandler"));

    internal bool WritesFormattedText(InvocationTarget call, QueryState state)
    {
        if (call.Method.IsStatic)
        {
            return PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type("System.Console"));
        }

        var writer = module.Type("System.IO.TextWriter");
        if (!PersistenceSymbols.IsDefinition(call.Method.ContainingType, writer) || call.Receiver is not { } receiver)
        {
            return false;
        }

        var origins = InputOrigins(receiver, state);
        return origins.IsEmpty || origins.Any(origin => origin is not IFieldReferenceOperation { Field: { Name: "Null", IsStatic: true } field }
            || !PersistenceSymbols.IsDefinition(field.ContainingType, writer));
    }

    internal bool FormatsInterpolation(IInterpolationOperation operation) =>
        operation.Parent!.Parent is not IConversionOperation conversion
        || (!PersistenceSymbols.IsDefinition(conversion.Type, module.Type("System.FormattableString"))
            && !PersistenceSymbols.IsDefinition(conversion.Type, module.Type("System.IFormattable")));

    internal IMethodSymbol? FormattingMethod(INamedTypeSymbol type, bool allowsSpan)
    {
        var span = InterfaceMethod(module.Type("System.ISpanFormattable"), "TryFormat");
        if (allowsSpan && span is not null && module.Type("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler") is not null
            && type.FindImplementationForInterfaceMember(span) is IMethodSymbol spanImplementation)
        {
            return spanImplementation;
        }

        return FormattingCallback(type, "System.IFormattable", nameof(object.ToString)) ?? ObjectToString(type);
    }

    internal bool ConvertsObjectToString(IMethodSymbol method) => method.IsStatic && method.Name == nameof(object.ToString)
        && method.Parameters.FirstOrDefault()?.Type.SpecialType == SpecialType.System_Object
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Convert"));

    internal IMethodSymbol? ObjectConversionFormatter(INamedTypeSymbol type) => FormattingCallback(type, "System.IConvertible", nameof(object.ToString))
        ?? FormattingCallback(type, "System.IFormattable", nameof(object.ToString));

    internal CompositeFormatPlan FormatItems(InvocationTarget call, QueryState state)
    {
        if (call.Argument("format") is not { } format)
        {
            return CompositeFormatPlan.Unknown;
        }

        var compositeType = module.Type("System.Text.CompositeFormat");
        var parsed = PersistenceSymbols.IsDefinition(format.Value.Type, compositeType);
        var origins = InputOrigins(format, state);
        if (PersistenceOperations.IsNullConstant(format.Value) || (!origins.IsEmpty && origins.All(PersistenceOperations.IsNullConstant)))
        {
            return new CompositeFormatPlan([], isKnown: true, isNull: true);
        }

        var pattern = PersistenceOperations.ConstantValue(format.Value) as string;
        if (pattern is null && origins.Count == 1)
        {
            var origin = origins.Single();
            if (origin is IInvocationOperation { TargetMethod: { Name: "Parse", IsStatic: true } parse, Arguments.Length: 1 } creation
                && PersistenceSymbols.IsDefinition(parse.ContainingType, compositeType))
            {
                origin = creation.Arguments[0].Value;
            }

            pattern = PersistenceOperations.ConstantValue(origin) as string;
        }

        return pattern is null ? CompositeFormatPlan.Unknown : ParseFormatItems(pattern, parsed);
    }

    private static CompositeFormatPlan ParseFormatItems(string pattern, bool parsed)
    {
        var items = ImmutableArray.CreateBuilder<(int Index, bool AllowsSpan)>();
        var index = 0;
        while (index < pattern.Length)
        {
            var character = pattern[index++];
            if (character is not ('{' or '}'))
            {
                continue;
            }

            if (index < pattern.Length && pattern[index] == character)
            {
                index++;
                continue;
            }

            if (character == '}' || !TryReadFormatItem(pattern, ref index, out var position, out var width))
            {
                return CompositeFormatPlan.Unknown;
            }

            items.Add((position, parsed || width <= 0));
            index++;
        }

        return new CompositeFormatPlan(items.ToImmutable(), isKnown: true, isNull: false);
    }

    private static bool TryReadFormatItem(string pattern, ref int index, out int position, out int width)
    {
        width = 0;
        if (!TryReadFormatNumber(pattern, ref index, signed: false, out position))
        {
            return false;
        }

        SkipFormatSpaces(pattern, ref index);
        if (index < pattern.Length && pattern[index] == ',')
        {
            index++;
            SkipFormatSpaces(pattern, ref index);
            if (!TryReadFormatNumber(pattern, ref index, signed: true, out width))
            {
                return false;
            }

            SkipFormatSpaces(pattern, ref index);
        }

        if (index < pattern.Length && pattern[index] == ':')
        {
            index++;
            while (index < pattern.Length && pattern[index] is not ('{' or '}'))
            {
                index++;
            }
        }

        return index < pattern.Length && pattern[index] == '}';
    }

    private static bool TryReadFormatNumber(string pattern, ref int index, bool signed, out int value)
    {
        var start = index;
        if (signed && index < pattern.Length && pattern[index] == '-')
        {
            index++;
        }

        while (index < pattern.Length && pattern[index] is >= '0' and <= '9')
        {
            index++;
        }

        var styles = signed ? NumberStyles.AllowLeadingSign : NumberStyles.None;
        return int.TryParse(pattern.Substring(start, index - start), styles, CultureInfo.InvariantCulture, out value);
    }

    private static void SkipFormatSpaces(string pattern, ref int index)
    {
        while (index < pattern.Length && pattern[index] == ' ')
        {
            index++;
        }
    }

    internal readonly struct CompositeFormatPlan(ImmutableArray<(int Index, bool AllowsSpan)> items, bool isKnown, bool isNull)
    {
        internal ImmutableArray<(int Index, bool AllowsSpan)> Items { get; } = items;
        internal bool IsKnown { get; } = isKnown;
        internal bool IsNull { get; } = isNull;
        internal static CompositeFormatPlan Unknown => new([], isKnown: false, isNull: false);
    }

    internal IMethodSymbol? FormatProviderMethod(INamedTypeSymbol receiver) => FormattingCallback(receiver, "System.IFormatProvider", "GetFormat");

    internal IMethodSymbol? CustomFormatterMethod(INamedTypeSymbol receiver) => FormattingCallback(receiver, "System.ICustomFormatter", "Format");

    private IMethodSymbol? FormattingCallback(INamedTypeSymbol receiver, string contract, string member) =>
        VirtualImplementation(receiver, InterfaceMethod(module.Type(contract), member));

    internal bool MayUseCustomFormatter(IOperation provider, QueryState state)
    {
        var culture = module.Type("System.Globalization.CultureInfo");
        var origins = InputOrigins(provider, state);
        return origins.IsEmpty || origins.Any(origin => !PersistenceOperations.IsNullConstant(origin)
            && (origin is not IPropertyReferenceOperation { Property: { Name: "InvariantCulture", IsStatic: true } property }
                || !PersistenceSymbols.IsDefinition(property.ContainingType, culture))
            && (origin is not IObjectCreationOperation creation || !PersistenceSymbols.IsDefinition(creation.Type, culture)));
    }

    internal ControlFlowGraph? SourceHelperGraph(IMethodSymbol method, CancellationToken cancellationToken)
    {
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            if (!module.Compilation.ContainsSyntaxTree(reference.SyntaxTree))
            {
                continue;
            }

            var declaration = reference.GetSyntax(cancellationToken);
            var semanticModel = module.Compilation.GetSemanticModel(reference.SyntaxTree);
            switch (semanticModel.GetOperation(declaration, cancellationToken))
            {
                case IMethodBodyOperation methodBody:
                    return ControlFlowGraph.Create(methodBody, cancellationToken);
                case IConstructorBodyOperation constructorBody:
                    return ControlFlowGraph.Create(constructorBody, cancellationToken);
                case IBlockOperation accessorBody:
                    return ControlFlowGraph.Create(accessorBody, cancellationToken);
            }
        }

        return null;
    }

    internal IEnumerable<ControlFlowGraph> MemberInitializers(INamedTypeSymbol type, bool isStatic, CancellationToken cancellationToken)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (!module.Compilation.ContainsSyntaxTree(reference.SyntaxTree) || !module.Options.IsAuthorSource(reference.SyntaxTree)
                || reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
            {
                continue;
            }

            var semantic = module.Compilation.GetSemanticModel(reference.SyntaxTree);
            var candidates = declaration.Members.SelectMany(member => member switch
            {
                FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.StaticKeyword) == isStatic && !field.Modifiers.Any(SyntaxKind.ConstKeyword)
                    => field.Declaration.Variables.Select(variable => variable.Initializer).OfType<EqualsValueClauseSyntax>(),
                PropertyDeclarationSyntax { Initializer: { } initializer } property when property.Modifiers.Any(SyntaxKind.StaticKeyword) == isStatic
                    => [initializer],
                _ => []
            });
            foreach (var candidate in candidates)
            {
                if (ControlFlowGraph.Create(candidate, semantic, cancellationToken) is { } initializer)
                {
                    yield return initializer;
                }
            }
        }
    }

    internal IMethodSymbol? CollectionInsertionMethod(ICollectionExpressionOperation collection, IOperation element, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (collection.Type is not INamedTypeSymbol type)
        {
            return null;
        }

        var argument = element switch
        {
            ISpreadOperation { ElementType: { } itemType } => DefaultValue(itemType),
            { Syntax: ExpressionSyntax expression } => expression,
            _ => null
        };
        if (argument is null)
        {
            return null;
        }

        var invocation = SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
            DefaultValue(type), SyntaxFactory.IdentifierName("Add")),
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(argument))));
        var semantic = module.Compilation.GetSemanticModel(collection.Syntax.SyntaxTree);
        var method = semantic.GetSpeculativeSymbolInfo(element.Syntax.SpanStart, invocation, SpeculativeBindingOption.BindAsExpression).Symbol as IMethodSymbol;
        return method?.GetConstructedReducedFrom() ?? method;

        static DefaultExpressionSyntax DefaultValue(ITypeSymbol type) =>
            SyntaxFactory.DefaultExpression(SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
    }

    private QueryValue(PersistenceModule module, ITypeSymbol model, ITypeSymbol? sortModel, INamedTypeSymbol? repository,
        QueryGuarantees pagination, QueryGuarantees basePagination, QueryValue.RepositoryReceiver? repositoryReceiver,
        ImmutableDictionary<ITypeParameterSymbol, ITypeSymbol> typeArguments)
        : this(module, model, sortModel, repository, pagination, basePagination, repositoryReceiver)
    {
        _typeArguments = typeArguments;
    }

    internal QueryValue WithMethodBinding(IMethodSymbol? method)
    {
        if (method is null)
        {
            return this;
        }

        var arguments = _typeArguments;
        var definition = method.OriginalDefinition;
        Bind(definition.TypeParameters, method.TypeArguments);
        if (definition.PartialImplementationPart is { } implementation)
        {
            Bind(implementation.TypeParameters, method.TypeArguments);
        }

        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            Bind(type.OriginalDefinition.TypeParameters, type.TypeArguments);
        }

        return ReferenceEquals(arguments, _typeArguments) ? this
            : new QueryValue(module, model, sortModel, repository, pagination, basePagination, repositoryReceiver, arguments);

        void Bind(ImmutableArray<ITypeParameterSymbol> parameters, ImmutableArray<ITypeSymbol> values)
        {
            for (var index = 0; index < parameters.Length; index++)
            {
                var bound = ResolveBoundType(values[index]);
                if (!PersistenceSymbols.Equal(parameters[index], bound))
                {
                    arguments = arguments.SetItem(parameters[index], bound);
                }
            }
        }
    }

    internal bool SameMethodBindings(QueryValue other) => ReferenceEquals(_typeArguments, other._typeArguments)
        || QueryState.SameEntries(_typeArguments, other._typeArguments, static (left, right) => PersistenceSymbols.Equal(left, right));

    internal DeconstructionInfo Deconstruction(IDeconstructionAssignmentOperation operation)
    {
        var syntax = operation.Syntax;
        var semanticModel = module.Compilation.GetSemanticModel(syntax.SyntaxTree);
        return syntax is AssignmentExpressionSyntax assignment
            ? semanticModel.GetDeconstructionInfo(assignment)
            : semanticModel.GetDeconstructionInfo((ForEachVariableStatementSyntax)syntax.Parent!);
    }

    private QueryGuarantees ArrayCreation(IArrayCreationOperation array, QueryState state)
    {
        if (array.Initializer is { } initializer)
        {
            return Collection(initializer.ElementValues, state);
        }

        return array.DimensionSizes.Any(size => PersistenceOperations.ConstantValue(size) is 0)
            ? QueryGuarantees.Both : QueryGuarantees.None;
    }

    private QueryGuarantees Collection(IEnumerable<IOperation> elements, QueryState state, ITypeSymbol? targetType = null)
    {
        var values = elements.ToArray();
        if (values.Length == 0)
        {
            return QueryGuarantees.Both;
        }

        if (values.Length == 1 && values[0] is ISpreadOperation spread)
        {
            var evidence = Evaluate(spread.Operand, state);
            return targetType is INamedTypeSymbol target && (IsSet(target) || target.AllInterfaces.Any(IsSet))
                ? evidence & QueryGuarantees.Mapped : evidence;
        }

        return values.All(value => Evaluate(value, state).HasFlag(QueryGuarantees.Mapped))
            ? QueryGuarantees.Mapped : QueryGuarantees.None;
    }

    private QueryGuarantees Creation(IObjectCreationOperation creation, QueryState state)
    {
        if (PersistenceSymbols.IsNullable(creation.Type))
        {
            return creation.Arguments.Length == 0 ? QueryGuarantees.Both : Evaluate(creation.Arguments[0], state);
        }

        if (IsValueTask(creation.Type) || IsTaskValueTaskWrapper(creation))
        {
            return Evaluate(creation.Arguments.FirstOrDefault(), state);
        }

        if (BackingCollection(creation) is { } source)
        {
            return Evaluate(source, state);
        }

        var preservesOrder = IsList(creation.Type) || IsQueue(creation.Type) || IsLinkedList(creation.Type);
        if ((!preservesOrder && !IsStack(creation.Type) && !IsSet(creation.Type) && !IsDictionary(creation.Type))
            || creation.Syntax is BaseObjectCreationExpressionSyntax { Initializer.Expressions.Count: > 0 })
        {
            return QueryGuarantees.None;
        }

        var collection = CollectionConstructorSource(creation);
        var guarantees = preservesOrder ? QueryGuarantees.Both : QueryGuarantees.Mapped;
        return collection is null ? QueryGuarantees.Both : Evaluate(collection, state) & guarantees;
    }

    internal IArgumentOperation? CollectionConstructorSource(IObjectCreationOperation creation)
    {
        var dictionary = IsDictionary(creation.Type);
        var collection = dictionary || IsList(creation.Type) || IsSet(creation.Type) || IsSequentialCollection(creation.Type);
        return collection ? creation.Arguments.FirstOrDefault(argument =>
        {
            var parameterType = argument.Parameter!.Type;
            return parameterType.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                || (dictionary && IsDictionary(parameterType));
        }) : null;
    }

    internal bool UsesCollectionConstructorFastPath(IObjectCreationOperation creation) => IsList(creation.Type) || IsQueue(creation.Type)
        || IsStack(creation.Type) || IsSet(creation.Type) || IsHashDictionary(creation.Type);

    internal bool CountsBeforeConstructorEnumeration(IMethodSymbol method) => method.MethodKind == MethodKind.Constructor
        && (IsHashDictionary(method.ContainingType)
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Collections.Generic.HashSet`1")));

    private bool IsHashDictionary(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.Dictionary`2"));

    internal static IArgumentOperation? LazyFactory(IObjectCreationOperation creation) =>
        creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == "valueFactory");

    internal bool IsLazyValue(IPropertySymbol property) => property.Name == nameof(Nullable<>.Value) && IsLazyType(property.ContainingType);

    internal bool IsLazyType(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Lazy`1"));

    internal bool IsLazyInitialization(InvocationTarget call) => call.Method.Name == "EnsureInitialized"
        && PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type("System.Threading.LazyInitializer"));

    internal IEnumerable<ComparerCallback> CollectionConstructorComparers(IObjectCreationOperation creation, IOperation source, QueryState state)
    {
        var count = KnownElementCount(source);
        if (count == 0)
        {
            return [];
        }

        return creation.Arguments.Where(argument => IsEqualityComparer(argument.Parameter)
                || count is not 1 && IsOrderingComparer(argument.Parameter))
            .SelectMany(argument => ComparerCallbacks(InputOrigins(argument, state), state, IsEqualityComparer(argument.Parameter),
                hashesOnly: count == 1, comparerContract: argument.Parameter!.Type));
    }

    internal IEnumerable<DefaultComparerCallback> DefaultConstructorComparerMethods(IObjectCreationOperation creation, IOperation source, QueryState state)
    {
        var count = KnownElementCount(source);
        return count == 0 ? [] : DefaultCollectionComparerMethods(creation, state, compare: count != 1);
    }

    internal IEnumerable<IArgumentOperation> CollectionComparerArguments(IObjectCreationOperation creation) => IsComparerCollection(creation.Type)
        ? creation.Arguments.Where(argument => IsOrderingComparer(argument.Parameter) || IsEqualityComparer(argument.Parameter)) : [];

    internal bool IsComparerCollection(ITypeSymbol? type) => IsSet(type) || IsDictionary(type);

    internal bool IsPriorityQueue(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.PriorityQueue`2"));

    internal IEnumerable<ComparerCallback> StoredPriorityQueueComparers(IOperation owner, QueryState state)
    {
        var origins = state.GetOrigins(new CollectionComparer(owner, equality: false));
        return origins.IsEmpty ? [] : ComparerCallbacks(origins, state, equality: false, comparesOnly: true,
            comparerContract: ConstructContract(ComparerContract, ((INamedTypeSymbol)owner.Type!).TypeArguments[1]));
    }

    internal IEnumerable<DefaultComparerCallback> DefaultPriorityQueueComparers(IOperation owner, QueryState state)
    {
        if (owner is not IObjectCreationOperation { Type: INamedTypeSymbol queue } creation
            || ResolveTypeParameter(queue.TypeArguments[1]) is not INamedTypeSymbol priority)
        {
            return [];
        }

        var comparer = creation.Arguments.FirstOrDefault(argument => IsOrderingComparer(argument.Parameter));
        return UsesDefaultComparer(comparer, state, equality: false)
            ? DefaultComponentComparers(priority, hashes: false, compares: true, ordered: true) : [];
    }

    internal IEnumerable<DefaultComparerCallback> DefaultPriorityQueueElementComparers(InvocationTarget call,
        IArgumentOperation? comparer, QueryState state) =>
        UsesDefaultComparer(comparer, state, equality: true) ? DefaultValueEqualityComparers(call.Method.ContainingType.TypeArguments[0]) : [];

    internal IEnumerable<DefaultComparerCallback> DefaultValueEqualityComparers(ITypeSymbol type) =>
        ResolveTypeParameter(type) is INamedTypeSymbol value ? DefaultComponentComparers(value, hashes: false, compares: true, ordered: false) : [];

    internal bool IsComparerCollectionExpression(ICollectionExpressionOperation expression) =>
        expression.ConstructMethod is { MethodKind: MethodKind.Constructor } method && IsComparerCollection(method.ContainingType);

    private bool IsOrderedComparerCollection(ITypeSymbol type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.SortedSet`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.SortedDictionary`2"));

    internal IEnumerable<DefaultComparerCallback> DefaultCollectionComparerMethods(IOperation owner, QueryState state, bool compare)
    {
        if (owner.Type is not INamedTypeSymbol collection || !IsComparerCollection(collection) || collection.TypeArguments.FirstOrDefault() is not { } key
            || ResolveTypeParameter(key) is not INamedTypeSymbol element
            || (owner is not IObjectCreationOperation && (owner is not ICollectionExpressionOperation expression || !IsComparerCollectionExpression(expression))))
        {
            return [];
        }

        var ordered = IsOrderedComparerCollection(collection);
        var comparator = owner is IObjectCreationOperation creation ? CollectionComparerArguments(creation).FirstOrDefault() : null;
        if (!UsesDefaultComparer(comparator, state, equality: !ordered))
        {
            return [];
        }

        return DefaultComponentComparers(element, hashes: !ordered, compares: compare, ordered);
    }

    internal bool UsesStoredComparer(IMethodSymbol method) => !method.IsStatic && IsComparerCollection(method.ContainingType)
        && (s_storedComparerOperators.Contains(method.Name) || IsBulkSetOperation(method)
            || (IsConcurrentDictionary(method.ContainingType) && method.Name is "GetOrAdd" or "AddOrUpdate" or "TryRemove" or "TryUpdate"));

    internal bool IsBulkSetOperation(IMethodSymbol method) => IsSet(method.ContainingType) && s_eagerSetOperators.Contains(method.Name);

    internal bool UsesCollectionSearchDispatch(IMethodSymbol method) => IsReadOnlyCollectionSearch(method)
        || (method.IsStatic && method.Name == nameof(Enumerable.Contains) && method.Parameters.Length == 2
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)));

    internal IMethodSymbol? CollectionSearchImplementation(IOperation receiver, IMethodSymbol operation, QueryState state)
    {
        var value = PersistenceOperations.ArgumentValue(receiver);
        var element = ResolveTypeParameter(operation.IsStatic ? operation.TypeArguments[0] : operation.ContainingType.TypeArguments[0]);
        var contract = operation.Name == nameof(List<>.IndexOf) ? ConstructContract("System.Collections.Generic.IList`1", element) : GenericCollection(element);
        return ExactReceiverType(value, state) is { } type
            ? VirtualImplementation(type, InterfaceMethod(contract, operation.Name)) : null;
    }

    private static IMethodSymbol? InterfaceMethod(INamedTypeSymbol? contract, string member) =>
        contract?.GetMembers(member).OfType<IMethodSymbol>().SingleOrDefault();

    private static IMethodSymbol? InterfaceGetter(INamedTypeSymbol? contract, string property) =>
        contract?.GetMembers(property).OfType<IPropertySymbol>().SingleOrDefault()?.GetMethod;

    private INamedTypeSymbol? ConstructContract(string name, ITypeSymbol argument) => module.Type(name)?.Construct(argument);

    private bool IsList(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.List`1"));

    private bool IsQueue(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.Queue`1"));

    private bool IsStack(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.Stack`1"));

    private bool IsLinkedList(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.LinkedList`1"));

    private bool IsLinkedListNode(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.LinkedListNode`1"));

    internal bool IsSequentialCollection(ITypeSymbol? type) => IsQueue(type) || IsStack(type) || IsLinkedList(type);

    private bool IsImmutableArray(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Immutable.ImmutableArray`1"));

    private bool IsImmutableArrayMaterializer(IMethodSymbol method) =>
        method is { Name: "ToImmutableArray" or "CreateRange", IsStatic: true, TypeArguments.Length: 1, Parameters.Length: 1 }
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Collections.Immutable.ImmutableArray"));

    internal bool IsSet(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.HashSet`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.SortedSet`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.ISet`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IReadOnlySet`1"));

    internal bool IsDictionary(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.Dictionary`2"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.SortedDictionary`2"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IDictionary`2"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IReadOnlyDictionary`2")) || IsConcurrentDictionary(type);

    private bool IsLookup(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.ILookup`2"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.Lookup`2"));

    internal bool IsNonGenericList(ITypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.IList"));

    internal static bool IsAutoProperty(IPropertySymbol property) => property.ContainingType.OriginalDefinition.GetMembers()
        .OfType<IFieldSymbol>().Any(field => field.IsImplicitlyDeclared && PersistenceSymbols.Equal(field.AssociatedSymbol, property.OriginalDefinition));

    internal void StoreMethodGroupValue(InvocationTarget call, QueryState state) =>
        state.Assign(call.Operation, Invocation(call, state), InvocationOrigins(call, state));

    internal IOperation? ReducedMethodReceiver(IMethodReferenceOperation reference, CancellationToken cancellationToken)
    {
        if (!reference.Method.IsExtensionMethod || reference.Syntax is not MemberAccessExpressionSyntax member)
        {
            return null;
        }

        var semantic = module.Compilation.GetSemanticModel(member.SyntaxTree);
        return semantic.GetSymbolInfo(member, cancellationToken).Symbol is IMethodSymbol { ReducedFrom: not null }
            ? semantic.GetOperation(member.Expression, cancellationToken) : null;
    }

    private ImmutableHashSet<IOperation> InvocationOrigins(InvocationTarget call, QueryState state)
    {
        if (CreatedInvocationOrigins(call, state) is { } created)
        {
            return created;
        }

        if (call.Source is { } source && ForwardedInvocationOrigins(call, source, state) is { } forwarded)
        {
            return forwarded;
        }

        if (AliasedSource(call) is { } alias)
        {
            var origins = InputOrigins(alias, state);
            return MaySuppressTaskExceptions(call) ? origins.Add(call.Operation) : origins;
        }

        return [call.Operation];
    }

    private ImmutableHashSet<IOperation>? CreatedInvocationOrigins(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (IsRepeat(method))
        {
            return RepeatOrigins(call, state);
        }

        if (IsChunk(method) || IsBufferedEnumerable(method) || ProducesTupleElements(method) || IsDeferredGrouping(method)
            || (IsDeferredProjection(method) && ExecutesCallbacksLocally(call, state)))
        {
            return [call.Operation];
        }

        if (TracksDictionaryResult(call))
        {
            return state.GetOrigins(call.Operation);
        }

        var dictionaryRead = IsDictionaryRead(method);
        if (dictionaryRead || (IsQueueStackElementOperator(method) && call.Receiver is IMethodReferenceOperation))
        {
            return CollectionReadOrigins(call, state, dictionaryRead);
        }

        if (HasTaskCallbackResult(method))
        {
            return state.GetOrigins(call.Operation).Where(origin => !IsTaskExpression(origin)).ToImmutableHashSet().Add(call.Operation);
        }

        if (IsSupportedAggregate(method))
        {
            var result = state.GetOrigins(call.Operation);
            return IsTaskExpression(call.Operation) ? result.Add(call.Operation) : result;
        }

        return null;
    }

    private ImmutableHashSet<IOperation> RepeatOrigins(InvocationTarget call, QueryState state)
    {
        var origins = RepeatCount(call) is not <= 0 && call.Argument("element") is { } element ? ElementCollectionOrigins(element, state) : [];
        return origins.Add(call.Operation);
    }

    private ImmutableHashSet<IOperation> CollectionReadOrigins(InvocationTarget call, QueryState state, bool dictionaryRead)
    {
        var origin = call.Receiver is IMethodReferenceOperation reference ? (IOperation)reference : call.Operation;
        var origins = ImmutableHashSet.Create(origin);
        return dictionaryRead && call.Argument(DefaultValueParameter) is { } fallback ? origins.Union(Origins(fallback, state)) : origins;
    }

    private ImmutableHashSet<IOperation>? ForwardedInvocationOrigins(InvocationTarget call, IOperation source, QueryState state)
    {
        var method = call.Method;
        if (IsLinkedListNodeResult(method))
        {
            return InputOrigins(source, state);
        }

        if (IsLinq(method.ContainingType) && method.Name is nameof(Enumerable.DefaultIfEmpty) or nameof(Enumerable.FirstOrDefault) or "LastOrDefault" or "SingleOrDefault"
            && call.Argument(DefaultValueParameter) is { } defaultValue
            && (call.Argument(PredicateParameter) is not null || KnownElementCount(source) is not > 0))
        {
            return DefaultResultOrigins(call, source, defaultValue, state);
        }

        if (AdditionalInput(call) is { } other)
        {
            return CombineInputOrigins(call, source, other, state);
        }

        if ((method.Name == nameof(System.Threading.Tasks.Task.FromResult) && IsAwaitable(method.ContainingType)) || HasDeferredSecondarySources(method)
            || IsDeferredCallbackApi(method) || (Selector(call) is not null && !IsCollectionConversion(method)))
        {
            return InputOrigins(source, state).Add(call.Operation);
        }

        if (IsDeferredLinqSequence(method))
        {
            return InputOrigins(source, state);
        }

        return null;
    }

    private ImmutableHashSet<IOperation> DefaultResultOrigins(InvocationTarget call, IOperation source, IArgumentOperation defaultValue, QueryState state) =>
        call.Method.Name == nameof(Enumerable.DefaultIfEmpty) ? InputOrigins(source, state).Union(ElementCollectionOrigins(defaultValue, state))
            : Origins(defaultValue, state).Add(call.Operation);

    private ImmutableHashSet<IOperation> CombineInputOrigins(InvocationTarget call, IOperation source, IOperation other, QueryState state)
    {
        var otherOrigins = call.Method.Name is "Append" or "Prepend" ? ElementCollectionOrigins(other, state) : InputOrigins(other, state);
        var inputs = InputOrigins(source, state).Union(otherOrigins);
        return IsDeferredCallbackApi(call.Method) ? inputs.Add(call.Operation) : inputs;
    }

    internal ImmutableHashSet<IOperation> InputOrigins(IOperation? input, QueryState state) =>
        input is IMethodReferenceOperation reference ? state.GetOrigins(reference) : Origins(input, state);

    internal QueryGuarantees InputEvidence(IOperation? input, QueryState state)
    {
        var evidence = input is IMethodReferenceOperation reference ? state.Get(reference) : Evaluate(input, state);
        return DeferredElementEvidence(evidence, InputOrigins(input, state), state);
    }

    internal QueryGuarantees DeferredElementEvidence(QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state) =>
        !origins.IsEmpty && origins.All(origin => origin is IInvocationOperation call
            && (IsChunk(call.TargetMethod) || IsDeferredGrouping(call.TargetMethod) || IsDeferredProjection(call.TargetMethod)))
            ? (evidence & QueryGuarantees.Sorted) | origins.Aggregate(QueryGuarantees.Mapped, (mapped, origin) => mapped & state.Get(origin))
            : evidence;

    internal IOperation? ReferencedCollection(InvocationTarget call)
    {
        var method = call.Method;
        return method.ReturnsByRef && method.Name is "GetArrayDataReference" or "GetReference"
            && IsMemoryMarshal(method)
            ? call.Source : null;
    }

    private bool TracksDictionaryResult(InvocationTarget call) =>
        ReferencedDictionary(call) is not null || ConcurrentDictionaryFactories(call) is not null;

    internal bool IsConcurrentDictionary(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Concurrent.ConcurrentDictionary`2"));

    internal ITypeSymbol? ConcurrentDictionaryKeyComparerContract(ITypeSymbol type) =>
        ConstructContract(EqualityComparerContract, ResolveTypeParameter(((INamedTypeSymbol)type).TypeArguments[0]));

    internal (IArgumentOperation? Add, IArgumentOperation? Update)? ConcurrentDictionaryFactories(InvocationTarget call)
    {
        var method = call.Method;
        if (method.Name is not ("GetOrAdd" or "AddOrUpdate")
            || !IsConcurrentDictionary(method.ContainingType))
        {
            return null;
        }

        if (method.Name == "AddOrUpdate")
        {
            return (call.Argument("addValueFactory"), call.Argument("updateValueFactory"));
        }

        return call.Argument("valueFactory") is { } add ? (add, null) : null;
    }

    internal IArgumentOperation? ReferencedDictionary(InvocationTarget call) => call.Method is
    {
        ReturnsByRef: true, TypeArguments.Length: 2,
        Name: "GetValueRefOrNullRef" or "GetValueRefOrAddDefault"
    }
        && PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(CollectionsMarshal)) ? call.Argument("dictionary") : null;

    private static QueryGuarantees DefaultEvidence(ITypeSymbol type) =>
        HasUnmappedDefault(type) ? QueryGuarantees.None : QueryGuarantees.Mapped;

    private static ITypeSymbol? DefaultElementType(IMethodSymbol method) =>
        method.TypeArguments.Length == 1
        && (method.Name == nameof(Enumerable.DefaultIfEmpty) || method.Name.IndexOf("OrDefault", StringComparison.Ordinal) >= 0)
            ? method.TypeArguments[0] : null;

    private QueryGuarantees Invocation(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (IsRepeat(method))
        {
            return RepeatCount(call) is <= 0 ? QueryGuarantees.Both : Evaluate(call.Argument("element"), state) & QueryGuarantees.Mapped;
        }

        if (IsChunk(method) || IsTupleIndex(method) || IsImmutableArrayMaterializer(method))
        {
            return InputEvidence(call.Source, state);
        }

        return RepositoryInvocationEvidence(call, state) ?? CollectionInvocationEvidence(call, state)
            ?? CapturedInvocationEvidence(call, state) ?? WrappedResultEvidence(call, state);
    }

    private QueryGuarantees? RepositoryInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var type = method.ContainingType;
        var name = method.Name;
        if (PaginationSource(call) is { } pageQuery)
        {
            var effective = call.UsesBaseReceiver ? basePagination : pagination;
            return Evaluate(pageQuery, state) & effective;
        }

        if (IsRepositoryHelper(method))
        {
            return RepositoryHelperEvidence(method);
        }

        if (name == "ProjectTo" && MatchesMapper(type, method))
        {
            return QueryGuarantees.Mapped;
        }

        if (name == "ApplySorting" && MatchesSorter(type, method))
        {
            return QueryGuarantees.Sorted | InputEvidence(call.Source, state);
        }

        return null;
    }

    private QueryGuarantees RepositoryHelperEvidence(IMethodSymbol method)
    {
        var name = method.Name;
        if (name == "GetByIdAsync" && HasUnmappedDefault(method.TypeArguments[0]))
        {
            return QueryGuarantees.None;
        }

        var result = MatchesMapper(method.TypeArguments[1]) ? QueryGuarantees.Mapped : QueryGuarantees.None;
        if (name == "GetPagedResultAsync")
        {
            var sorting = MatchesSorter(method.TypeArguments[2]) ? QueryGuarantees.Sorted : QueryGuarantees.None;
            return (result | sorting) & pagination;
        }

        return result;
    }

    private QueryGuarantees? CollectionInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (AdditionalInput(call) is { } other)
        {
            return InputEvidence(call.Source, state) & Evaluate(other, state) & QueryGuarantees.Mapped;
        }

        if (IsSetFilter(method) || IsQueueStackElementOperator(method) || IsLinkedListNodeResult(method))
        {
            return InputEvidence(call.Source, state) & QueryGuarantees.Mapped;
        }

        if (IsDictionaryRead(method))
        {
            var fallback = call.Argument(DefaultValueParameter);
            var fallbackEvidence = fallback is not null ? Evaluate(fallback, state) : DefaultEvidence(method.ReturnType);
            return InputEvidence(call.Source, state) & fallbackEvidence & QueryGuarantees.Mapped;
        }

        if (TracksDictionaryResult(call))
        {
            return state.Get(call.Operation);
        }

        if (ReferencedCollection(call) is { } referenced)
        {
            return InputEvidence(referenced, state) & QueryGuarantees.Mapped;
        }

        return null;
    }

    private QueryGuarantees? CapturedInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (Selector(call) is not null || IsDeferredProjection(method) || IsKeyedMaterialization(method) || IsDeferredGrouping(method))
        {
            return state.Get(call.Operation);
        }

        if (method.IsGenericMethod && IsWhenAll(method))
        {
            return InputEvidence(call.Source, state) & QueryGuarantees.Mapped;
        }

        if (HasTaskCallbackResult(method) || IsSupportedAggregate(method))
        {
            return state.Get(call.Operation);
        }

        return IsPassThrough(method) || IsIterationMember(method) ? PropagatedInvocationEvidence(call, state) : null;
    }

    private QueryGuarantees PropagatedInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var name = method.Name;
        var source = InputEvidence(call.Source, state);
        var searchesForElement = name is "Find" or nameof(List<>.FindLast) && IsCollectionSearch(method);
        var readsElement = IsElementOperator(method) && ChunkRetrievalSource(call, state) is null;
        if (searchesForElement || IsArrayElementRead(method) || readsElement
            || s_primaryOrdering.Contains(name) || IsDeduplication(name) || name is "ToHashSet" or "ToHashSetAsync")
        {
            source &= QueryGuarantees.Mapped;
        }

        var fallback = call.Argument(DefaultValueParameter);
        var implicitDefault = searchesForElement ? method.ReturnType : DefaultElementType(method);
        if (fallback is null && HasUnmappedDefault(implicitDefault))
        {
            return source & QueryGuarantees.Sorted;
        }

        return fallback is null ? source : source & Evaluate(fallback, state);
    }

    private QueryGuarantees WrappedResultEvidence(InvocationTarget call, QueryState state)
    {
        var type = call.Method.ContainingType;
        var name = call.Method.Name;
        if (ReadQueries.IsPage(type, module) && name == nameof(Comparer<>.Create))
        {
            return Evaluate(call.Argument("items"), state);
        }

        if (PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.Result)))
        {
            return name switch
            {
                "Success" => InputEvidence(call.Source, state),
                "Failure" => QueryGuarantees.Both,
                _ => QueryGuarantees.None
            };
        }

        if (name == "Empty" && (ReadQueries.IsPage(type, module)
            || type.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(type, module.Type(EnumerableType))))
        {
            return QueryGuarantees.Both;
        }

        return QueryGuarantees.None;
    }

    private IOperation? AliasedSource(InvocationTarget call)
    {
        if (PaginationSource(call) is { } pageQuery)
        {
            return pageQuery;
        }

        var method = call.Method;
        var owner = method.ContainingType;
        if (ReadQueries.IsPage(owner, module) && method.Name == nameof(Comparer<>.Create))
        {
            return call.Argument("items");
        }

        return IsEfQueryOption(method) || IsAsyncSequenceWrapper(method) || IsReadOnlyWrapper(method) || IsStorageView(method)
            || IsAwaiterAccess(method) || IsReinterpretedStorage(method)
            || IsIterationMember(method)
            || (IsCollectionElementOperator(method) && ReturnsGrouping(method.ReturnType))
            || (IsPassThrough(method) && (s_deferredOperators.Contains(method.Name) || IsLinqOrdering(method.Name) || IsDeduplication(method.Name)
                || method.Name is nameof(System.Threading.Tasks.Task.ConfigureAwait) or "AsTask" or nameof(System.Threading.Tasks.Task.FromResult) or "WaitAsync"))
            || (method.Name == "Success" && PersistenceSymbols.IsDefinition(owner, module.Type(PersistenceSymbols.Result)))
            || (method.Name == "ProjectTo" && MatchesMapper(owner, method))
            || (method.Name == "ApplySorting" && MatchesSorter(owner, method))
            ? call.Source : null;
    }

    private bool IsValueTask(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ValueTask`1"));

    private bool ReturnsGrouping(ITypeSymbol type) => IsGrouping(type is INamedTypeSymbol { TypeArguments.Length: 1 } awaited && IsAwaitable(awaited)
        ? awaited.TypeArguments[0] : type);

    private bool IsGrouping(ITypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.IGrouping`2"));

    private bool IsTaskValueTaskWrapper(IObjectCreationOperation creation) =>
        PersistenceSymbols.IsDefinition(creation.Type, module.Type("System.Threading.Tasks.ValueTask"))
        && creation.Arguments.Length == 1
        && PersistenceSymbols.IsDefinition(creation.Arguments[0].Parameter!.Type, module.Type(TaskType));

    private static bool HasUnmappedDefault(ITypeSymbol? type) => type is { IsValueType: true } && !PersistenceSymbols.IsNullable(type);

    private bool IsPassThrough(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var name = method.Name;
        if (IsAwaiterAccess(method))
        {
            return true;
        }

        if (IsAwaitable(type))
        {
            return name is nameof(System.Threading.Tasks.Task.FromResult) or nameof(System.Threading.Tasks.Task.ConfigureAwait) or "AsTask" or "WaitAsync";
        }

        if (IsLinq(type))
        {
            return s_sequenceOperators.Contains(name) || IsElementOperator(method) || IsLinqOrdering(name) || IsDeduplication(name);
        }

        return IsEfQueryOption(method) || IsAsyncSequenceWrapper(method) || IsReadOnlyWrapper(method) || IsStorageView(method)
            || IsCollectionSearch(method) || IsArrayElementRead(method) || IsCollectionCopy(method)
            || ((s_sequenceOperators.Contains(name) || IsElementOperator(method))
                && PersistenceSymbols.IsDefinition(type, module.Type(EfQueryableExtensions)));
    }

    private bool IsCollectionSearch(IMethodSymbol method) => method.Name is "Find" or nameof(List<>.FindLast) or "FindAll"
        && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType));

    private bool IsCollectionElementOperator(IMethodSymbol method) =>
        (IsElementOperator(method) && IsLinq(method.ContainingType))
        || (method.Name is "Find" or nameof(List<>.FindLast) && IsCollectionSearch(method)) || IsArrayElementRead(method)
        || IsQueueStackElementOperator(method) || IsDictionaryRead(method);

    private bool IsQueueStackElementOperator(IMethodSymbol method) => method.Parameters.Length == 0 && method.Name switch
    {
        "Peek" => IsQueue(method.ContainingType) || IsStack(method.ContainingType),
        "Dequeue" => IsQueue(method.ContainingType),
        "Pop" => IsStack(method.ContainingType),
        _ => false
    };

    internal bool CanRepresentElement(ITypeSymbol? type)
    {
        var element = sortModel ?? model;
        return PersistenceSymbols.Equal(type, element)
            || (type is { IsReferenceType: true } && element.IsReferenceType
                && module.Compilation.ClassifyCommonConversion(element, type).IsReference);
    }

    internal bool HasReferenceElements => (sortModel ?? model).IsReferenceType;

    internal bool IsArraySlice(IArrayElementReferenceOperation element) => element.Indices.Length == 1
        && PersistenceSymbols.IsDefinition(element.Indices[0].Type, module.Type("System.Range"));

    internal ImmutableHashSet<IOperation> ElementCollectionOrigins(IOperation element, QueryState state, bool requiresMember = false) =>
        ElementCollectionOrigins(Origins(element, state), state, requiresMember);

    internal ImmutableHashSet<IOperation> ElementCollectionOrigins(IEnumerable<IOperation> origins, QueryState state, bool requiresMember = false)
    {
        var pending = new Queue<(IOperation Origin, bool RequiresMember)>(origins.Select(origin => (origin, requiresMember)));
        var visited = new HashSet<(IOperation Origin, bool RequiresMember)>();
        var collections = ImmutableHashSet.CreateBuilder<IOperation>();
        while (pending.Count > 0)
        {
            var entry = pending.Dequeue();
            if (!visited.Add(entry))
            {
                continue;
            }

            TrackElementOrigin(entry.Origin, entry.RequiresMember, state, pending, collections);
        }

        return collections.ToImmutable();
    }

    private void TrackElementOrigin(IOperation origin, bool requiresMember, QueryState state,
        Queue<(IOperation Origin, bool RequiresMember)> pending, ImmutableHashSet<IOperation>.Builder collections)
    {
        if (origin is IFieldReferenceOperation tupleField && tupleField.Field.ContainingType.IsTupleType && state.HasValue(tupleField))
        {
            if (!requiresMember)
            {
                EnqueueElementOrigins(state.GetOrigins(tupleField), pending);
            }

            return;
        }

        if (origin is IPropertyReferenceOperation key && IsKeyProjection(key.Property))
        {
            if (!requiresMember)
            {
                collections.UnionWith(KeyOrigins(state.GetOrigins(key), state));
            }

            return;
        }

        var owner = origin switch
        {
            IFieldReferenceOperation { Type.IsReferenceType: true } field => field.Instance,
            IPropertyReferenceOperation { Type.IsReferenceType: true, Property.IsIndexer: false } property => property.Instance,
            _ => null
        };
        if (owner is not null)
        {
            EnqueueElementOrigins(Origins(owner, state), pending);
        }
        else if (!requiresMember)
        {
            AddElementSourceCollections(origin, state, collections);
        }
    }

    private static void EnqueueElementOrigins(ImmutableHashSet<IOperation> origins, Queue<(IOperation Origin, bool RequiresMember)> pending)
    {
        foreach (var origin in origins)
        {
            pending.Enqueue((origin, false));
        }
    }

    private void AddElementSourceCollections(IOperation origin, QueryState state, ImmutableHashSet<IOperation>.Builder collections)
    {
        var collection = ElementSource(origin);
        if (collection is null)
        {
            var type = origin is IMethodReferenceOperation reference ? reference.Instance?.Type : PersistenceOperations.ArgumentValue(origin).Type;
            if (!IsCollectionType(type))
            {
                return;
            }

            collection = origin;
        }

        var inputs = InputOrigins(collection, state).SelectMany(input =>
            input is IArgumentOperation argument ? InputOrigins(argument, state) : [input]);
        var sources = CollectionElementSources(inputs, state);
        collections.UnionWith(origin is IInvocationOperation invocation && IsQueryable(invocation.TargetMethod.ContainingType)
            ? sources.Where(source => IsMaterializedCollection(source.Type) || state.HasCopiedElements(source)) : sources);
    }

    internal IOperation? ElementSource(IOperation operation)
    {
        switch (operation.Kind)
        {
            case OperationKind.ArrayElementReference:
                return ((IArrayElementReferenceOperation)operation).ArrayReference;
            case OperationKind.DynamicIndexerAccess:
                return ((IDynamicIndexerAccessOperation)operation).Operation;
            case OperationKind.PropertyReference:
                var property = (IPropertyReferenceOperation)operation;
                return IsCollectionIndexer(property.Property) || IsLinkedListNodeValue(property.Property) ? property.Instance : null;
            case OperationKind.ImplicitIndexerReference:
                var indexer = (IImplicitIndexerReferenceOperation)operation;
                return indexer.IndexerSymbol is IPropertySymbol symbol && IsCollectionIndexer(symbol) ? indexer.Instance : null;
            case OperationKind.Invocation:
                var call = (IInvocationOperation)operation;
                return IsCollectionElementOperator(call.TargetMethod) || IsCollectionLookup(call.TargetMethod) ? new InvocationTarget(call).Source : null;
            default:
                return null;
        }
    }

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
        field is { Name: "Rest", CorrespondingTupleField: null, ContainingType.IsTupleType: true, Type: INamedTypeSymbol { IsTupleType: true } tail }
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

    private bool IsTupleZip(IMethodSymbol method) => method.Name == "Zip" && IsLinq(method.ContainingType)
        && method.Parameters.All(parameter => parameter.Name != ResultSelectorParameter);

    internal bool IsTupleIndex(IMethodSymbol method) => method.IsStatic && method.Name == "Index" && method.Arity == 1 && method.Parameters.Length == 1
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)) || IsAsyncLinq(method.ContainingType));

    internal bool ProducesTupleElements(IMethodSymbol method) => IsTupleZip(method) || IsTupleIndex(method);

    internal bool ProducesTupleElements(IOperation operation, QueryState state) => operation is IInvocationOperation call
        && (ProducesTupleElements(call.TargetMethod) || state.HasValue((operation, 1)));

    internal bool IsChunk(IMethodSymbol method) => method.Name == "Chunk" && IsLinq(method.ContainingType);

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

    internal IEnumerable<IOperation> CollectionElementSources(IEnumerable<IOperation> origins, QueryState state)
    {
        var pending = new Queue<IOperation>(origins);
        var visited = new HashSet<IOperation>();
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            var buffered = GetBufferedInput(origin, state);
            if (!buffered.IsEmpty)
            {
                foreach (var input in buffered)
                {
                    pending.Enqueue(input);
                }
            }
            else if (origin is IPropertyReferenceOperation property && IsKeyProjection(property.Property))
            {
                foreach (var key in KeyOrigins(state.GetOrigins(property), state))
                {
                    yield return key;
                }
            }
            else
            {
                yield return origin;
            }
        }
    }

    internal bool IsKeyProjection(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return (property.Name == "Keys" && IsDictionary(owner)) || (property.Name == "Key"
            && (PersistenceSymbols.IsDefinition(owner, module.Type(KeyValuePairType))
                || PersistenceSymbols.IsDefinition(owner, module.Type("System.Linq.IGrouping`2"))));
    }

    internal void CaptureKeyProjection(IPropertyReferenceOperation property, IOperation owner, QueryState state)
    {
        var origins = InputOrigins(owner, state);
        if (property.Property.Name == "Key")
        {
            origins = [.. origins.SelectMany(origin => origin is IInvocationOperation call && IsCollectionElementOperator(call.TargetMethod)
                && new InvocationTarget(call).Source is { } collection ? InputOrigins(collection, state) : [origin])];
        }

        state.Assign(property, QueryGuarantees.None, origins);
    }

    internal static QueryGuarantees KeyEvidence(IEnumerable<IOperation> collections, QueryState state) =>
        collections.Select(collection => state.Get(new KeyedCollectionKeys(collection))).DefaultIfEmpty(QueryGuarantees.None)
            .Aggregate((left, right) => left & right) & QueryGuarantees.Mapped;

    internal static IEnumerable<IOperation> KeyOrigins(IEnumerable<IOperation> collections, QueryState state) =>
        collections.SelectMany(collection => state.GetOrigins(new KeyedCollectionKeys(collection)));

    internal IArgumentOperation? PairKey(IOperation element)
    {
        if (element is IObjectCreationOperation creation)
        {
            return creation.Constructor is { Parameters.Length: 2 } constructor
                && PersistenceSymbols.IsDefinition(creation.Type, module.Type(KeyValuePairType))
                ? creation.Arguments.FirstOrDefault(argument => PersistenceSymbols.Equal(argument.Parameter, constructor.Parameters[0])) : null;
        }

        return element is IInvocationOperation { TargetMethod: { Name: nameof(Comparer<>.Create), IsStatic: true } } call
            && PersistenceSymbols.IsDefinition(call.TargetMethod.ContainingType, module.Type("System.Collections.Generic.KeyValuePair"))
            ? new InvocationTarget(call).Argument("key") : null;
    }

    internal bool IsCollectionType(ITypeSymbol? type) => type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array } || IsStorageViewType(type)
        || (type is INamedTypeSymbol named && (IsLinqSequence(named) || named.AllInterfaces.Any(IsLinqSequence)));

    private bool IsCollectionCopy(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return method.Name switch
        {
            "GetRange" or "Slice" => IsList(type),
            "FindAll" => IsCollectionSearch(method),
            nameof(Enumerable.ToArray) => IsList(type) || IsStorageViewType(type) || IsQueue(type) || IsStack(type),
            "Clone" => type.SpecialType == SpecialType.System_Array,
            "GetSubArray" => PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.RuntimeHelpers")),
            _ => false
        };
    }

    internal bool IsListSlice(IMethodSymbol method) => method.Name is "GetRange" or "Slice" && IsList(method.ContainingType);

    internal IOperation? CopiedCollectionSource(InvocationTarget call)
    {
        var method = call.Method;
        var owner = method.ContainingType;
        var materializes = s_sequenceMaterializers.Contains(method.Name)
            && (IsLinq(owner) || PersistenceSymbols.IsDefinition(owner, module.Type(EfQueryableExtensions)));
        return materializes || IsCollectionCopy(method) || IsImmutableArrayMaterializer(method)
            || (IsKeyedMaterialization(method) && call.Argument("elementSelector") is null)
            ? call.Source : null;
    }

    internal (IArgumentOperation? Element, IArgumentOperation? Sequence) WrittenElements(InvocationTarget call)
    {
        var method = call.Method;
        if (IsDictionaryInsertion(method))
        {
            return (call.Argument(1), null);
        }

        if (IsQueueStackInsertion(method))
        {
            return (call.Argument(0), null);
        }

        if (IsLinkedListInsertion(method))
        {
            return (call.Argument(method.Parameters.Length - 1), null);
        }

        return WrittenCollectionElements(call, method.ContainingType);
    }

    private (IArgumentOperation? Element, IArgumentOperation? Sequence) WrittenCollectionElements(InvocationTarget call, INamedTypeSymbol owner)
    {
        var method = call.Method;
        if (method.Name == "Add" && method.Parameters.Length == 1 && (IsList(owner) || IsSet(owner) || IsNonGenericList(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type("System.Collections.Generic.ICollection`1"))))
        {
            return (call.Argument(0), null);
        }

        if (method.Name == "Insert" && (IsList(owner) || IsNonGenericList(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type("System.Collections.Generic.IList`1"))))
        {
            return (call.Argument(1), null);
        }

        if (IsListRangeInsertion(method))
        {
            return (null, call.Argument("collection"));
        }

        if (method.Name is "UnionWith" or "SymmetricExceptWith" && IsSet(owner))
        {
            return (null, call.Argument("other"));
        }

        if ((method.Name == "SetValue" && owner.SpecialType == SpecialType.System_Array) || (method.Name == "Fill" && IsWritableSpan(owner)))
        {
            return (call.Argument("value"), null);
        }

        return default;
    }

    internal bool IsQueueStackInsertion(IMethodSymbol method) => method.Parameters.Length == 1 && method.Name switch
    {
        "Enqueue" => IsQueue(method.ContainingType),
        "Push" => IsStack(method.ContainingType),
        _ => false
    };

    internal bool IsLinkedListInsertion(IMethodSymbol method) => !method.IsStatic && IsLinkedList(method.ContainingType)
        && method.Name is "AddFirst" or "AddLast" or "AddBefore" or "AddAfter";

    private bool IsLinkedListNodeResult(IMethodSymbol method) => IsLinkedList(method.ContainingType) && IsLinkedListNode(method.ReturnType);

    internal IArgumentOperation? WrittenDictionaryKey(InvocationTarget call) => IsDictionaryInsertion(call.Method) ? call.Argument(0) : null;

    private bool IsDictionaryInsertion(IMethodSymbol method) =>
        method.Name is "Add" or "TryAdd" && method.Parameters.Length == 2 && IsDictionary(method.ContainingType);

    internal bool IsMaterializedCollection(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } named && IsAwaitable(named))
        {
            type = named.TypeArguments[0];
        }

        return type is IArrayTypeSymbol || PersistenceSymbols.IsSpecialType(type, SpecialType.System_Array) || IsList(type) || IsImmutableArray(type)
            || IsSet(type) || IsDictionary(type) || IsLookup(type) || IsSequentialCollection(type)
            || IsReadOnlyCollection(type) || IsStorageViewType(type);
    }

    private static bool IsArrayElementRead(IMethodSymbol method) =>
        method is { Name: "GetValue", ContainingType.SpecialType: SpecialType.System_Array };

    private const string EfQueryableExtensions = "Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions";

    private bool IsAwaitable(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(TaskType))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ValueTask"))
        || PersistenceSymbols.IsDefinition(type, module.Type(GenericTaskType))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ValueTask`1"));

    internal IEnumerable<IOperation> AwaitableOrigins(IOperation operation, QueryState state) =>
        InputOrigins(operation, state).Where(IsTaskExpression);

    internal bool IsTaskExpression(IOperation? operation) => operation?.Type is INamedTypeSymbol type && IsAwaitable(type);

    internal bool IsWhenAll(IMethodSymbol method) => method.IsStatic && method.Name == "WhenAll"
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(TaskType));

    internal bool IsWaitAll(IMethodSymbol method) => method.IsStatic && method.Name == "WaitAll" && method.ReturnsVoid
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(TaskType));

    internal bool IsTaskContinuation(IMethodSymbol method) => !method.IsStatic && method.Name == "ContinueWith"
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(TaskType))
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(GenericTaskType)));

    internal bool IsTaskFactoryStart(IMethodSymbol method) => !method.IsStatic && method.Name == "StartNew"
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Threading.Tasks.TaskFactory"))
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Threading.Tasks.TaskFactory`1")));

    internal bool RunsCallbackAsTask(IMethodSymbol method) =>
        (method is { Name: "Run", IsStatic: true }
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(TaskType)))
        || IsTaskContinuation(method) || IsTaskFactoryStart(method);

    internal bool HasTaskCallbackResult(IMethodSymbol method) => RunsCallbackAsTask(method)
        && PersistenceSymbols.IsDefinition(method.ReturnType, module.Type(GenericTaskType));

    internal bool IsTaskResult(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return property.Name == "Result" && (PersistenceSymbols.IsDefinition(owner, module.Type(GenericTaskType))
            || PersistenceSymbols.IsDefinition(owner, module.Type("System.Threading.Tasks.ValueTask`1")));
    }

    internal IOperation? TaskCompletionSource(InvocationTarget call)
    {
        var method = call.Method;
        return ((method.Name == "GetResult" && IsTaskAwaiter(method.ContainingType))
            || (method is { Name: "Wait", ReturnsVoid: true }
                && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(TaskType))))
            ? call.Receiver : null;
    }

    internal bool IsAwaiterAccess(IMethodSymbol method) =>
        (method.Name == "GetAwaiter" && (IsAwaitable(method.ContainingType) || IsConfiguredAwaitable(method.ContainingType)))
        || (method.Name == "GetResult" && IsTaskAwaiter(method.ContainingType));

    internal AwaitExpressionInfo? CustomAwait(IAwaitOperation operation)
    {
        if (operation.Syntax is not AwaitExpressionSyntax syntax)
        {
            return null;
        }

        var binding = module.Compilation.GetSemanticModel(syntax.SyntaxTree).GetAwaitExpressionInfo(syntax);
        return binding.GetAwaiterMethod is { } method && !IsAwaiterAccess(method) ? binding : null;
    }

    internal IMethodSymbol? AwaitContinuation(ITypeSymbol awaiter)
    {
        if (awaiter is not INamedTypeSymbol named)
        {
            return null;
        }

        var critical = module.Type("System.Runtime.CompilerServices.ICriticalNotifyCompletion");
        var unsafeRegistration = named.AllInterfaces.Any(contract => PersistenceSymbols.IsDefinition(contract, critical));
        var notification = unsafeRegistration ? critical : module.Type("System.Runtime.CompilerServices.INotifyCompletion");
        var member = InterfaceMethod(notification, unsafeRegistration ? "UnsafeOnCompleted" : "OnCompleted");
        return VirtualImplementation(named, member);
    }

    private bool IsTaskAwaiter(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.TaskAwaiter"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.TaskAwaiter`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ValueTaskAwaiter"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ValueTaskAwaiter`1"))
        || (type.Name is "ConfiguredTaskAwaiter" or "ConfiguredValueTaskAwaiter" && IsConfiguredAwaitable(type.ContainingType));

    private bool IsConfiguredAwaitable(INamedTypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ConfiguredTaskAwaitable"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1"));

    internal bool IsAwaited(IInvocationOperation call)
    {
        IOperation current = call;
        while (current.Parent is { } parent)
        {
            switch (parent)
            {
                case IAwaitOperation:
                    return true;
                case IConversionOperation { OperatorMethod: null }:
                    current = parent;
                    break;
                case IInvocationOperation wrapper when IsAwaitable(wrapper.TargetMethod.ContainingType)
                    && wrapper.TargetMethod.Name is nameof(System.Threading.Tasks.Task.ConfigureAwait) or "AsTask":
                    if (MaySuppressTaskExceptions(new InvocationTarget(wrapper)))
                    {
                        return false;
                    }

                    current = parent;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    internal bool MaySuppressTaskExceptions(IOperation operation, QueryState state) => Origins(operation, state)
        .OfType<IInvocationOperation>().Any(call => MaySuppressTaskExceptions(new InvocationTarget(call)));

    private bool MaySuppressTaskExceptions(InvocationTarget call)
    {
        if (call.Method.Name != nameof(System.Threading.Tasks.Task.ConfigureAwait) || !PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(TaskType)))
        {
            return false;
        }

        return call.Argument("options") is { Parameter.Type: INamedTypeSymbol type } argument
            && PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ConfigureAwaitOptions"))
            && (PersistenceOperations.ConstantValue(argument.Value) is not int flags || (flags & SuppressTaskExceptionsFlag) != 0);
    }

    private bool IsLinq(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(EnumerableType))
        || IsQueryable(type) || IsAsyncLinq(type);

    private bool IsQueryable(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.Queryable"));

    private bool IsAsyncLinq(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.AsyncEnumerable"));

    private bool IsRepeat(IMethodSymbol method) => method.IsStatic && method.Name == "Repeat" && method.Parameters.Length == 2
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)) || IsAsyncLinq(method.ContainingType));

    private static int? RepeatCount(InvocationTarget call) => PersistenceOperations.IntConstant(call.Argument("count")!.Value);

    private bool IsEfAsyncAction(IMethodSymbol method) => method.Name == "ForEachAsync"
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions));

    internal bool IsAsyncSequenceTerminal(IMethodSymbol method) =>
        (IsAsyncLinq(method.ContainingType) || IsEfAsyncAction(method) || IsKeyedMaterialization(method))
        && method.ReturnType is INamedTypeSymbol result && IsAwaitable(result);

    internal IArgumentOperation? Selector(InvocationTarget call) => call.Method.Name switch
    {
        "Select" when IsLinq(call.Method.ContainingType) => call.Argument(SelectorParameter),
        nameof(Array.ConvertAll) when IsCollectionConversion(call.Method) => call.Argument("converter"),
        _ => null
    };

    internal bool IsCollectionConversion(IMethodSymbol method) => method.Name == nameof(Array.ConvertAll)
        && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType));

    internal bool IsKeyedMaterialization(IMethodSymbol method) => method.Name switch
    {
        "ToDictionary" or "ToLookup" => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)),
        "ToDictionaryAsync" => IsAsyncLinq(method.ContainingType)
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions)),
        "ToLookupAsync" => IsAsyncLinq(method.ContainingType),
        _ => false
    };

    internal bool IsDeferredGrouping(IMethodSymbol method) => method.Name == "GroupBy"
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)) || IsAsyncLinq(method.ContainingType));

    internal ITypeSymbol? KeyedEqualityType(InvocationTarget call)
    {
        var method = call.Method;
        if (!(IsKeyedMaterialization(method) || IsDeferredGrouping(method) || IsKeyedSetOperator(method)) || method.TypeArguments.Length < 2)
        {
            return null;
        }

        var keyIndex = call.Argument("keySelector") is null ? 0 : 1;
        return method.TypeArguments[keyIndex];
    }

    internal bool IsKeyedSetOperator(IMethodSymbol method) => IsLinq(method.ContainingType)
        && method.Name is "DistinctBy" or "UnionBy" or IntersectByMethod or ExceptByMethod;

    internal IArgumentOperation? KeyedSetSecondaryKeys(InvocationTarget call) => IsKeyedSetOperator(call.Method)
        && call.Method.Name is IntersectByMethod or ExceptByMethod ? call.SecondInput : null;

    internal bool IsDeferredProjection(IMethodSymbol method) => IsLinq(method.ContainingType)
        && (method.Name is "Select" or "SelectMany" || (method.Name is "Zip" or "Join" or "GroupJoin"
            && method.Parameters.Any(parameter => parameter.Name == ResultSelectorParameter)));

    internal bool IsFlatteningProjection(IMethodSymbol method) => method.Name == "SelectMany" && IsLinq(method.ContainingType);

    private static bool IsLinqOrdering(string name) => s_primaryOrdering.Contains(name) || name is "ThenBy" or "ThenByDescending";

    private static bool IsOrderingExtremum(string name) => s_orderingExtrema.Contains(name);

    internal IArgumentOperation? OrderingSelector(InvocationTarget call) => IsLinq(call.Method.ContainingType)
        && (IsLinqOrdering(call.Method.Name) || IsOrderingExtremum(call.Method.Name)) ? call.Argument("keySelector") : null;

    private static bool IsDeduplication(string name) => name is "Distinct" or "DistinctBy";

    private static bool IsElementOperator(IMethodSymbol method) => s_elementOperators.Contains(method.Name)
        || (method.Name is "Min" or "MinAsync" or "Max" or "MaxAsync"
            && method.Parameters.All(parameter => parameter.Name != SelectorParameter && parameter.Type.TypeKind != TypeKind.Delegate));

    private bool IsEfQueryOption(IMethodSymbol method)
    {
        return (s_efQueryOptions.Contains(method.Name)
                && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions)))
            || (method.Name is "AsSplitQuery" or "AsSingleQuery"
                && PersistenceSymbols.IsDefinition(method.ContainingType,
                    module.Type("Microsoft.EntityFrameworkCore.RelationalQueryableExtensions")));
    }

    internal IEnumerable<IOperation> EnumerationSources(InvocationTarget call)
    {
        var owner = call.Method.ContainingType;
        var name = call.Method.Name;
        if (name is nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod && (IsLinq(owner) || IsMemoryExtension(call.Method)))
        {
            if (call.Source is { } first)
            {
                yield return first;
            }

            if (call.SecondInput is { } second)
            {
                yield return second;
            }

            yield break;
        }

        if (SingleEnumerationSource(call) is { } source)
        {
            yield return source;
        }
    }

    private IOperation? SingleEnumerationSource(InvocationTarget call)
    {
        var method = call.Method;
        var owner = method.ContainingType;
        var name = method.Name;
        if (name is nameof(System.Collections.IEnumerator.MoveNext) or MoveNextAsyncMethod && IsEnumerator(owner))
        {
            return call.Receiver;
        }

        if (IsListRangeInsertion(method))
        {
            return call.Argument("collection");
        }

        if (name == nameof(System.Threading.Tasks.Parallel.ForEach) && IsSynchronousParallel(method))
        {
            return call.Argument("source");
        }

        if (name is "WhenAll" or "WhenAny" or "WaitAll" && PersistenceSymbols.IsDefinition(owner, module.Type(TaskType))
            && method.Parameters[0].Type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
        {
            return call.Argument(0);
        }

        if (IsBulkSetOperation(method))
        {
            return call.Argument("other");
        }

        return EnumeratesPrimaryInput(method) ? call.Source : null;
    }

    private bool EnumeratesPrimaryInput(IMethodSymbol method) => IsAsyncSequenceTerminal(method) || IsImmutableArrayMaterializer(method)
        || ((s_eagerSequenceOperators.Contains(method.Name) || s_elementOperators.Contains(method.Name))
            && (IsLinq(method.ContainingType) || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions))));

    internal IMethodSymbol? EnumerationImplementation(INamedTypeSymbol type, ITypeSymbol? inputType)
    {
        var generic = module.Type("System.Collections.Generic.IEnumerable`1");
        var nongeneric = module.Type("System.Collections.IEnumerable");
        var asyncSequence = module.Type("System.Collections.Generic.IAsyncEnumerable`1");
        var interfaces = type.AllInterfaces;
        var contract = inputType as INamedTypeSymbol;
        var view = contract is null ? [] : contract.AllInterfaces.Insert(0, contract);
        var selected = view.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, generic) || PersistenceSymbols.IsDefinition(item, asyncSequence));
        if (selected is null && PersistenceSymbols.IsDefinition(contract, nongeneric))
        {
            selected = contract;
        }

        selected ??= interfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, generic))
            ?? interfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, nongeneric) || PersistenceSymbols.IsDefinition(item, asyncSequence));
        var name = PersistenceSymbols.IsDefinition(selected, asyncSequence) ? "GetAsyncEnumerator" : "GetEnumerator";
        return VirtualImplementation(type, InterfaceMethod(selected, name));
    }

    internal bool UsesCollectionFastPath(IMethodSymbol method) => IsEnumerableToDictionary(method)
        || (method is { IsStatic: true, TypeArguments.Length: 1 }
            && ((method.Name is nameof(Enumerable.Count) or "Any" or nameof(Enumerable.ToArray) or "ToList" && method.Parameters.Length == 1)
                || method.Name == "TryGetNonEnumeratedCount" || UsesListElementFastPath(method))
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)));

    internal bool IsEnumerableToDictionary(IMethodSymbol method) => method.IsStatic && method.Name == "ToDictionary" && method.Arity is 2 or 3
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType));

    internal bool DictionarySkipsEmptySource(IMethodSymbol method) => IsEnumerableToDictionary(method) && !CopiesDictionaryPairs(method);

    private bool CopiesDictionaryPairs(IMethodSymbol method) => method.Parameters.All(parameter => parameter.Name != "keySelector")
        && PersistenceSymbols.IsDefinition(DictionarySourceElement(method), module.Type(KeyValuePairType));

    private static ITypeSymbol DictionarySourceElement(IMethodSymbol method)
    {
        var source = (INamedTypeSymbol)method.Parameters[0].Type;
        var enumerable = source.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ? source
            : source.AllInterfaces.Single(contract => contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
        return enumerable.TypeArguments[0];
    }

    internal bool IsListRangeInsertion(IMethodSymbol method) => !method.IsStatic && method.Name is "AddRange" or "InsertRange"
        && IsList(method.ContainingType);

    internal static bool UsesListElementFastPath(IMethodSymbol method) => method.Name is "ElementAt" or "ElementAtOrDefault" or "Last" or "LastOrDefault"
        || ((method.Name is nameof(Enumerable.First) or nameof(Enumerable.FirstOrDefault) or "Single" or "SingleOrDefault") && method.Parameters.All(parameter => parameter.Name != PredicateParameter));

    internal bool IsSystemIndex(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Index"));

    internal bool UsesSequenceEqualFastPath(IMethodSymbol method) => method.IsStatic && method.Name == nameof(Enumerable.SequenceEqual) && method.Arity == 1
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType));

    internal bool IsBufferedEnumerable(IMethodSymbol method) => method.IsStatic && IsLinqOrdering(method.Name)
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType));

    internal void RememberBufferedInput(InvocationTarget call, QueryState state)
    {
        if (IsBufferedEnumerable(call.Method) && call.Source is { } source)
        {
            state.Assign(new BufferedInput(call.Operation), QueryGuarantees.None, InputOrigins(source, state));
        }
    }

    internal static bool HasBufferedInput(IOperation origin, QueryState state) => state.HasValue(new BufferedInput(origin));

    internal static ImmutableHashSet<IOperation> GetBufferedInput(IOperation origin, QueryState state) => state.GetOrigins(new BufferedInput(origin));

    internal (IMethodSymbol? Count, IMethodSymbol? Access) CollectionFastPath(IOperation receiver, IMethodSymbol operation, QueryState state,
        bool buffersSource = false)
    {
        var value = PersistenceOperations.ArgumentValue(receiver);
        if (ExactReceiverType(value, state) is not { } type)
        {
            return default;
        }

        var receiverTypeArgument = operation.MethodKind == MethodKind.Constructor || IsListRangeInsertion(operation);
        var dictionaryMaterializer = IsEnumerableToDictionary(operation);
        var element = FastPathElementType(operation, receiverTypeArgument, dictionaryMaterializer);
        var generic = GenericCollection(element);
        var count = Getter(generic);
        if (CountsBeforeConstructorEnumeration(operation) || (dictionaryMaterializer && CopiesDictionaryPairs(operation)))
        {
            return (count, null);
        }

        var sequenceEqual = UsesSequenceEqualFastPath(operation);
        if (UsesListElementFastPath(operation) || sequenceEqual)
        {
            var list = ConstructContract("System.Collections.Generic.IList`1", ResolveBoundType(element));
            var access = VirtualImplementation(type, InterfaceGetter(list, WellKnownMemberNames.Indexer));
            return access is not null || sequenceEqual ? (count, access) : default;
        }

        if (receiverTypeArgument || buffersSource || operation.Name is nameof(Enumerable.ToArray) or "ToList")
        {
            var copy = InterfaceMethod(generic, "CopyTo");
            return (count, count is not null ? VirtualImplementation(type, copy) : null);
        }

        return (count ?? Getter(module.Type("System.Collections.ICollection")), null);

        IMethodSymbol? Getter(INamedTypeSymbol? contract) => VirtualImplementation(type, InterfaceGetter(contract, nameof(Enumerable.Count)));
    }

    private ITypeSymbol FastPathElementType(IMethodSymbol operation, bool receiverTypeArgument, bool dictionaryMaterializer)
    {
        if (dictionaryMaterializer || (operation.MethodKind == MethodKind.Constructor && IsHashDictionary(operation.ContainingType)))
        {
            return DictionarySourceElement(operation);
        }

        var typeArguments = receiverTypeArgument ? operation.ContainingType.TypeArguments : operation.TypeArguments;
        return typeArguments[0];
    }

    private INamedTypeSymbol? GenericCollection(ITypeSymbol element) =>
        ConstructContract("System.Collections.Generic.ICollection`1", ResolveBoundType(element));

    internal IMethodSymbol? EnumeratorAdvance(INamedTypeSymbol type)
    {
        var asyncEnumerator = module.Type("System.Collections.Generic.IAsyncEnumerator`1");
        var contract = type.AllInterfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, asyncEnumerator));
        var name = contract is null ? nameof(System.Collections.IEnumerator.MoveNext) : MoveNextAsyncMethod;
        contract ??= module.Type("System.Collections.IEnumerator");
        return VirtualImplementation(type, InterfaceMethod(contract, name));
    }

    internal IMethodSymbol? EnumeratorDisposal(INamedTypeSymbol type, IMethodSymbol advance)
    {
        var usesAsyncDisposal = IsValueTask(advance.ReturnType);
        var contract = module.Type(usesAsyncDisposal ? "System.IAsyncDisposable" : "System.IDisposable");
        var name = usesAsyncDisposal ? "DisposeAsync" : "Dispose";
        return VirtualImplementation(type, InterfaceMethod(contract, name));
    }

    internal static IMethodSymbol? EnumeratorCurrent(INamedTypeSymbol type, INamedTypeSymbol? contract)
    {
        return VirtualImplementation(type, InterfaceGetter(contract, "Current"));
    }

    internal static bool ReadsEnumeratedElements(InvocationTarget call) =>
        call.Method.Name is not (nameof(System.Collections.IEnumerator.MoveNext) or MoveNextAsyncMethod)
        && (!s_predicateElementReaders.Contains(call.Method.Name) || call.Argument(PredicateParameter) is not null);

    internal static bool AdvancesAtMostOnce(InvocationTarget call) => call.Argument(PredicateParameter) is null
        && s_singleAdvanceOperators.Contains(call.Method.Name);

    internal bool DeferredReadsEnumeratedElements(IMethodSymbol method) => IsLinq(method.ContainingType)
        && s_deferredElementReaders.Contains(method.Name);

    internal IEventSymbol? GetFieldLikeEvent(IEventSymbol symbol) => symbol.DeclaringSyntaxReferences.Any(reference =>
        module.Compilation.ContainsSyntaxTree(reference.SyntaxTree) && module.Options.IsAuthorSource(reference.SyntaxTree)
        && reference.GetSyntax() is VariableDeclaratorSyntax { Parent.Parent: EventFieldDeclarationSyntax }) ? symbol : null;

    private static int? SingleIterationCount(long first, long last) => first + 1 == last ? 1 : null;

    internal int? EagerCallbackCount(InvocationTarget call)
    {
        if (call.Method.Name == "For" && IsSynchronousParallel(call.Method)
            && Bound(call.Argument("fromInclusive")!.Value) is { } first && Bound(call.Argument("toExclusive")!.Value) is { } last)
        {
            return first >= last ? 0 : SingleIterationCount(first, last);
        }

        if (call.Method.Name is not (nameof(System.Threading.Tasks.Parallel.ForEach) or "RemoveWhere" or nameof(Array.ConvertAll)) && !IsAggregate(call.Method))
        {
            return null;
        }

        var count = KnownElementCount(call.Source);
        return count is { } length && IsAggregate(call.Method) && call.Argument("seed") is null
            ? Math.Max(0, length - 1) : count;

        static long? Bound(IOperation operation) => PersistenceOperations.ConstantValue(operation) switch
        {
            int value => value,
            long value => value,
            _ => null
        };
    }

    internal int? KnownElementCount(IOperation? source)
    {
        source = UnwrapStorageConversions(source);
        switch (source?.Kind)
        {
            case OperationKind.ArrayCreation:
                var sizes = ((IArrayCreationOperation)source).DimensionSizes;
                return sizes.Length == 1 ? PersistenceOperations.IntConstant(sizes[0]) : null;
            case OperationKind.PropertyReference:
                var property = ((IPropertyReferenceOperation)source).Property;
                return property.Name == "Empty" && IsSpan(property.ContainingType) ? 0 : null;
            case OperationKind.DefaultValue:
                return IsSpan(source.Type) ? 0 : null;
            case OperationKind.Invocation:
                return KnownInvocationElementCount(new InvocationTarget((IInvocationOperation)source));
            case OperationKind.ObjectCreation:
                var creation = (IObjectCreationOperation)source;
                if (creation.Syntax is BaseObjectCreationExpressionSyntax list
                    && creation.Arguments.All(argument => argument.Parameter?.Type.SpecialType == SpecialType.System_Int32))
                {
                    return CollectionInitializerCount(creation.Type, list.Initializer);
                }

                break;
            case OperationKind.FlowCaptureReference:
                if (source.Syntax is BaseObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 } } captured)
                {
                    return CollectionInitializerCount(source.Type, captured.Initializer);
                }

                break;
        }

        return null;
    }

    private int? CollectionInitializerCount(ITypeSymbol? type, InitializerExpressionSyntax? initializer)
    {
        var count = initializer?.Expressions.Count ?? 0;
        return IsList(type) || (count <= 1 && IsSet(type)) ? count : null;
    }

    private int? KnownInvocationElementCount(InvocationTarget call)
    {
        var method = call.Method;
        var type = method.ContainingType;
        if (method.Name == "Empty" && (type.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(type, module.Type(EnumerableType))))
        {
            return 0;
        }

        if (IsRepeat(method))
        {
            return RepeatCount(call);
        }

        if (method.Name is "AsEnumerable" or "AsQueryable" or "ToAsyncEnumerable" && IsLinq(type))
        {
            return KnownElementCount(call.Source);
        }

        if (method.Name != AsSpanMethod || !IsMemoryExtension(method))
        {
            return null;
        }

        return method.Parameters.Length == 1 ? KnownElementCount(call.Source) : PersistenceOperations.IntConstant(call.Argument("length")?.Value);
    }

    private static bool IsAggregate(IMethodSymbol method) => method.Name is "Aggregate" or "AggregateAsync";

    internal bool IsSupportedAggregate(IMethodSymbol method) => IsAggregate(method)
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EnumerableType)) || IsAsyncLinq(method.ContainingType));

    internal void StoreAggregateSeed(InvocationTarget call, QueryState state)
    {
        if (call.Argument("seed") is { } seed)
        {
            state.Assign(call.Operation, Evaluate(seed, state), Origins(seed, state));
        }
        else if (call.Source is { } source)
        {
            state.Assign(call.Operation, InputEvidence(source, state) & QueryGuarantees.Mapped, [source]);
        }
    }

    internal bool IsEagerCallbackApi(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var name = method.Name;
        if (PersistenceSymbols.IsDefinition(type, module.Type(EnumerableType)) || IsQueryable(type))
        {
            return s_eagerSequenceOperators.Contains(name) || s_elementOperators.Contains(name)
                || (!IsDeferredLinqSequence(method) && (UsesDefaultEquality(name, method) || method.Parameters.Any(IsEqualityComparer)));
        }

        return IsSynchronousParallel(method) || IsCollectionCallbackApi(method);
    }

    internal bool IsSynchronousParallel(IMethodSymbol method) => method.Name is "Invoke" or "For" or nameof(System.Threading.Tasks.Parallel.ForEach)
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Threading.Tasks.Parallel"));

    private bool IsCollectionCallbackApi(IMethodSymbol method) =>
        (s_collectionCallbackOperators.Contains(method.Name)
            && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType)))
        || (method.Name == "RemoveWhere" && IsSet(method.ContainingType))
        || CollectionEqualitySearchType(method) is not null
        || IsSpanComparison(method) || (method.Name is "Sort" or nameof(Array.BinarySearch) or nameof(Enumerable.Contains) && IsMemoryExtension(method));

    internal ImmutableArray<CallbackArgument> CallbackArguments(InvocationTarget call, IArgumentOperation argument, QueryState state)
    {
        var callbackParameter = call.Parameter(argument)?.OriginalDefinition;
        if (callbackParameter is null || CallbackSignature(callbackParameter.Type) is not { } signature)
        {
            return [];
        }

        var continuation = IsTaskContinuation(call.Method);
        if (continuation || IsTaskFactoryStart(call.Method))
        {
            return TaskCallbackArguments(call, signature, state, continuation);
        }

        if (callbackParameter.Name == ResultSelectorParameter && IsSupportedAggregate(call.Method))
        {
            return [new CallbackArgument(state.Get(call.Operation), state.GetOrigins(call.Operation))];
        }

        if (callbackParameter.Name == ResultSelectorParameter && (IsFlatteningProjection(call.Method) || IsDeferredGrouping(call.Method)))
        {
            return ResultSelectorArguments(call, argument, state);
        }

        return CollectionCallbackArguments(call, callbackParameter, signature, state);
    }

    private ImmutableArray<CallbackArgument> TaskCallbackArguments(InvocationTarget call, IMethodSymbol signature, QueryState state, bool continuation) =>
        [.. signature.Parameters.Select(parameter =>
        {
            var input = continuation && parameter.Ordinal == 0 ? call.Receiver : call.Argument("state");
            return new CallbackArgument(InputEvidence(input, state), InputOrigins(input, state));
        })];

    private ImmutableArray<CallbackArgument> CollectionCallbackArguments(InvocationTarget call, IParameterSymbol callbackParameter,
        IMethodSymbol signature, QueryState state)
    {
        if (IsCollectionCallbackApi(call.Method) || IsEfAsyncAction(call.Method))
        {
            var element = ElementArgument(call.Source, state);
            return [.. signature.Parameters.Select(_ => element)];
        }

        if (call.Method.Name == nameof(System.Threading.Tasks.Parallel.ForEach) && IsSynchronousParallel(call.Method)
            && callbackParameter.Name == "body" && call.Argument("source") is { } parallelSource)
        {
            var element = ElementArgument(parallelSource, state);
            return [.. signature.Parameters.Select(parameter => parameter.Ordinal == 0 ? element : new CallbackArgument(QueryGuarantees.None, []))];
        }

        return SequenceCallbackArguments(call, callbackParameter, signature, state);
    }

    private ImmutableArray<CallbackArgument> ResultSelectorArguments(InvocationTarget call, IArgumentOperation argument, QueryState state)
    {
        var selection = (call.Operation, argument);
        var inner = new CallbackArgument(state.Get(selection) & QueryGuarantees.Mapped, state.GetOrigins(selection));
        if (IsDeferredGrouping(call.Method))
        {
            var keys = new KeyedCollectionKeys(call.Operation);
            return [new CallbackArgument(state.Get(keys) & QueryGuarantees.Mapped, state.GetOrigins(keys)), inner];
        }

        return [ElementArgument(call.Source, state), inner];
    }

    private ImmutableArray<CallbackArgument> SequenceCallbackArguments(InvocationTarget call, IParameterSymbol callbackParameter,
        IMethodSymbol signature, QueryState state)
    {
        var method = call.Method.OriginalDefinition;
        if (!IsLinq(method.ContainingType) && !IsKeyedMaterialization(method))
        {
            return [];
        }

        var inputs = call.Operation.Arguments.Select(argument => (call.Parameter(argument)!.OriginalDefinition.Type, Source: (IOperation)argument));
        if (call.Receiver is { } receiver)
        {
            inputs = inputs.Prepend((method.Parameters[0].Type, receiver));
        }

        var sequences = inputs.Where(input => IsLinqSequence(input.Type))
            .Select(input => (Type: (INamedTypeSymbol)input.Type, input.Source))
            .ToArray();
        var aggregates = IsAggregate(method) && callbackParameter.Name == "func";
        return [.. signature.Parameters.Select(parameter => BindSequenceCallbackArgument(parameter, call, state, sequences, aggregates))];
    }

    private CallbackArgument BindSequenceCallbackArgument(IParameterSymbol parameter, InvocationTarget call, QueryState state,
        (INamedTypeSymbol Type, IOperation Source)[] sequences, bool aggregates)
    {
        var isAccumulator = parameter.Ordinal == 0 && aggregates;
        if (isAccumulator && call.Argument("seed") is { } seed)
        {
            return new CallbackArgument(QueryGuarantees.None, Origins(seed, state), Evaluate(seed, state));
        }

        var matches = sequences.Where(input => PersistenceSymbols.Equal(input.Type.TypeArguments[0], parameter.Type)
            || PersistenceSymbols.Equal(input.Type, parameter.Type)).ToArray();
        var evidence = matches.Select(input => InputEvidence(input.Source, state) & QueryGuarantees.Mapped)
            .DefaultIfEmpty(QueryGuarantees.None).Aggregate((left, right) => left & right);
        var origins = matches.SelectMany(input => PersistenceSymbols.Equal(input.Type, parameter.Type)
            ? InputOrigins(input.Source, state) : [input.Source]).ToImmutableHashSet();
        return isAccumulator ? new CallbackArgument(QueryGuarantees.None, origins, evidence) : new CallbackArgument(evidence, origins);
    }

    internal CallbackArgument ElementArgument(IOperation? source, QueryState state) =>
        new(InputEvidence(source, state) & QueryGuarantees.Mapped, source is null ? [] : [source]);

    internal bool IsCallbackParameter(IParameterSymbol? parameter) => CallbackSignature(parameter?.Type) is not null;

    private bool IsOrderingComparer(IParameterSymbol? parameter) => parameter is { Name: "comparer" }
        && (PersistenceSymbols.IsDefinition(parameter.Type, module.Type(ComparerContract))
            || PersistenceSymbols.IsDefinition(parameter.Type, module.Type("System.Collections.IComparer")));

    internal bool IsEqualityComparer(IParameterSymbol? parameter) => parameter is not null
        && PersistenceSymbols.IsDefinition(parameter.Type, module.Type(EqualityComparerContract));

    internal bool UsesComparer(InvocationTarget call, IParameterSymbol? parameter)
    {
        if (call.Method.Name == nameof(Array.BinarySearch) && IsCollectionCallbackApi(call.Method))
        {
            return UsesBinarySearchComparer(call, parameter);
        }

        return IsOrderingComparer(parameter) ? UsesOrderingComparer(call) : UsesEqualityComparer(call, parameter);
    }

    private bool UsesBinarySearchComparer(InvocationTarget call, IParameterSymbol? parameter) =>
        (IsOrderingComparer(parameter) || (parameter?.Name == "comparer" && IsMemoryExtension(call.Method))) && BinarySearchCanCompare(call);

    private bool UsesOrderingComparer(InvocationTarget call)
    {
        var name = call.Method.Name;
        var linq = IsLinq(call.Method.ContainingType);
        var ordered = (linq && (IsLinqOrdering(name) || IsOrderingExtremum(name))) || (name == "Sort" && IsCollectionCallbackApi(call.Method));
        return (name == SequenceCompareToMethod && IsSpanComparison(call.Method))
            || (ordered && KnownElementCount(call.Source) is not < 2);
    }

    private bool UsesEqualityComparer(InvocationTarget call, IParameterSymbol? parameter)
    {
        var linq = IsLinq(call.Method.ContainingType);
        var comparesSpans = IsSpanComparison(call.Method) || IsSpanSearch(call.Method)
            || (call.Method.Name == nameof(Enumerable.Contains) && IsMemoryExtension(call.Method));
        return (linq || comparesSpans || IsKeyedMaterialization(call.Method)) && IsEqualityComparer(parameter)
            && (KnownElementCount(call.Source) is not 0 || HasDeferredSecondarySources(call.Method));
    }

    private bool UsesDefaultEquality(string name, IMethodSymbol method) => (IsSpanComparison(method) && name != SequenceCompareToMethod)
        || (method.TypeArguments.Length == 1 && (IsLinq(method.ContainingType) || IsMemoryExtension(method))
            && s_defaultEqualityOperators.Contains(name));

    internal IEnumerable<DefaultComparerCallback> DefaultComparerMethods(InvocationTarget call, QueryState state)
    {
        var name = call.Method.Name;
        var count = KnownElementCount(call.Source);
        foreach (var callback in DefaultOrderingComparers(call, state, count))
        {
            yield return callback;
        }

        var collectionType = CollectionEqualitySearchType(call.Method);
        var equalityType = collectionType ?? KeyedEqualityType(call) ?? (UsesDefaultEquality(name, call.Method) ? call.Method.TypeArguments[0] : null);
        if (equalityType is null || (count == 0 && !HasDeferredSecondarySources(call.Method))
            || ResolveTypeParameter(equalityType) is not INamedTypeSymbol type || !UsesDefaultComparer(call, state, equality: true))
        {
            yield break;
        }

        if (collectionType is not null && (PersistenceOperations.IntConstant(call.Argument("count")?.Value) == 0
            || PersistenceOperations.IsNullConstant(call.SecondInput!.Value)))
        {
            yield break;
        }

        var comparesOnly = collectionType is not null || IsSpanComparison(call.Method)
            || name is nameof(Enumerable.Contains) or "ContainsAsync" or nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod;
        foreach (var callback in DefaultComponentComparers(type, hashes: !comparesOnly,
            compares: comparesOnly || count != 1 || HasDeferredSecondarySources(call.Method), ordered: false))
        {
            yield return callback;
        }
    }

    internal IEnumerable<DefaultComparerCallback> DefaultReplacementComparers(InvocationTarget call, QueryState state) =>
        ResolveTypeParameter(call.Method.TypeArguments[0]) is INamedTypeSymbol type && UsesDefaultComparer(call, state, equality: true)
            ? DefaultComponentComparers(type, hashes: false, compares: true, ordered: false) : [];

    internal IEnumerable<DefaultComparerCallback> DirectDefaultComparerMethods(InvocationTarget call, IArgumentOperation first, QueryState state)
    {
        var method = call.Method;
        var hashes = method is { Name: nameof(object.GetHashCode), Parameters.Length: 1 };
        var ordered = method is { Name: "Compare", Parameters.Length: 2 };
        var equals = method is { Name: nameof(object.Equals), Parameters.Length: 2 };
        if (method.IsStatic || (!hashes && !ordered && !equals) || call.Receiver is not { } receiver)
        {
            yield break;
        }

        var factory = module.Type(ordered ? ComparerType : "System.Collections.Generic.EqualityComparer`1");
        var generic = module.Type(ordered ? ComparerContract : EqualityComparerContract);
        var nongeneric = module.Type(ordered ? "System.Collections.IComparer" : "System.Collections.IEqualityComparer");
        if (!PersistenceSymbols.IsDefinition(method.ContainingType, factory) && !PersistenceSymbols.IsDefinition(method.ContainingType, generic)
            && !PersistenceSymbols.IsDefinition(method.ContainingType, nongeneric))
        {
            yield break;
        }

        foreach (var origin in InputOrigins(receiver, state).OfType<IPropertyReferenceOperation>())
        {
            if (!IsDefaultComparer(origin, factory) || ResolveTypeParameter(origin.Property.ContainingType.TypeArguments[0]) is not INamedTypeSymbol declared)
            {
                continue;
            }

            var actual = ExactReceiverType(first.Value, state);
            foreach (var callback in ResolveDirectComparerMethods(declared, actual, hashes, ordered))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<DefaultComparerCallback> ResolveDirectComparerMethods(INamedTypeSymbol declared, INamedTypeSymbol? actual,
        bool hashes, bool ordered)
    {
        foreach (var callback in DefaultComponentComparers(hashes && actual is not null ? actual : declared, hashes, !hashes, ordered))
        {
            var implementation = !callback.IsBaseCall && callback.Components.IsDefaultOrEmpty && actual is not null
                ? VirtualImplementation(actual, callback.Method) : null;
            yield return implementation is null ? callback : new DefaultComparerCallback(implementation, callback.Components);
        }
    }

    internal bool HashesArguments(IMethodSymbol method) =>
        method is { Name: "Combine", IsStatic: true } or { Name: "Add", IsStatic: false, Arity: 1 }
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.HashCode"));

    internal IEnumerable<DefaultComparerCallback> ArgumentHashMethods(IArgumentOperation argument, QueryState state)
    {
        var type = ExactReceiverType(argument.Value, state) ?? ResolveTypeParameter(argument.Value.Type!) as INamedTypeSymbol;
        return type is null ? [] : DefaultComponentComparers(type, hashes: true, compares: false, ordered: false);
    }

    private IEnumerable<DefaultComparerCallback> DefaultComponentComparers(INamedTypeSymbol type, bool hashes, bool compares, bool ordered,
        ImmutableArray<(int Index, ISymbol? Member)> components = default, ImmutableHashSet<INamedTypeSymbol>? records = null, bool isBaseCall = false)
    {
        if (components.IsDefault)
        {
            components = [];
        }

        if (type.IsTupleType)
        {
            return type.TupleElements.SelectMany((field, index) => ResolveTypeParameter(field.Type) is INamedTypeSymbol element
                ? DefaultComponentComparers(element, hashes, compares, ordered, components.Add((index, null)), records) : []);
        }

        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && type.TypeArguments[0] is INamedTypeSymbol underlying)
        {
            return DefaultComponentComparers(underlying, hashes, compares, ordered, components, records);
        }

        var methods = ordered ? DefaultComparisonMethods(type, compares) : DefaultEqualityMethods(type, hashes, compares);
        var callbacks = methods.Select(method => new DefaultComparerCallback(method, components, isBaseCall));
        return !ordered && type.IsRecord && records?.Contains(type.OriginalDefinition) != true
            ? callbacks.Concat(RecordComponentComparers(type, hashes, compares, components, records)) : callbacks;
    }

    private IEnumerable<IMethodSymbol> DefaultComparisonMethods(INamedTypeSymbol type, bool compares) =>
        compares && SourceComparisonMethod(type) is { } comparison ? [comparison] : [];

    private IEnumerable<DefaultComparerCallback> RecordComponentComparers(INamedTypeSymbol type, bool hashes, bool compares,
        ImmutableArray<(int Index, ISymbol? Member)> components, ImmutableHashSet<INamedTypeSymbol>? records)
    {
        hashes &= type.GetMembers(nameof(object.GetHashCode)).OfType<IMethodSymbol>().Any(method => method is { IsImplicitlyDeclared: true, Parameters.IsEmpty: true });
        compares &= type.GetMembers(nameof(object.Equals)).OfType<IMethodSymbol>().Any(method => method is { IsImplicitlyDeclared: true, Parameters.Length: 1 }
            && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, type));
        if (!hashes && !compares)
        {
            yield break;
        }

        records = (records ?? ImmutableHashSet.Create<INamedTypeSymbol>(SymbolEqualityComparer.Default)).Add(type.OriginalDefinition);
        var parent = type.BaseType!;
        if (parent.IsRecord)
        {
            foreach (var callback in DefaultComponentComparers(parent, hashes, compares, ordered: false, components, records, isBaseCall: true))
            {
                yield return callback;
            }
        }

        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsStatic && ResolveTypeParameter(field.Type) is INamedTypeSymbol element)
            {
                var member = field.AssociatedSymbol as IPropertySymbol ?? (ISymbol)field;
                foreach (var callback in DefaultComponentComparers(element, hashes, compares, ordered: false, components.Add((-1, member)), records))
                {
                    yield return callback;
                }
            }
        }
    }

    private ITypeSymbol? CollectionEqualitySearchType(IMethodSymbol method)
    {
        var owner = method.ContainingType;
        var indexedSearch = method.Name is "IndexOf" or "LastIndexOf";
        if (IsReadOnlyCollectionSearch(method) || IsSequentialCollectionSearch(method)
            || (IsList(owner) && (indexedSearch || method.Name is nameof(Enumerable.Contains) or nameof(List<>.Remove))))
        {
            return owner.TypeArguments[0];
        }

        if (IsSpanSearch(method) || (owner.SpecialType == SpecialType.System_Array && indexedSearch && method.TypeArguments.Length == 1))
        {
            return method.TypeArguments[0];
        }

        return IsDictionaryValueSearch(method) ? owner.TypeArguments[1] : null;
    }

    internal bool IsSequentialCollectionSearch(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 1
        && (method.Name == nameof(Enumerable.Contains) && IsSequentialCollection(method.ContainingType)
            || (method.Name is "Find" or nameof(List<>.FindLast) || method is { Name: nameof(List<>.Remove), ReturnType.SpecialType: SpecialType.System_Boolean })
                && IsLinkedList(method.ContainingType));


    internal bool IsSpanSearch(IMethodSymbol method) => method.Name is "IndexOf" or "LastIndexOf" or nameof(Enumerable.Count) && HasSpanComparisonSignature(method);

    internal bool IsSpanComparison(IMethodSymbol method) => method.Name is "StartsWith" or "EndsWith" or nameof(Enumerable.SequenceEqual) or SequenceCompareToMethod
        && HasSpanComparisonSignature(method);

    private bool HasSpanComparisonSignature(IMethodSymbol method) => method.Arity == 1 && method.Parameters.Length is 2 or 3
        && IsMemoryExtension(method) && IsSpan(method.Parameters[0].Type);

    internal bool HasSpanSecondOperand(IMethodSymbol method) => IsSpan(method.Parameters[1].Type);

    internal bool AreSameSpan(IOperation first, IOperation second) => SpanStorage(first) is { } storage && storage.Equals(SpanStorage(second));

    private object? SpanStorage(IOperation operation)
    {
        var value = UnwrapStorageConversions(operation);
        if (value is IInvocationOperation { TargetMethod: { Name: AsSpanMethod, Parameters.Length: 1 } method } wrapper && IsMemoryExtension(method)
            && new InvocationTarget(wrapper).Source is { } source)
        {
            value = UnwrapStorageConversions(source);
        }

        return TupleVariable(value);
    }

    private IOperation? UnwrapStorageConversions(IOperation? operation)
    {
        var value = operation is null ? null : PersistenceOperations.ArgumentValue(operation);
        while (value is IConversionOperation conversion && PreservesStorage(conversion))
        {
            value = conversion.Operand;
        }

        return value;
    }

    internal bool PreservesStorage(IConversionOperation conversion) => conversion.OperatorMethod is null || IsStorageViewConversion(conversion);

    internal bool IsDictionaryValueSearch(IMethodSymbol method) => !method.IsStatic && method.Name == "ContainsValue" && method.Parameters.Length == 1
        && IsDictionary(method.ContainingType);

    private IEnumerable<IMethodSymbol> DefaultEqualityMethods(INamedTypeSymbol type, bool hashes, bool compares)
    {
        if (hashes && SourceEqualityCallback(ObjectVirtualMethod(type, nameof(object.GetHashCode), parameterCount: 0)) is { } hash)
        {
            yield return hash;
        }

        if (compares)
        {
            var contract = ConstructContract("System.IEquatable`1", type);
            var member = InterfaceMethod(contract, nameof(object.Equals));
            var equals = member is not null && type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                ? implementation : ObjectVirtualMethod(type, nameof(object.Equals), parameterCount: 1);
            if (SourceEqualityCallback(equals) is { } callback)
            {
                yield return callback;
            }
        }
    }

    private IMethodSymbol? SourceEqualityCallback(IMethodSymbol? method) =>
        method is { IsImplicitlyDeclared: false } && SourceHelper(method, dispatchResolved: true) is not null ? method : null;

    private bool CanCompareInOrder(InvocationTarget call, int? count, bool binarySearch)
    {
        if (binarySearch)
        {
            return BinarySearchCanCompare(call);
        }

        if (call.Method.Name == SequenceCompareToMethod)
        {
            return count is not 0;
        }

        var rangeLength = call.Argument("count") ?? call.Argument("length");
        return count is not < 2 && PersistenceOperations.IntConstant(rangeLength?.Value) is not < 2;
    }

    private IEnumerable<DefaultComparerCallback> DefaultOrderingComparers(InvocationTarget call, QueryState state, int? count)
    {
        var method = call.Method;
        var name = method.Name;
        var binarySearch = name == nameof(Array.BinarySearch);
        if (!CanCompareInOrder(call, count, binarySearch))
        {
            yield break;
        }

        IEnumerable<INamedTypeSymbol> genericTypes;
        if (method.ContainingType.SpecialType == SpecialType.System_Array && !method.IsGenericMethod && (binarySearch || name == "Sort"))
        {
            var comparer = call.Argument("comparer");
            var origins = InputOrigins(comparer, state);
            foreach (var callback in LegacyArrayOrderingComparers(call, state, binarySearch, comparer is not null, origins))
            {
                yield return callback;
            }

            var factory = module.Type(ComparerType);
            genericTypes = origins.OfType<IPropertyReferenceOperation>().Where(origin => IsDefaultComparer(origin, factory))
                .Select(origin => ResolveTypeParameter(origin.Property.ContainingType.TypeArguments[0]))
                .OfType<INamedTypeSymbol>().Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        }
        else if (DefaultOrderingType(call) is { } declared && ResolveTypeParameter(declared) is INamedTypeSymbol type
            && UsesDefaultComparer(call, state, equality: false))
        {
            genericTypes = [type];
        }
        else
        {
            yield break;
        }

        foreach (var comparisonType in genericTypes)
        {
            foreach (var callback in DefaultComponentComparers(comparisonType, hashes: false, compares: true, ordered: true))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<DefaultComparerCallback> LegacyArrayOrderingComparers(InvocationTarget call, QueryState state, bool binarySearch,
        bool explicitComparer, ImmutableHashSet<IOperation> origins)
    {
        if (!explicitComparer || origins.Any(origin => PersistenceOperations.IsNullConstant(origin) || IsLegacyDefaultComparer(origin)))
        {
            var minimumCount = binarySearch ? 1 : 2;
            var types = InputOrigins(call.Source, state).Where(origin => (KnownElementCount(origin) ?? minimumCount) >= minimumCount)
                .SelectMany(origin => state.CopiedElementOrigins(origin).Prepend(origin))
                .Select(origin => origin.Type).OfType<IArrayTypeSymbol>()
                .Where(type => type.Rank == 1).Select(type => ResolveTypeParameter(type.ElementType)).OfType<INamedTypeSymbol>()
                .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var arrayElement in types)
            {
                if (SourceComparisonMethod(arrayElement, nongenericOnly: true) is { } comparison)
                {
                    yield return new DefaultComparerCallback(comparison, []);
                }
            }
        }

    }

    private IMethodSymbol? SourceComparisonMethod(INamedTypeSymbol type, bool nongenericOnly = false)
    {
        var generic = nongenericOnly ? null : ConstructContract("System.IComparable`1", type);
        var nongeneric = module.Type("System.IComparable");
        var contract = generic is not null && type.AllInterfaces.Any(implemented => PersistenceSymbols.Equal(implemented, generic))
            ? generic : nongeneric;
        var member = InterfaceMethod(contract, "CompareTo");
        var implementation = VirtualImplementation(type, member);
        return SourceHelper(implementation, dispatchResolved: true) is null ? null : implementation;
    }

    private ITypeSymbol? DefaultOrderingType(InvocationTarget call)
    {
        var method = call.Method;
        var name = method.Name;
        if (name == SequenceCompareToMethod && IsSpanComparison(method))
        {
            return method.TypeArguments[0];
        }

        if (IsLinq(method.ContainingType) && (IsLinqOrdering(name) || IsOrderingExtremum(name))
            && !method.Parameters.Any(parameter => parameter.Name == SelectorParameter))
        {
            return method.TypeArguments.IsEmpty ? null : method.TypeArguments[method.TypeArguments.Length - 1];
        }

        if (name is not ("Sort" or nameof(Array.BinarySearch)) || !IsCollectionCallbackApi(method)
            || method.Parameters.Any(parameter => parameter.Type.TypeKind == TypeKind.Delegate)
            || (name == nameof(Array.BinarySearch) && IsMemoryExtension(method)))
        {
            return null;
        }

        return method.ContainingType.TypeArguments.FirstOrDefault() ?? method.TypeArguments.FirstOrDefault();
    }

    private bool BinarySearchCanCompare(InvocationTarget call)
    {
        var length = call.Argument("count") ?? call.Argument("length");
        return PersistenceOperations.IntConstant(length?.Value) is not 0 && KnownElementCount(call.Source) is not 0;
    }

    internal IArgumentOperation? SpanBinarySearchComparable(InvocationTarget call) => call.Method.Name == nameof(Array.BinarySearch)
        && IsMemoryExtension(call.Method) && BinarySearchCanCompare(call) ? call.Argument("comparable") : null;

    internal IEnumerable<ComparerCallback> SpanComparableCallbacks(InvocationTarget call, IArgumentOperation comparable, QueryState state)
    {
        var contract = ConstructContract("System.IComparable`1", ResolveBoundType(call.Method.TypeArguments[0]));
        return contract is null ? [] : ComparerCallbacks(InputOrigins(comparable, state), state, equality: false, comparerContract: contract);
    }

    private bool UsesDefaultComparer(InvocationTarget call, QueryState state, bool equality)
    {
        var supplied = call.Operation.Arguments.FirstOrDefault(argument =>
            equality ? IsEqualityComparer(call.Parameter(argument)) : IsOrderingComparer(call.Parameter(argument)));
        return UsesDefaultComparer(supplied, state, equality);
    }

    internal bool UsesDefaultComparer(IArgumentOperation? supplied, QueryState state, bool equality)
    {
        if (supplied is null)
        {
            return true;
        }

        var factory = module.Type(equality ? "System.Collections.Generic.EqualityComparer`1" : ComparerType);
        return InputOrigins(supplied, state).Any(origin => PersistenceOperations.IsNullConstant(origin)
            || origin is IPropertyReferenceOperation property && IsDefaultComparer(property, factory)
            || (!equality && IsLegacyDefaultComparer(origin)));
    }

    private static bool IsDefaultComparer(IPropertyReferenceOperation reference, INamedTypeSymbol? factory) =>
        reference.Property is { Name: "Default", IsStatic: true } property && PersistenceSymbols.IsDefinition(property.ContainingType, factory);

    private bool IsLegacyDefaultComparer(IOperation origin) =>
        origin is IFieldReferenceOperation field && field.Field.IsStatic && field.Field.Name is "Default" or "DefaultInvariant"
            && PersistenceSymbols.IsDefinition(field.Field.ContainingType, module.Type("System.Collections.Comparer"));

    internal IEnumerable<ComparerCallback> ComparerCallbacks(InvocationTarget call, IArgumentOperation comparer, QueryState state)
    {
        var parameter = call.Parameter(comparer)!;
        var equality = IsEqualityComparer(parameter);
        var comparesOnly = IsSpanComparison(call.Method) || IsSpanSearch(call.Method) || call.Method.Name == "Replace"
            || call.Method.Name is nameof(Enumerable.Contains) or "ContainsAsync" or nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod;
        var hashesOnly = equality && !comparesOnly && KnownElementCount(call.Source) == 1 && !HasDeferredSecondarySources(call.Method);
        var contract = call.Method is { Name: nameof(Array.BinarySearch), TypeArguments.Length: 2 } && IsMemoryExtension(call.Method)
            ? ConstructContract(ComparerContract, call.Method.TypeArguments[0]) : parameter.Type;
        return ComparerCallbacks(InputOrigins(comparer, state), state, equality, comparesOnly, hashesOnly, contract);
    }

    internal IEnumerable<ComparerCallback> ComparerCallbacks(IEnumerable<IOperation> comparerOrigins, QueryState state, bool equality,
        bool comparesOnly = false, bool hashesOnly = false, ITypeSymbol? comparerContract = null)
    {
        var factoryType = module.Type(equality ? "System.Collections.Generic.EqualityComparer`1" : ComparerType);
        var contractType = module.Type(equality ? EqualityComparerContract : ComparerContract);
        var nonGenericContract = equality ? null : module.Type("System.Collections.IComparer");
        foreach (var origin in comparerOrigins)
        {
            if (origin is IInvocationOperation { TargetMethod: { Name: nameof(Comparer<>.Create), IsStatic: true } method } factory
                && PersistenceSymbols.IsDefinition(method.ContainingType, factoryType))
            {
                foreach (var callback in FactoryComparerCallbacks(factory, state, comparesOnly, hashesOnly))
                {
                    yield return callback;
                }

                continue;
            }

            foreach (var callback in ImplementedComparerCallbacks(origin, (contractType, nonGenericContract, comparerContract), comparesOnly, hashesOnly))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<ComparerCallback> FactoryComparerCallbacks(IInvocationOperation factory, QueryState state, bool comparesOnly, bool hashesOnly)
    {
        foreach (var argument in factory.Arguments.Where(argument => (!comparesOnly || argument.Parameter!.Ordinal == 0)
            && (!hashesOnly || argument.Parameter!.Ordinal == 1)))
        {
            foreach (var callback in CallableOrigins(argument, state))
            {
                yield return new ComparerCallback(callback);
            }
        }
    }

    private IEnumerable<ComparerCallback> ImplementedComparerCallbacks(IOperation origin,
        (INamedTypeSymbol? Generic, INamedTypeSymbol? Nongeneric, ITypeSymbol? Required) comparer, bool comparesOnly, bool hashesOnly)
    {
        if (origin.Type is not INamedTypeSymbol type || (!type.IsSealed && origin is not IObjectCreationOperation))
        {
            yield break;
        }

        var contracts = type.AllInterfaces.Where(contract => comparer.Required is null
            ? PersistenceSymbols.IsDefinition(contract, comparer.Generic) || PersistenceSymbols.IsDefinition(contract, comparer.Nongeneric)
            : PersistenceSymbols.Equal(contract, comparer.Required));
        foreach (var member in contracts.SelectMany(contract => contract.GetMembers().OfType<IMethodSymbol>()))
        {
            var applicable = member.Name == nameof(object.GetHashCode) ? !comparesOnly : !hashesOnly;
            if (applicable && type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                && SourceHelper(implementation, dispatchResolved: true) is not null)
            {
                yield return new ComparerCallback(origin, implementation);
            }
        }
    }

    private IMethodSymbol? CallbackSignature(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } expression
            && PersistenceSymbols.IsDefinition(expression, module.Type("System.Linq.Expressions.Expression`1")))
        {
            type = expression.TypeArguments[0];
        }

        return (type as INamedTypeSymbol)?.DelegateInvokeMethod;
    }

    internal bool IsDeferredCallbackApi(IMethodSymbol method) => IsLinq(method.ContainingType)
        && (IsLinqOrdering(method.Name) || (IsDeferredLinqSequence(method)
            && (UsesDefaultEquality(method.Name, method) || method.Parameters.Any(parameter => IsCallbackParameter(parameter) || IsEqualityComparer(parameter)))));

    internal bool ExecutesCallbacksLocally(InvocationTarget call, QueryState state)
    {
        if (!IsQueryable(call.Method.ContainingType))
        {
            return true;
        }

        var pending = new Queue<IOperation>(InputOrigins(call.Source, state));
        var visited = new HashSet<IOperation>();
        var materialized = false;
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            if (IsMaterializedCollection(origin.Type) || (origin is IInvocationOperation repeat && IsRepeat(repeat.TargetMethod)))
            {
                materialized = true;
                continue;
            }

            if (origin is not IInvocationOperation invocation)
            {
                return false;
            }

            if (!EnqueueQueryableInputs(invocation, state, pending))
            {
                return false;
            }
        }

        return materialized;
    }

    private bool EnqueueQueryableInputs(IInvocationOperation invocation, QueryState state, Queue<IOperation> pending)
    {
        var sequence = ProducesTupleElements(invocation, state) || IsChunk(invocation.TargetMethod);
        var buffered = GetBufferedInput(invocation, state);
        if (!sequence && buffered.IsEmpty && !IsDeferredCallbackApi(invocation.TargetMethod))
        {
            return false;
        }

        foreach (var input in buffered)
        {
            pending.Enqueue(input);
        }

        if ((sequence || IsDeferredProjection(invocation.TargetMethod)) && new InvocationTarget(invocation).Source is { } projected)
        {
            foreach (var input in InputOrigins(projected, state))
            {
                pending.Enqueue(input);
            }
        }

        return true;
    }

    internal bool EnumeratesCallbackResult(InvocationTarget call, IArgumentOperation argument) =>
        IsFlatteningProjection(call.Method) && call.Parameter(argument)!.Name is SelectorParameter or "collectionSelector";

    private bool IsDictionaryExtension(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Collections.Generic.CollectionExtensions"));

    private bool IsDictionaryRead(IMethodSymbol method) => method.Name == "GetValueOrDefault" && IsDictionaryExtension(method);

    private bool IsCollectionLookup(IMethodSymbol method)
    {
        var dictionaryExtension = IsDictionaryExtension(method);
        if ((method.IsStatic && !dictionaryExtension) || method.Parameters.LastOrDefault() is not { RefKind: RefKind.Out } result
            || HasUnmappedDefault(result.Type))
        {
            return false;
        }

        var owner = method.ContainingType;
        return method.Name switch
        {
            "TryGetValue" => IsSet(owner) || IsDictionary(owner),
            nameof(List<>.Remove) => dictionaryExtension || IsDictionary(owner),
            "TryPeek" => IsQueue(owner) || IsStack(owner),
            "TryDequeue" => IsQueue(owner),
            "TryPop" => IsStack(owner),
            _ => false
        };
    }

    internal IArgumentOperation? CollectionLookupOutput(InvocationTarget call) => IsCollectionLookup(call.Method)
        ? call.Argument(call.Method.Parameters.Last().Name) : null;

    private bool IsEnumerator(INamedTypeSymbol type)
    {
        return PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.IEnumerator"))
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IEnumerator`1"))
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IAsyncEnumerator`1"))
            || IsSpan(type.ContainingType)
            || PersistenceSymbols.IsDefinition(type.ContainingType, module.Type(ConfiguredAsyncEnumerable));
    }

    private bool IsAsyncSequenceWrapper(IMethodSymbol method)
    {
        return method.Name is "WithCancellation" or nameof(System.Threading.Tasks.Task.ConfigureAwait)
            && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Threading.Tasks.TaskAsyncEnumerableExtensions"))
                || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(ConfiguredAsyncEnumerable)));
    }

    private bool IsReadOnlyWrapper(IMethodSymbol method)
    {
        return method.Name == "AsReadOnly" && (method.ContainingType.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Collections.Generic.List`1")));
    }

    private IArgumentOperation? BackingCollection(IObjectCreationOperation creation)
    {
        if (IsReadOnlyCollection(creation.Type) || IsLinkedListNode(creation.Type))
        {
            return creation.Arguments.FirstOrDefault();
        }

        return IsStorageViewType(creation.Type)
            ? creation.Arguments.FirstOrDefault(argument => argument.Parameter is { Ordinal: 0, Type: IArrayTypeSymbol }) : null;
    }

    private bool IsReadOnlyCollection(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.ObjectModel.ReadOnlyCollection`1"));

    private bool IsReadOnlyCollectionSearch(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 1
        && (method.Name is nameof(Enumerable.Contains) or nameof(List<>.IndexOf)) && IsReadOnlyCollection(method.ContainingType);

    private bool IsStorageView(IMethodSymbol method) => (method.Name is AsSpanMethod or "AsMemory" && IsMemoryExtension(method))
        || (method.Name == AsSpanMethod && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CollectionsMarshal)))
        || (IsMemoryMarshal(method) && (method.Name == "AsMemory"
            || (method.Name == "Cast" && method.TypeArguments.Length == 2
                && PersistenceSymbols.Equal(method.TypeArguments[0], method.TypeArguments[1]))))
        || (method.Name == "Slice" && IsStorageViewType(method.ContainingType));

    private bool IsReinterpretedStorage(IMethodSymbol method) => method.Name is "AsBytes" or "Cast" && IsMemoryMarshal(method);

    internal bool SetsListCount(IMethodSymbol method) => method.IsStatic && method.Name == "SetCount"
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CollectionsMarshal));

    internal bool IsListCount(IPropertySymbol property) => property.Name == nameof(Enumerable.Count) && IsList(property.ContainingType);

    internal bool IsStorageViewConversion(IConversionOperation conversion) => IsStorageViewType(conversion.Type)
        && IsStorageViewType(conversion.OperatorMethod?.ContainingType);

    private bool IsStorageViewType(ITypeSymbol? type) => IsSpan(type) || IsMemory(type) || IsArraySegment(type);

    private bool IsArraySegment(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.ArraySegment`1"));

    private bool IsSpan(ITypeSymbol? type) => IsWritableSpan(type)
        || PersistenceSymbols.IsDefinition(type, module.Type("System.ReadOnlySpan`1"));

    internal bool IsWritableSpan(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Span`1"));

    internal bool IsWritableView(ITypeSymbol? type) => IsWritableSpan(type) || IsWritableMemory(type) || IsArraySegment(type);

    private bool IsWritableMemory(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type("System.Memory`1"));

    private bool IsMemory(ITypeSymbol? type) => IsWritableMemory(type)
        || PersistenceSymbols.IsDefinition(type, module.Type("System.ReadOnlyMemory`1"));

    internal bool IsMemoryExtension(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.MemoryExtensions"));

    internal bool IsMemoryMarshal(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Runtime.InteropServices.MemoryMarshal"));

    internal bool RecoversBackingArray(IMethodSymbol method) => method.IsStatic && method.Name == "TryGetArray" && IsMemoryMarshal(method);

    internal bool IsRandom(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type("System.Random"));

    internal bool SamplesIntoSpan(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 2
        && method.Parameters[1].Name == "destination" && IsWritableSpan(method.Parameters[1].Type)
        && IsRandom(method);

    private IArgumentOperation? AdditionalInput(InvocationTarget call)
    {
        return call.Method.Name is "Concat" or "Union" or "UnionBy" or "Append" or "Prepend" && IsLinq(call.Method.ContainingType)
            ? call.SecondInput : null;
    }

    private bool IsDeferredLinqSequence(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        return IsLinq(definition.ContainingType) && IsLinqSequence(definition.ReturnType)
            && definition.Parameters.FirstOrDefault() is { } source && IsLinqSequence(source.Type);
    }

    internal bool HasDeferredSecondarySources(IMethodSymbol method) => IsDeferredLinqSequence(method)
        && method.OriginalDefinition.Parameters.Skip(1).Any(parameter => IsLinqSequence(parameter.Type));

    internal ImmutableArray<IArgumentOperation> DeferredSecondarySources(InvocationTarget call) => HasDeferredSecondarySources(call.Method)
        ? [.. call.Operation.Arguments.Where(argument => call.Parameter(argument) is { Ordinal: > 0 } parameter
            && IsLinqSequence(parameter.OriginalDefinition.Type))]
        : [];

    private bool IsLinqSequence(ITypeSymbol type) => type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.IAsyncEnumerable`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.IQueryable`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.IOrderedEnumerable`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.IOrderedQueryable`1"));

    private bool IsSetFilter(IMethodSymbol method) => method.Name is "Except" or ExceptByMethod or "Intersect" or IntersectByMethod
        && IsLinq(method.ContainingType);

    private bool IsCollectionIndexer(IPropertySymbol property)
    {
        var owner = property.ContainingType.OriginalDefinition;
        return property.IsIndexer && (owner.SpecialType is SpecialType.System_Collections_Generic_IList_T
            or SpecialType.System_Collections_Generic_IReadOnlyList_T
            || IsNonGenericList(owner)
            || IsSpan(owner)
            || IsArraySegment(owner)
            || IsImmutableArray(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type("System.Collections.Generic.List`1"))
            || IsDictionary(owner)
            || IsReadOnlyCollection(owner));
    }

    private bool IsValueProperty(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return IsIterationMember(property)
            || IsLinkedListNodeValue(property)
            || (property.Name is nameof(Enumerable.First) or "Last" && IsLinkedList(owner))
            || (property.Name is "Next" or "Previous" or "List" && IsLinkedListNode(owner))
            || (property.Name == "Span" && IsMemory(owner))
            || (property.Name == "Array" && IsArraySegment(owner))
            || (property.Name == nameof(Nullable<>.Value) && PersistenceSymbols.IsNullable(owner))
            || (property.Name == nameof(Nullable<>.Value) && PersistenceSymbols.IsDefinition(owner, module.Type(KeyValuePairType)))
            || (property.Name == "Values" && IsDictionary(owner))
            || (property.IsIndexer && IsLookup(owner))
            || (property.Name is nameof(Nullable<>.Value) or "ValueOrDefault" && PersistenceSymbols.IsDefinition(owner, module.Type(PersistenceSymbols.GenericResult)))
            || (property.Name == "Items" && ReadQueries.IsPage(owner, module))
            || IsTaskResult(property);
    }

    internal bool IsLinkedListNodeValue(IPropertySymbol property) => property.Name is nameof(Nullable<>.Value) or "ValueRef" && IsLinkedListNode(property.ContainingType);

    private bool IsIterationMember(ISymbol member)
    {
        if (member.Name is not ("GetEnumerator" or "GetAsyncEnumerator" or "Current"))
        {
            return false;
        }

        var type = member.ContainingType;
        return type.ContainingNamespace.ToDisplayString() is "System.Collections" or "System.Collections.Generic"
            || IsReadOnlyCollection(type) || IsArraySegment(type) || IsArraySegment(type.ContainingType)
            || IsSpan(type) || IsSpan(type.ContainingType)
            || IsImmutableArray(type) || IsImmutableArray(type.ContainingType)
            || PersistenceSymbols.IsDefinition(type, module.Type(ConfiguredAsyncEnumerable))
            || PersistenceSymbols.IsDefinition(type.ContainingType, module.Type(ConfiguredAsyncEnumerable));
    }

    internal bool IsSpanEnumeratorCurrent(IPropertySymbol property) =>
        property.Name == "Current" && IsSpan(property.ContainingType.ContainingType);

    private IOperation? PaginationSource(InvocationTarget call) =>
        IsPaginationMethod(call.Method, repository) ? call.Argument(0) : null;

    internal static bool IsPaginationMethod(IMethodSymbol method, INamedTypeSymbol? repository)
    {
        if (repository is null || method is not { Name: "ApplyPagination", Arity: 1, Parameters.Length: 2 })
        {
            return false;
        }

        method = method.OriginalDefinition;
        while (method.OverriddenMethod is { } parent)
        {
            method = parent.OriginalDefinition;
        }

        return PersistenceSymbols.Equal(method.ContainingType.OriginalDefinition, repository.OriginalDefinition);
    }

    internal bool CopiesToCollection(IMethodSymbol method)
    {
        var type = method.ContainingType;
        if (method.Name is "CopyTo" or "TryCopyTo" && (IsStorageViewType(type) || IsMemoryExtension(method)))
        {
            return true;
        }

        return !method.IsStatic && method.Name == "CopyTo"
            && (type.SpecialType == SpecialType.System_Array
                || PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Immutable.ImmutableArray`1"))
                || type.AllInterfaces.Prepend(type).Any(contract =>
                    contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_ICollection_T
                    || PersistenceSymbols.IsDefinition(contract, module.Type("System.Collections.ICollection"))));
    }

    internal bool IsCopyDestination(IMethodSymbol method, IParameterSymbol? parameter) =>
        parameter is not null && (!IsMemoryExtension(method) || parameter.Ordinal == 1)
        && (parameter.Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array } || IsWritableView(parameter.Type));

    private bool IsRepositoryHelper(IMethodSymbol method)
    {
        if (repository is null || method.Name is not ("GetByIdAsync" or "GetPagedResultAsync")
            || method.TypeArguments.Length != (method.Name == "GetByIdAsync" ? 2 : 3)
            || !TypesEqual(method.TypeArguments[0], model))
        {
            return false;
        }

        return TypesEqual(method.ContainingType, repository);
    }

    private bool MatchesMapper(ITypeSymbol mapper, IMethodSymbol? method = null)
    {
        return repository is not null && Matches(mapper, PersistenceSymbols.Mapper, method, contract =>
            TypesEqual(contract.TypeArguments[0], repository.TypeArguments[1])
            && TypesEqual(contract.TypeArguments[1], repository.TypeArguments[2])
            && TypesEqual(contract.TypeArguments[2], model));
    }

    private bool MatchesSorter(ITypeSymbol sorter, IMethodSymbol? method = null) =>
        Matches(sorter, PersistenceSymbols.Sorting, method, contract =>
            TypesEqual(contract.TypeArguments[0], sortModel ?? model));

    private bool Matches(ITypeSymbol type, string metadataName, IMethodSymbol? method, Func<INamedTypeSymbol, bool> arguments)
    {
        type = ResolveTypeParameter(type);
        var definition = module.Type(metadataName);
        var visited = new HashSet<ITypeParameterSymbol>(SymbolEqualityComparer.Default);

        return Contracts(type).Any(contract => arguments(contract) && (method is null || PersistenceSymbols.Equal(contract, type)
            || contract.GetMembers(method.Name).Any(member => PersistenceSymbols.Equal(
                type.FindImplementationForInterfaceMember(member), method))));

        IEnumerable<INamedTypeSymbol> Contracts(ITypeSymbol candidate)
        {
            candidate = ResolveTypeParameter(candidate);
            if (candidate is ITypeParameterSymbol parameter)
            {
                return visited.Add(parameter) ? parameter.ConstraintTypes.SelectMany(Contracts) : [];
            }

            var implemented = PersistenceSymbols.Contracts(candidate, definition);
            return PersistenceSymbols.IsDefinition(candidate, definition)
                ? implemented.Prepend((INamedTypeSymbol)candidate) : implemented;
        }
    }

    internal ITypeSymbol ResolveTypeParameter(ITypeSymbol type) =>
        type is ITypeParameterSymbol parameter && _typeArguments.TryGetValue(parameter, out var bound) ? bound : type;

    internal INamedTypeSymbol ResolveBoundNamedType(INamedTypeSymbol type)
    {
        if (_typeArguments.IsEmpty || type.IsUnboundGenericType || (type.Arity == 0 && type.ContainingType is null))
        {
            return type;
        }

        var containing = type.ContainingType is { } parent ? ResolveBoundNamedType(parent) : null;
        var arguments = type.TypeArguments.Select(ResolveBoundType).ToArray();
        if (PersistenceSymbols.Equal(containing, type.ContainingType) && arguments.SequenceEqual(type.TypeArguments, SymbolEqualityComparer.Default))
        {
            return type;
        }

        var definition = containing?.GetTypeMembers(type.Name, type.Arity)
            .FirstOrDefault(candidate => PersistenceSymbols.Equal(candidate.OriginalDefinition, type.OriginalDefinition)) ?? type.ConstructedFrom;
        return arguments.Length == 0 ? definition : definition.Construct(arguments);
    }

    internal ISymbol ResolveStaticMember(ISymbol member)
    {
        var type = ResolveBoundNamedType(member.ContainingType);
        return PersistenceSymbols.Equal(type, member.ContainingType) ? member : type.GetMembers(member.Name)
            .First(candidate => PersistenceSymbols.Equal(candidate.OriginalDefinition, member.OriginalDefinition));
    }

    private ITypeSymbol ResolveBoundType(ITypeSymbol type)
    {
        if (_typeArguments.IsEmpty)
        {
            return type;
        }

        if (type is IArrayTypeSymbol array)
        {
            var element = ResolveBoundType(array.ElementType);
            return PersistenceSymbols.Equal(element, array.ElementType) ? array : module.Compilation.CreateArrayTypeSymbol(element, array.Rank);
        }

        return type is INamedTypeSymbol named ? ResolveBoundNamedType(named) : ResolveTypeParameter(type);
    }

    private bool TypesEqual(ITypeSymbol left, ITypeSymbol right) => PersistenceSymbols.Equal(ResolveBoundType(left), ResolveBoundType(right));

    private readonly struct BufferedInput(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }

    internal readonly struct RepositoryReceiver(IOperation origin, INamedTypeSymbol type)
    {
        internal IOperation Origin { get; } = origin;
        internal INamedTypeSymbol Type { get; } = type;
    }

    internal readonly struct DefaultComparerCallback(IMethodSymbol method, ImmutableArray<(int Index, ISymbol? Member)> components, bool isBaseCall = false)
    {
        internal IMethodSymbol Method { get; } = method;
        internal ImmutableArray<(int Index, ISymbol? Member)> Components { get; } = components;
        internal bool IsBaseCall { get; } = isBaseCall;
    }

    internal readonly struct ComparerCallback(IOperation operation, IMethodSymbol? method = null)
    {
        internal IOperation Operation { get; } = operation;
        internal IMethodSymbol? Method { get; } = method;
    }

    internal readonly struct CallbackArgument(QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryGuarantees? initialEvidence = null)
    {
        internal QueryGuarantees Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;
        internal QueryGuarantees InitialEvidence { get; } = initialEvidence ?? evidence;
    }

    internal readonly struct InvocationTarget(IInvocationOperation operation, IMethodReferenceOperation? reference = null, bool reducedExtension = false)
    {
        internal IInvocationOperation Operation { get; } = operation;

        internal IMethodSymbol Method => reference?.Method ?? Operation.TargetMethod;

        internal IOperation? Receiver
        {
            get
            {
                if (reference is null)
                {
                    return Operation.Instance;
                }

                return reference.Instance is not null || reducedExtension ? reference : null;
            }
        }

        internal IOperation? Source => Receiver ?? Argument(0);

        internal IArgumentOperation? SecondInput => Argument(Receiver is null ? 1 : 0);

        internal bool UsesBaseReceiver
        {
            get
            {
                var syntax = reference?.Syntax ?? Operation.Syntax;
                var access = syntax is InvocationExpressionSyntax invocation ? invocation.Expression : syntax;
                return access is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax };
            }
        }

        internal IArgumentOperation? Argument(int ordinal) =>
            Operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == ordinal);

        internal IArgumentOperation? Argument(string name)
        {
            var offset = reducedExtension ? 1 : 0;
            return Method.Parameters.FirstOrDefault(parameter => parameter.Name == name) is { } parameter
                ? Argument(parameter.Ordinal - offset) : null;
        }

        internal IParameterSymbol? Parameter(IArgumentOperation argument)
        {
            if (argument.Parameter is not { Ordinal: var ordinal })
            {
                return null;
            }

            return Method.Parameters[ordinal + (reducedExtension ? 1 : 0)];
        }
    }
}
