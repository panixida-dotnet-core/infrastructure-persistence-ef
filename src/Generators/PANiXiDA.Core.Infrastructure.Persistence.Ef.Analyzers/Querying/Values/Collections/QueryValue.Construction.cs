using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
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
            DefaultValue(type), SyntaxFactory.IdentifierName(nameof(List<>.Add))),
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(argument))));
        var semantic = module.Compilation.GetSemanticModel(collection.Syntax.SyntaxTree);
        var method = semantic.GetSpeculativeSymbolInfo(element.Syntax.SpanStart, invocation, SpeculativeBindingOption.BindAsExpression).Symbol as IMethodSymbol;
        return method?.GetConstructedReducedFrom() ?? method;

        static DefaultExpressionSyntax DefaultValue(ITypeSymbol type) =>
            SyntaxFactory.DefaultExpression(SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
    }

    private QueryGuarantees ArrayCreation(IArrayCreationOperation array, QueryState state)
    {
        if (array.Initializer is { } initializer)
        {
            return Collection(initializer.ElementValues, state, array.Type);
        }

        return array.DimensionSizes.Any(size => PersistenceOperations.ConstantValue(size) is 0)
            ? EmptyResultEvidence(array.Type) : QueryGuarantees.None;
    }

    private QueryGuarantees Collection(IEnumerable<IOperation> elements, QueryState state, ITypeSymbol? targetType)
    {
        var values = elements.ToArray();
        if (values.Length == 0)
        {
            return EmptyResultEvidence(targetType);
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
            return creation.Arguments.Length == 0 ? EmptyResultEvidence(creation.Type) : Evaluate(creation.Arguments[0], state);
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
        return collection is null ? EmptyResultEvidence(creation.Type) : Evaluate(collection, state) & guarantees;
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
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.HashSet)));

    private bool IsHashDictionary(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Dictionary));

    internal bool IsComparerCollectionExpression(ICollectionExpressionOperation expression) =>
        expression.ConstructMethod is { MethodKind: MethodKind.Constructor } method && IsComparerCollection(method.ContainingType);

    private bool IsOrderedComparerCollection(ITypeSymbol type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.SortedSet))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.SortedDictionary));
}
