using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed class QueryValue(PersistenceModule module, ITypeSymbol model, INamedTypeSymbol? repository)
{
    internal QueryEvidence Evaluate(IOperation? operation, QueryState state)
    {
        return operation switch
        {
            IAwaitOperation awaited => Evaluate(awaited.Operation, state),
            IConversionOperation conversion when conversion.OperatorMethod is null
                || PersistenceSymbols.IsDefinition(conversion.OperatorMethod.ContainingType, module.Type(PersistenceSymbols.GenericResult))
                => Evaluate(conversion.Operand, state),
            ILocalReferenceOperation local => state.Get(local.Local),
            IFlowCaptureReferenceOperation capture => state.Get(capture.Id),
            ISimpleAssignmentOperation assignment => Evaluate(assignment.Value, state),
            IInvocationOperation call => Invocation(call, state),
            IObjectCreationOperation creation => Creation(creation, state),
            IPropertyReferenceOperation property when IsValueProperty(property.Property)
                => Evaluate(property.Instance, state),
            IArrayCreationOperation { Initializer: { } initializer }
                => Collection(initializer.ElementValues, state),
            ICollectionExpressionOperation collection => Collection(collection.Elements, state),
            ISpreadOperation spread => Evaluate(spread.Operand, state),
            IConditionalOperation conditional => Evaluate(conditional.WhenTrue, state) & Evaluate(conditional.WhenFalse, state),
            ICoalesceOperation coalesce => Evaluate(coalesce.Value, state) & Evaluate(coalesce.WhenNull, state),
            IThrowOperation => QueryEvidence.Both,
            { ConstantValue: { HasValue: true, Value: null } } => QueryEvidence.Both,
            _ => QueryEvidence.None
        };
    }

    private QueryEvidence Collection(IEnumerable<IOperation> elements, QueryState state)
    {
        var values = elements.ToArray();
        if (values.Length == 0)
        {
            return QueryEvidence.Both;
        }

        if (values.Length == 1 && values[0] is ISpreadOperation spread)
        {
            return Evaluate(spread.Operand, state);
        }

        return values.All(value => Evaluate(value, state).HasFlag(QueryEvidence.Mapped))
            ? QueryEvidence.Mapped : QueryEvidence.None;
    }

    private QueryEvidence Creation(IObjectCreationOperation creation, QueryState state)
    {
        if (PersistenceSymbols.IsDefinition(creation.Type, module.Type("System.Threading.Tasks.ValueTask`1")))
        {
            return Evaluate(creation.Arguments.FirstOrDefault()?.Value, state);
        }

        var collection = creation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "collection");
        if (collection is not null
            && creation.Syntax is not BaseObjectCreationExpressionSyntax { Initializer.Expressions.Count: > 0 }
            && PersistenceSymbols.IsDefinition(creation.Type, module.Type("System.Collections.Generic.List`1")))
        {
            return Evaluate(collection.Value, state);
        }

        return QueryEvidence.None;
    }

    private QueryEvidence Invocation(IInvocationOperation call, QueryState state)
    {
        var method = call.TargetMethod;
        var type = method.ContainingType;
        var name = method.Name;
        if (IsRepositoryHelper(method))
        {
            var result = MatchesMapper(method.TypeArguments[1]) ? QueryEvidence.Mapped : QueryEvidence.None;
            if (name == "GetPagedResultAsync" && MatchesSorter(method.TypeArguments[2]))
            {
                result |= QueryEvidence.Sorted;
            }

            return result;
        }

        if (name == "ProjectTo" && MatchesMapper(type, method))
        {
            return QueryEvidence.Mapped;
        }

        if (name == "ApplySorting" && MatchesSorter(type, method))
        {
            return QueryEvidence.Sorted | Evaluate(Source(call), state);
        }

        if (IsPassThrough(method) || IsIterationMember(method))
        {
            return Evaluate(Source(call), state);
        }

        if (ReadQueries.IsPage(type, module) && name == "Create")
        {
            return Evaluate(call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "items")?.Value, state);
        }

        if (PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.Result))
            || PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.GenericResult)))
        {
            return name switch
            {
                "Success" => Evaluate(Source(call), state),
                "Failure" => QueryEvidence.Both,
                _ => QueryEvidence.None
            };
        }

        if (name == "Empty" && (ReadQueries.IsPage(type, module)
            || type.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.Enumerable"))))
        {
            return QueryEvidence.Both;
        }

        return QueryEvidence.None;
    }

    private bool IsPassThrough(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var name = method.Name;
        if (PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.Task")))
        {
            return name is "FromResult" or "ConfigureAwait";
        }

        if (PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.Task`1"))
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ValueTask`1")))
        {
            return name is "ConfigureAwait" or "AsTask";
        }

        if (PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.Enumerable"))
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.Queryable"))
            || PersistenceSymbols.IsDefinition(type, module.Type("System.Linq.AsyncEnumerable"))
            || PersistenceSymbols.IsDefinition(type, module.Type("Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions")))
        {
            return name is "ToListAsync" or "ToArrayAsync" or "ToList" or "ToArray" or "Where" or "Take" or "Skip"
                or "AsQueryable" or "AsAsyncEnumerable" or "ToAsyncEnumerable" or "AsEnumerable" or "FirstOrDefaultAsync"
                or "SingleOrDefaultAsync" or "FirstAsync" or "SingleAsync" or "First" or "FirstOrDefault" or "Single" or "SingleOrDefault";
        }

        return name == "ToArray" && PersistenceSymbols.IsDefinition(type, module.Type("System.Collections.Generic.List`1"));
    }

    private static IOperation? Source(IInvocationOperation call) =>
        call.Instance ?? call.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value;

    private bool IsValueProperty(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return IsIterationMember(property)
            || (property.Name == "Value" && PersistenceSymbols.IsDefinition(owner, module.Type(PersistenceSymbols.GenericResult)))
            || (property.Name == "Items" && ReadQueries.IsPage(owner, module))
            || (property.Name == "Result" && (PersistenceSymbols.IsDefinition(owner, module.Type("System.Threading.Tasks.Task`1"))
                || PersistenceSymbols.IsDefinition(owner, module.Type("System.Threading.Tasks.ValueTask`1"))));
    }

    private static bool IsIterationMember(ISymbol member)
    {
        if (member.Name is not ("GetEnumerator" or "GetAsyncEnumerator" or "Current"))
        {
            return false;
        }

        var type = member.ContainingType;
        return type.ContainingNamespace.ToDisplayString() is "System.Collections" or "System.Collections.Generic";
    }

    private bool IsRepositoryHelper(IMethodSymbol method)
    {
        if (repository is null || method.Name is not ("GetByIdAsync" or "GetPagedResultAsync")
            || method.TypeArguments.Length != (method.Name == "GetByIdAsync" ? 2 : 3)
            || !PersistenceSymbols.Equal(method.TypeArguments[0], model))
        {
            return false;
        }

        return PersistenceSymbols.Equal(method.ContainingType, repository);
    }

    private bool MatchesMapper(ITypeSymbol mapper, IMethodSymbol? method = null)
    {
        return repository is not null && Matches(mapper, PersistenceSymbols.Mapper, method, contract =>
            PersistenceSymbols.Equal(contract.TypeArguments[0], repository.TypeArguments[1])
            && PersistenceSymbols.Equal(contract.TypeArguments[1], repository.TypeArguments[2])
            && PersistenceSymbols.Equal(contract.TypeArguments[2], model));
    }

    private bool MatchesSorter(ITypeSymbol sorter, IMethodSymbol? method = null) =>
        Matches(sorter, PersistenceSymbols.Sorting, method, contract => PersistenceSymbols.Equal(contract.TypeArguments[0], model));

    private bool Matches(ITypeSymbol type, string metadataName, IMethodSymbol? method, Func<INamedTypeSymbol, bool> arguments)
    {
        var contracts = module.Contracts(type, metadataName);
        if (type is INamedTypeSymbol named && PersistenceSymbols.IsDefinition(named, module.Type(metadataName)))
        {
            contracts = contracts.Prepend(named);
        }

        return contracts.Any(contract => arguments(contract) && (method is null || PersistenceSymbols.Equal(contract, type)
            || contract.GetMembers(method.Name).Any(member => PersistenceSymbols.Equal(
                type.FindImplementationForInterfaceMember(member), method))));
    }
}
