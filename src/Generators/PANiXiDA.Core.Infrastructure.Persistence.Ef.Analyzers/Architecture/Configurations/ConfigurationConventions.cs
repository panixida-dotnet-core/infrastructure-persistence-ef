using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Configurations;

internal static class ConfigurationConventions
{
    private const string EfCoreAssembly = "Microsoft.EntityFrameworkCore";
    private const string EfCoreRelationalAssembly = "Microsoft.EntityFrameworkCore.Relational";
    private const string ToTableMethod = "ToTable";
    private const string ToViewMethod = "ToView";
    private const string HasColumnNameMethod = "HasColumnName";
    private const string HasMaxLengthMethod = "HasMaxLength";
    private const string MaxLengthParameter = "maxLength";
    private const string MaxLengthConstant = "MaxLength";

    internal static void AnalyzeStoreNaming(OperationAnalysisContext context, PersistenceModule module)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        if (method.Name is not (ToTableMethod or ToViewMethod or HasColumnNameMethod) || !IsEfCoreMethod(method))
        {
            return;
        }

        for (var type = context.ContainingSymbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (IsConfiguration(type, module))
            {
                var rule = module.BaseType(type, PersistenceMetadataNames.AuditableConfiguration) is null
                    ? PersistenceRules.StoreName : PersistenceRules.AuditableStoreName;
                context.ReportDiagnostic(Diagnostic.Create(rule, call.Syntax.GetLocation(),
                    $"'{type.Name}' must not call EF Core '{method.Name}'. Use conventional store names."));
                return;
            }
        }
    }

    internal static void AnalyzeMaximumLength(OperationAnalysisContext context, PersistenceModule module)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        var configuration = context.ContainingSymbol.ContainingType;
        if (method.Name != HasMaxLengthMethod || !IsEfCoreMethod(method)
            || !module.Options.IsAuthorSource(call.Syntax.SyntaxTree) || !IsConfiguration(configuration, module))
        {
            return;
        }

        var length = call.Arguments.First(argument => argument.Parameter!.Name == MaxLengthParameter);
        if (!IsDomainLength(length.Value, module))
        {
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.MaximumLength, length.Syntax.GetLocation(),
                $"'{configuration.Name}' must pass a public domain 'MaxLength' constant to 'HasMaxLength'."));
        }
    }

    private static bool IsConfiguration(INamedTypeSymbol type, PersistenceModule module) =>
        type is { TypeKind: TypeKind.Class, IsAbstract: false }
        && module.Contracts(type, PersistenceMetadataNames.Configuration).Any();

    private static bool IsEfCoreMethod(IMethodSymbol method)
    {
        var assembly = method.ContainingAssembly.Identity;
        return assembly.Name is EfCoreAssembly or EfCoreRelationalAssembly
            && assembly.PublicKeyToken.AsSpan().SequenceEqual<byte>([0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60]);
    }

    private static bool IsDomainLength(IOperation value, PersistenceModule module)
    {
        if (PersistenceOperations.UnwrapBuiltInConversions(value) is not IFieldReferenceOperation
            {
                Field: { Name: MaxLengthConstant, IsConst: true, DeclaredAccessibility: Accessibility.Public } field
            })
        {
            return false;
        }

        var moduleName = module.ModuleName;
        var separator = moduleName.LastIndexOf('.');
        var assembly = field.ContainingAssembly.Name;
        return assembly == moduleName + PersistenceConventions.DomainAssemblySuffix
            || (separator >= 0 && assembly.StartsWith(moduleName.Substring(0, separator + 1), StringComparison.Ordinal)
                && assembly.EndsWith(PersistenceConventions.DomainAssemblySuffix, StringComparison.Ordinal));
    }
}
