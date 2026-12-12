using System.Collections.Immutable;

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

    internal bool UsesCollectionSearchDispatch(IMethodSymbol method) => IsReadOnlyCollectionSearch(method)
        || (method.IsStatic && method.Name == nameof(Enumerable.Contains) && method.Parameters.Length == 2
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)));

    internal IMethodSymbol? CollectionSearchImplementation(IOperation receiver, IMethodSymbol operation, QueryState state)
    {
        var value = PersistenceOperations.ArgumentValue(receiver);
        var element = ResolveTypeParameter(operation.IsStatic ? operation.TypeArguments[0] : operation.ContainingType.TypeArguments[0]);
        var contract = operation.Name == nameof(List<>.IndexOf) ? ConstructContract(QueryMetadataNames.GenericIList, element) : GenericCollection(element);
        return ExactReceiverType(value, state) is { } type
            ? VirtualImplementation(type, InterfaceMethod(contract, operation.Name)) : null;
    }

    private static IMethodSymbol? InterfaceMethod(INamedTypeSymbol? contract, string member) =>
        contract?.GetMembers(member).OfType<IMethodSymbol>().SingleOrDefault();

    private static IMethodSymbol? InterfaceGetter(INamedTypeSymbol? contract, string property) =>
        contract?.GetMembers(property).OfType<IPropertySymbol>().SingleOrDefault()?.GetMethod;

    private INamedTypeSymbol? ConstructContract(string name, ITypeSymbol argument) => module.Type(name)?.Construct(argument);

    internal static bool IsAutoProperty(IPropertySymbol property) => property.ContainingType.OriginalDefinition.GetMembers()
        .OfType<IFieldSymbol>().Any(field => field.IsImplicitlyDeclared && PersistenceSymbols.Equal(field.AssociatedSymbol, property.OriginalDefinition));

    internal IEventSymbol? GetFieldLikeEvent(IEventSymbol symbol) => symbol.DeclaringSyntaxReferences.Any(reference =>
        module.Compilation.ContainsSyntaxTree(reference.SyntaxTree) && module.Options.IsAuthorSource(reference.SyntaxTree)
        && reference.GetSyntax() is VariableDeclaratorSyntax { Parent.Parent: EventFieldDeclarationSyntax }) ? symbol : null;
}
