using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private QueryState? AnalyzeConstructorWithoutBody(IMethodSymbol method, IMethodSymbol constructedMethod, IOperation call,
        IOperation receiver, QueryState state, QueryState? exceptional)
    {
        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = state.Copy();
            foreach (var (parameter, argument) in BoundArguments(method, call))
            {
                Assign(entry, parameter, argument);
                if (UsesValueMemberStorage(parameter.Type))
                {
                    entry.CopyMemberValues([argument], parameter, state);
                }
            }

            var instance = new QueryValue.CallbackArgument(evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
            AssignPositionalProperties(method, instance.Origins, entry);
            var bound = evaluator.WithMethodBinding(constructedMethod);
            for (var type = method.ContainingType; type is not null; type = type.BaseType)
            {
                ApplyTypeInitializer(type, entry, exceptional);
                if (AnalyzeInstanceInitializers(type, bound, entry, instance, exceptional) is not { } initialized)
                {
                    return null;
                }

                entry = initialized;
                var baseConstructor = type.BaseType?.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.IsEmpty);
                if (bound.SourceHelper(baseConstructor) is not { } baseMethod)
                {
                    break;
                }

                if (SourceHelperGraph(baseMethod) is { } baseBody)
                {
                    ApplyTypeInitializer(baseConstructor!.ContainingType, entry, exceptional);
                    return AnalyzeFunction(baseBody, baseMethod, call, entry,
                        inputs: new FunctionInputs(receiver: receiver, constructedMethod: baseConstructor, bindArguments: false),
                        effects: new FunctionEffects(exceptional: exceptional));
                }
            }

            return entry;
        }
        finally
        {
            functions.Active.Remove(method);
        }
    }

    private void AssignPositionalProperties(IMethodSymbol constructor, ImmutableHashSet<IOperation> instances, QueryState entry)
    {
        if (constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not RecordDeclarationSyntax { ParameterList: not null })
        {
            return;
        }

        foreach (var parameter in constructor.Parameters)
        {
            var property = constructor.ContainingType.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault(member =>
                member.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax(cancellationToken) is ParameterSyntax));
            if (property is null)
            {
                continue;
            }

            foreach (var instance in instances)
            {
                var slot = new ObjectMember(instance, property.OriginalDefinition);
                entry.Assign(slot, entry.Get(parameter), entry.GetOrigins(parameter));
                if (UsesValueMemberStorage(property.Type))
                {
                    entry.CopyMemberValues([parameter], slot);
                }
            }
        }
    }

    private QueryState? AnalyzeDefaultConstruction(INamedTypeSymbol type, IOperation creation, QueryState state, QueryState? exceptional,
        bool includeEscapedEffects = true)
    {
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.IsEmpty
            && candidate.DeclaredAccessibility == Accessibility.Public);
        if (constructor is null || (type.IsValueType && constructor.IsImplicitlyDeclared))
        {
            return state;
        }

        ApplyTypeInitializer(type, state, exceptional);
        return evaluator.SourceHelper(constructor) is { } method
            ? AnalyzeSourceHelper(method, creation, state,
                inputs: new FunctionInputs(receiver: creation, constructedMethod: constructor, bindArguments: false),
                exceptional: exceptional, includeEscapedEffects: includeEscapedEffects)
            : state;
    }

    private QueryState? AnalyzeInstanceInitializers(INamedTypeSymbol type, QueryValue bound, QueryState entry,
        QueryValue.CallbackArgument receiver, QueryState? exceptional)
    {
        if (!functions.Initializers.TryGetValue(type, out var initializers))
        {
            initializers = [.. bound.MemberInitializers(type, isStatic: false, cancellationToken)];
            functions.Initializers.Add(type, initializers);
        }

        return AnalyzeInitializers(initializers, bound, entry, exceptional, receiver);
    }

    private QueryState? AnalyzeInitializers(ImmutableArray<ControlFlowGraph> initializers, QueryValue bound, QueryState entry,
        QueryState? exceptional, QueryValue.CallbackArgument? receiver = null)
    {
        foreach (var initializer in initializers)
        {
            if (receiver is { } instance)
            {
                entry.AssignReceiver(initializer, instance.Evidence, instance.Origins);
            }

            var result = new QueryFlow(initializer, bound, functions, cancellationToken)
                .AnalyzeRegion(initializer.Root, entry, options: new RegionOptions(captureExceptions: exceptional is not null));
            if (result.EscapedException is { } escaped)
            {
                exceptional!.Intersect(escaped);
            }

            if (result.Completed is not { } completed)
            {
                return null;
            }

            entry = completed;
        }

        return entry;
    }
}
