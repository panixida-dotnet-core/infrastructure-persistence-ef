using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ConfiguredTaskAwaiterMember = "ConfiguredTaskAwaiter";
    private const string ConfiguredValueTaskAwaiterMember = "ConfiguredValueTaskAwaiter";
    private const string OptionsParameter = "options";

    internal bool IsAwaiterAccess(IMethodSymbol method) =>
        (method.Name == nameof(System.Threading.Tasks.Task.GetAwaiter) && (IsAwaitable(method.ContainingType) || IsConfiguredAwaitable(method.ContainingType)))
        || (method.Name == nameof(System.Runtime.CompilerServices.TaskAwaiter.GetResult) && IsTaskAwaiter(method.ContainingType));

    internal AwaitExpressionInfo? CustomAwait(IAwaitOperation operation)
    {
        if (operation.Syntax is not AwaitExpressionSyntax syntax)
        {
            return null;
        }

        var binding = module.Compilation.GetSemanticModel(syntax.SyntaxTree).GetAwaitExpressionInfo(syntax);
        return binding.GetAwaiterMethod is { } method && !IsAwaiterAccess(method) ? binding : null;
    }

    internal IMethodSymbol? AwaitContinuation(ITypeSymbol awaiter)
    {
        if (awaiter is not INamedTypeSymbol named)
        {
            return null;
        }

        var critical = module.Type(QueryMetadataNames.ICriticalNotifyCompletion);
        var unsafeRegistration = named.AllInterfaces.Any(contract => PersistenceSymbols.IsDefinition(contract, critical));
        var notification = unsafeRegistration ? critical : module.Type(QueryMetadataNames.INotifyCompletion);
        var member = InterfaceMethod(notification, unsafeRegistration ? nameof(System.Runtime.CompilerServices.TaskAwaiter.UnsafeOnCompleted) : nameof(System.Runtime.CompilerServices.TaskAwaiter.OnCompleted));
        return VirtualImplementation(named, member);
    }

    private bool IsTaskAwaiter(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.TaskAwaiter))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericTaskAwaiter))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ValueTaskAwaiter))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericValueTaskAwaiter))
        || (type.Name is ConfiguredTaskAwaiterMember or ConfiguredValueTaskAwaiterMember && IsConfiguredAwaitable(type.ContainingType));

    private bool IsConfiguredAwaitable(INamedTypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ConfiguredTaskAwaitable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericConfiguredTaskAwaitable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ConfiguredValueTaskAwaitable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericConfiguredValueTaskAwaitable));

    internal bool IsAwaited(IInvocationOperation call)
    {
        IOperation current = call;
        while (current.Parent is { } parent)
        {
            switch (parent)
            {
                case IAwaitOperation:
                    return true;
                case IConversionOperation { OperatorMethod: null }:
                    current = parent;
                    break;
                case IInvocationOperation wrapper when IsAwaitable(wrapper.TargetMethod.ContainingType)
                    && wrapper.TargetMethod.Name is nameof(System.Threading.Tasks.Task.ConfigureAwait) or QueryMemberNames.AsTask:
                    if (MaySuppressTaskExceptions(new InvocationTarget(wrapper)))
                    {
                        return false;
                    }

                    current = parent;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    internal bool MaySuppressTaskExceptions(IOperation operation, QueryState state) => Origins(operation, state)
        .OfType<IInvocationOperation>().Any(call => MaySuppressTaskExceptions(new InvocationTarget(call)));

    private bool MaySuppressTaskExceptions(InvocationTarget call)
    {
        if (call.Method.Name != nameof(System.Threading.Tasks.Task.ConfigureAwait) || !PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(QueryMetadataNames.Task)))
        {
            return false;
        }

        return call.Argument(OptionsParameter) is { Parameter.Type: INamedTypeSymbol type } argument
            && PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ConfigureAwaitOptions))
            && (PersistenceOperations.ConstantValue(argument.Value) is not int flags || (flags & SuppressTaskExceptionsFlag) != 0);
    }
}
