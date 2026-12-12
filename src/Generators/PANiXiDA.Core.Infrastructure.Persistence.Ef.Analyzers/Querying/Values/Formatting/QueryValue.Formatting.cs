using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string NullMember = "Null";
    private const string PrintMembersMember = "PrintMembers";
    private const string TryFormatMember = "TryFormat";

    internal IMethodSymbol? ObjectToString(INamedTypeSymbol type) => ObjectVirtualMethod(type, nameof(object.ToString), parameterCount: 0);

    internal IMethodSymbol? RecordPrintMembers(INamedTypeSymbol type) => type.GetMembers(PrintMembersMember).OfType<IMethodSymbol>()
        .FirstOrDefault(method => method is { IsStatic: false, ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 1 }
            && PersistenceSymbols.IsDefinition(method.Parameters[0].Type, module.Type(QueryMetadataNames.StringBuilder)));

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

    internal bool IsStringBuilder(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.StringBuilder));

    internal bool IsStringBuilderHandler(INamedTypeSymbol type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.StringBuilderAppendInterpolatedStringHandler));

    internal bool WritesFormattedText(InvocationTarget call, QueryState state)
    {
        if (call.Method.IsStatic)
        {
            return PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(QueryMetadataNames.Console));
        }

        var writer = module.Type(QueryMetadataNames.TextWriter);
        if (!PersistenceSymbols.IsDefinition(call.Method.ContainingType, writer) || call.Receiver is not { } receiver)
        {
            return false;
        }

        var origins = InputOrigins(receiver, state);
        return origins.IsEmpty || origins.Any(origin => origin is not IFieldReferenceOperation { Field: { Name: NullMember, IsStatic: true } field }
            || !PersistenceSymbols.IsDefinition(field.ContainingType, writer));
    }

    internal bool FormatsInterpolation(IInterpolationOperation operation) =>
        operation.Parent!.Parent is not IConversionOperation conversion
        || (!PersistenceSymbols.IsDefinition(conversion.Type, module.Type(QueryMetadataNames.FormattableString))
            && !PersistenceSymbols.IsDefinition(conversion.Type, module.Type(QueryMetadataNames.IFormattable)));

    internal IMethodSymbol? FormattingMethod(INamedTypeSymbol type, bool allowsSpan)
    {
        var span = InterfaceMethod(module.Type(QueryMetadataNames.ISpanFormattable), TryFormatMember);
        if (allowsSpan && span is not null && module.Type(QueryMetadataNames.DefaultInterpolatedStringHandler) is not null
            && type.FindImplementationForInterfaceMember(span) is IMethodSymbol spanImplementation)
        {
            return spanImplementation;
        }

        return FormattingCallback(type, QueryMetadataNames.IFormattable, nameof(object.ToString)) ?? ObjectToString(type);
    }

    internal bool ConvertsObjectToString(IMethodSymbol method) => method.IsStatic && method.Name == nameof(object.ToString)
        && method.Parameters.FirstOrDefault()?.Type.SpecialType == SpecialType.System_Object
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Convert));

    internal IMethodSymbol? ObjectConversionFormatter(INamedTypeSymbol type) => FormattingCallback(type, QueryMetadataNames.IConvertible, nameof(object.ToString))
        ?? FormattingCallback(type, QueryMetadataNames.IFormattable, nameof(object.ToString));

    internal IMethodSymbol? FormatProviderMethod(INamedTypeSymbol receiver) => FormattingCallback(receiver, QueryMetadataNames.IFormatProvider, nameof(System.IFormatProvider.GetFormat));

    internal IMethodSymbol? CustomFormatterMethod(INamedTypeSymbol receiver) => FormattingCallback(receiver, QueryMetadataNames.ICustomFormatter, nameof(string.Format));

    private IMethodSymbol? FormattingCallback(INamedTypeSymbol receiver, string contract, string member) =>
        VirtualImplementation(receiver, InterfaceMethod(module.Type(contract), member));

    internal bool MayUseCustomFormatter(IOperation provider, QueryState state)
    {
        var culture = module.Type(QueryMetadataNames.CultureInfo);
        var origins = InputOrigins(provider, state);
        return origins.IsEmpty || origins.Any(origin => !PersistenceOperations.IsNullConstant(origin)
            && (origin is not IPropertyReferenceOperation { Property: { Name: nameof(System.Globalization.CultureInfo.InvariantCulture), IsStatic: true } property }
                || !PersistenceSymbols.IsDefinition(property.ContainingType, culture))
            && (origin is not IObjectCreationOperation creation || !PersistenceSymbols.IsDefinition(creation.Type, culture)));
    }
}
