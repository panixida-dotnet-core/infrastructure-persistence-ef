using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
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
}
