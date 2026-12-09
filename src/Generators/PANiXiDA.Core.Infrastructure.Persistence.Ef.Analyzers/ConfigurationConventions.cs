using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal static class ConfigurationConventions
{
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
        if (assembly.Name is not ("Microsoft.EntityFrameworkCore" or "Microsoft.EntityFrameworkCore.Relational")
            || !assembly.PublicKeyToken.AsSpan().SequenceEqual<byte>([0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60]))
        {
            return;
        }

        var configuration = context.ContainingSymbol.ContainingType;
        if (configuration is not { TypeKind: TypeKind.Class, IsAbstract: false }
            || !module.Contracts(configuration, PersistenceSymbols.Configuration).Any())
        {
            return;
        }

        if (method.Name is "ToTable" or "ToView" or "HasColumnName")
        {
            CheckStoreName(context, module, configuration, call, method.Name);
            return;
        }

        if (method.Name == "HasMaxLength")
        {
            var length = call.Arguments.First(argument => argument.Parameter!.Name == "maxLength");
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
            && argument.Parameter!.Name == "name" && !PersistenceOperations.IsNullConstant(argument.Value)))
        {
            var rule = module.BaseType(configuration, PersistenceSymbols.AuditableConfiguration) is null
                ? PersistenceRules.StoreName : PersistenceRules.AuditableStoreName;
            context.ReportDiagnostic(Diagnostic.Create(rule, call.Syntax.GetLocation(),
                $"'{configuration.Name}' explicitly sets a store name with '{method}'."));
        }
    }

    private static bool IsDomainLength(IOperation value, PersistenceModule module)
    {
        if (PersistenceOperations.UnwrapBuiltInConversions(value) is not IFieldReferenceOperation
            {
                Field: { Name: "MaxLength", IsConst: true, DeclaredAccessibility: Accessibility.Public } field
            })
        {
            return false;
        }

        var moduleName = module.ModuleName;
        var separator = moduleName.LastIndexOf('.');
        var assembly = field.ContainingAssembly.Name;
        return assembly == moduleName + PersistenceSymbols.Domain
            || (separator >= 0 && assembly.StartsWith(moduleName.Substring(0, separator + 1), StringComparison.Ordinal)
                && assembly.EndsWith(PersistenceSymbols.Domain, StringComparison.Ordinal));
    }
}
