using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal static IArgumentOperation? LazyFactory(IObjectCreationOperation creation) =>
        creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == QueryParameterNames.ValueFactory);

    internal bool IsLazyValue(IPropertySymbol property) => property.Name == nameof(Lazy<>.Value) && IsLazyType(property.ContainingType);

    internal bool IsLazyType(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Lazy));

    internal bool IsLazyInitialization(InvocationTarget call) => call.Method.Name == nameof(System.Threading.LazyInitializer.EnsureInitialized)
        && PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(QueryMetadataNames.LazyInitializer));
}
