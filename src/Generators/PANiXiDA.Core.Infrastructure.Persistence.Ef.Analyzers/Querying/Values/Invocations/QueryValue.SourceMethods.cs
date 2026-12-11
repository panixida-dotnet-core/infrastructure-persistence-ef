using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private static readonly ImmutableHashSet<MethodKind> s_analyzableMethodKinds =
    [
        MethodKind.Ordinary, MethodKind.Constructor, MethodKind.StaticConstructor, MethodKind.PropertyGet, MethodKind.PropertySet,
        MethodKind.EventAdd, MethodKind.EventRemove, MethodKind.Conversion, MethodKind.UserDefinedOperator, MethodKind.ExplicitInterfaceImplementation
    ];

    private bool IsAnalyzedCall(IInvocationOperation call) =>
        call.TargetMethod.MethodKind is MethodKind.LocalFunction or MethodKind.DelegateInvoke
        || IsDisposal(call.TargetMethod) || SourceHelper(call.TargetMethod, dispatchResolved: !call.IsVirtual) is not null;

    internal bool IsDisposal(IMethodSymbol method) => method.Parameters.IsEmpty && method.Name switch
    {
        nameof(System.IDisposable.Dispose) => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.IDisposable)),
        QueryMemberNames.DisposeAsync => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.IAsyncDisposable)),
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
            || (method.Name == PersistenceMemberNames.ProjectTo && MatchesMapper(method.ContainingType, method))
            || (method.Name == PersistenceMemberNames.ApplySorting && MatchesSorter(method.ContainingType, method)))
        {
            return null;
        }

        return implementation;
    }

    internal static bool DispatchesVirtually(IMethodSymbol? method) => method is { IsSealed: false }
        && (method.IsVirtual || method.IsOverride || method.IsAbstract);

    internal bool CatchesAllExceptions(ITypeSymbol? type) => type is null or { SpecialType: SpecialType.System_Object }
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Exception));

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
}
