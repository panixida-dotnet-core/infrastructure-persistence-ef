using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{


    private const string ConfiguredAsyncEnumerable = "System.Runtime.CompilerServices.ConfiguredCancelableAsyncEnumerable`1";

    private const int SuppressTaskExceptionsFlag = 2;

    private bool IsValueTask(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericValueTask));

    private bool IsTaskValueTaskWrapper(IObjectCreationOperation creation) =>
        PersistenceSymbols.IsDefinition(creation.Type, module.Type(QueryMetadataNames.ValueTask))
        && creation.Arguments.Length == 1
        && PersistenceSymbols.IsDefinition(creation.Arguments[0].Parameter!.Type, module.Type(QueryMetadataNames.Task));

    private bool IsAwaitable(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Task))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ValueTask))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericTask))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericValueTask));

    internal IEnumerable<IOperation> AwaitableOrigins(IOperation operation, QueryState state) =>
        InputOrigins(operation, state).Where(IsTaskExpression);

    internal bool IsTaskExpression(IOperation? operation) => operation?.Type is INamedTypeSymbol type && IsAwaitable(type);

    internal bool IsWhenAll(IMethodSymbol method) => method.IsStatic && method.Name == nameof(System.Threading.Tasks.Task.WhenAll)
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Task));

    internal bool IsWaitAll(IMethodSymbol method) => method.IsStatic && method.Name == nameof(System.Threading.Tasks.Task.WaitAll) && method.ReturnsVoid
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Task));

    internal bool IsTaskContinuation(IMethodSymbol method) => !method.IsStatic && method.Name == nameof(System.Threading.Tasks.Task.ContinueWith)
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Task))
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.GenericTask)));

    internal bool IsTaskFactoryStart(IMethodSymbol method) => !method.IsStatic && method.Name == nameof(System.Threading.Tasks.TaskFactory.StartNew)
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.TaskFactory))
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.GenericTaskFactory)));

    internal bool RunsCallbackAsTask(IMethodSymbol method) =>
        (method is { Name: nameof(System.Threading.Tasks.Task.Run), IsStatic: true }
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Task)))
        || IsTaskContinuation(method) || IsTaskFactoryStart(method);

    internal bool HasTaskCallbackResult(IMethodSymbol method) => RunsCallbackAsTask(method)
        && PersistenceSymbols.IsDefinition(method.ReturnType, module.Type(QueryMetadataNames.GenericTask));

    internal bool IsTaskResult(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return property.Name == nameof(System.Threading.Tasks.Task<>.Result) && (PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.GenericTask))
            || PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.GenericValueTask)));
    }

    internal IOperation? TaskCompletionSource(InvocationTarget call)
    {
        var method = call.Method;
        return ((method.Name == nameof(System.Runtime.CompilerServices.TaskAwaiter.GetResult) && IsTaskAwaiter(method.ContainingType))
            || (method is { Name: nameof(System.Threading.Tasks.Task.Wait), ReturnsVoid: true }
                && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Task))))
            ? call.Receiver : null;
    }
}
