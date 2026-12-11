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
    private const string StoreNameParameter = "name";
    private const string MaxLengthConstant = "MaxLength";

    internal static void Analyze(OperationAnalysisContext context, PersistenceModule module)
    {
        var call = (IInvocationOperation)context.Operation;
        var tree = call.Syntax.SyntaxTree;
        if (!module.Options.Enabled(tree, PersistenceOptions.Mapping) || !module.Options.IsAuthorSource(tree))
        {
            return;
        }

        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        var assembly = method.ContainingAssembly.Identity;
        if (assembly.Name is not (EfCoreAssembly or EfCoreRelationalAssembly)
            || !assembly.PublicKeyToken.AsSpan().SequenceEqual<byte>([0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60]))
        {
            return;
        }

        var configuration = context.ContainingSymbol.ContainingType;
        if (configuration is not { TypeKind: TypeKind.Class, IsAbstract: false }
            || !module.Contracts(configuration, PersistenceMetadataNames.Configuration).Any())
        {
            return;
        }

        if (method.Name is ToTableMethod or ToViewMethod or HasColumnNameMethod)
        {
            CheckStoreName(context, module, configuration, call, method.Name);
            return;
        }

        if (method.Name == HasMaxLengthMethod)
        {
            var length = call.Arguments.First(argument => argument.Parameter!.Name == MaxLengthParameter);
            if (!IsDomainLength(length.Value, module))
            {
                context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.MaximumLength, length.Syntax.GetLocation(),
                    $"'{configuration.Name}' must pass a public domain 'MaxLength' constant to 'HasMaxLength'."));
            }
        }
    }

    private static void CheckStoreName(OperationAnalysisContext context, PersistenceModule module, INamedTypeSymbol configuration,
        IInvocationOperation call, string method)
    {
        if (call.Arguments.Any(argument => !argument.IsImplicit
            && argument.Parameter!.Name == StoreNameParameter && !PersistenceOperations.IsNullConstant(argument.Value)))
        {
            var rule = module.BaseType(configuration, PersistenceMetadataNames.AuditableConfiguration) is null
                ? PersistenceRules.StoreName : PersistenceRules.AuditableStoreName;
            context.ReportDiagnostic(Diagnostic.Create(rule, call.Syntax.GetLocation(),
                $"'{configuration.Name}' explicitly sets a store name with '{method}'."));
        }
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
