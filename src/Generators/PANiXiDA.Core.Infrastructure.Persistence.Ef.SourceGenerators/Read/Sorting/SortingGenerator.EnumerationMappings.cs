using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

public sealed partial class SortingGenerator
{
    private const string EnumerationMappingTypeName = "EnumerationSortMapping";
    private const string EnumerationDisplayNameProperty = "DisplayName";
    private const string EnumerationCacheName = "EnumerationSortKeys";

    private static Dictionary<string, EnumerationMapping>? GetEnumerationMappings(SourceProductionContext context,
        Compilation compilation, INamedTypeSymbol sortingType, INamedTypeSymbol model, INamedTypeSymbol contract,
        string access, List<string> guards)
    {
        var mappings = new Dictionary<string, EnumerationMapping>(StringComparer.Ordinal);
        var mappingType = contract.ContainingNamespace.GetTypeMembers(EnumerationMappingTypeName, 2).SingleOrDefault();

        var invalid = false;
        foreach (var field in sortingType.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsImplicitlyDeclared || field.Type is not INamedTypeSymbol type
                || !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, mappingType))
            {
                continue;
            }

            if (field is not { IsStatic: true, IsReadOnly: true }
                || !SymbolEqualityComparer.IncludeNullability.Equals(type.TypeArguments[0], model)
                || type.TypeArguments[1] is not INamedTypeSymbol { IsAbstract: false } enumeration
                || ContainsTypeParameter(enumeration)
                || !Properties(enumeration).Any(property => property is
                {
                    Name: EnumerationDisplayNameProperty,
                    IsIndexer: false,
                    IsStatic: false,
                    GetMethod.DeclaredAccessibility: Accessibility.Public,
                    Type.SpecialType: SpecialType.System_String,
                    NullableAnnotation: not NullableAnnotation.Annotated
                })
                || GetMappedProperty(compilation, field, context.CancellationToken) is not { } property)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidEnumerationMapping, field.Locations[0],
                    field.Name, model.ToDisplayString()));
                invalid = true;
                continue;
            }

            if (mappings.TryGetValue(property.Name, out var existing))
            {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateEnumerationMapping, field.Locations[0],
                    existing.Field.Name, field.Name, property.Name));
                invalid = true;
                continue;
            }

            mappings.Add(property.Name, new EnumerationMapping(field, enumeration, GuardSelector(access + ".@" + property.Name, "string", guards)));
        }

        return invalid ? null : mappings;
    }

    private static IPropertySymbol? GetMappedProperty(Compilation compilation, IFieldSymbol field, CancellationToken cancellationToken)
    {
        var declaration = (VariableDeclaratorSyntax)field.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (declaration.Initializer is not { Value: var initializer })
        {
            return null;
        }

        var semanticModel = compilation.GetSemanticModel(initializer.SyntaxTree);
        if (semanticModel.GetOperation(initializer, cancellationToken) is not IObjectCreationOperation { Arguments.Length: 1 } creation
            || creation.Arguments[0].Value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda }
            || lambda.Syntax is not LambdaExpressionSyntax { Body: ExpressionSyntax }
            || lambda.Body.Operations.Length != 1
            || lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: IPropertyReferenceOperation reference }
            || reference.Property is not
            {
                IsStatic: false,
                IsIndexer: false,
                ReturnsByRef: false,
                ReturnsByRefReadonly: false,
                GetMethod.DeclaredAccessibility: Accessibility.Public,
                Type.SpecialType: SpecialType.System_String
            })
        {
            return null;
        }

        var receiver = reference.Instance;
        if (receiver is IPropertyReferenceOperation
            {
                Property: { Name: "Value", ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T },
                Instance: var nullableReceiver
            })
        {
            receiver = nullableReceiver;
        }

        return receiver is IParameterReferenceOperation parameter
            && SymbolEqualityComparer.Default.Equals(parameter.Parameter, lambda.Symbol.Parameters[0])
            ? reference.Property
            : null;
    }

    private sealed class EnumerationMapping(IFieldSymbol field, INamedTypeSymbol enumeration, string selector)
    {
        public IFieldSymbol Field { get; } = field;
        public INamedTypeSymbol Enumeration { get; } = enumeration;
        public string Selector { get; } = selector;
    }

    private static string GetEnumerationCacheName(INamedTypeSymbol sortingType)
    {
        var name = new StringBuilder(EnumerationCacheName);
        var memberNames = new HashSet<string>(BaseTypes(sortingType).SelectMany(type => type.GetMembers()).Select(member => member.Name));
        var candidate = name.ToString();
        while (memberNames.Contains(candidate))
        {
            candidate = name.Append('_').ToString();
        }

        return candidate;
    }

    private static void AppendEnumerationCache(StringBuilder source, string keysType, string sortingTypeName, string cacheName,
        IEnumerable<EnumerationMapping> mappings)
    {
        source.Append("private static class ").AppendLine(cacheName)
            .AppendLine("{");

        foreach (var mapping in mappings.OrderBy(mapping => mapping.Field.Name, StringComparer.Ordinal))
        {
            source.Append("internal static readonly ").Append(keysType).Append(" @").Append(mapping.Field.Name)
                .Append(" = ").Append(sortingTypeName).Append(".@").Append(mapping.Field.Name)
                .Append(".CreateSortKeys(static item => ").Append(mapping.Selector).Append(", ")
                .Append(mapping.Enumeration.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                .AppendLine(".GetAll(), static value => value.DisplayName);");
        }

        source.AppendLine("}");
    }
}
