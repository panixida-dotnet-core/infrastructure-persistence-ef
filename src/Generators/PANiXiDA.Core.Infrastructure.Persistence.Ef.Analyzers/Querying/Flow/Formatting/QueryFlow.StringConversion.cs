using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyStringConversion(IOperation call, IOperation operand, QueryState state, QueryState? exceptional,
        bool formatting = false, bool allowsSpan = true, IOperation? provider = null)
    {
        var value = PersistenceOperations.UnwrapBuiltInConversions(operand)!;
        if (value.Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array or SpecialType.System_String }
            || PersistenceOperations.IsNullConstant(value))
        {
            return;
        }

        var type = evaluator.ExactReceiverType(operand, state);
        if (type is { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            if (HasNullValue(operand, state))
            {
                return;
            }

            type = evaluator.ResolveTypeParameter(nullable.TypeArguments[0]) as INamedTypeSymbol;
        }

        if (type is { IsTupleType: true } tuple)
        {
            ApplyTuplePrinting(tuple, call, operand, state, exceptional, operand != value ? value : null);
            return;
        }

        if (type is not null && (formatting ? evaluator.FormattingMethod(type, allowsSpan) : evaluator.ObjectToString(type)) is { } implementation
            && ApplyStringConversionMethod(type, implementation, call, operand, state, exceptional, provider))
        {
            return;
        }

        InvalidateExposedValue(operand, state, value.Type);
    }

    private bool ApplyStringConversionMethod(INamedTypeSymbol type, IMethodSymbol implementation, IOperation call, IOperation operand,
        QueryState state, QueryState? exceptional, IOperation? provider)
    {
        if (implementation.IsImplicitlyDeclared || implementation.ContainingType.SpecialType == SpecialType.System_Object)
        {
            if (implementation.IsImplicitlyDeclared && implementation.Name == nameof(object.ToString) && type.IsRecord)
            {
                ApplySynthesizedRecordPrinting(type, call, operand, state, exceptional);
            }

            return true;
        }

        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            && AnalyzeMethodEffects(body, method, call, state,
                inputs: new FunctionInputs(receiver: operand, constructedMethod: implementation, valueArguments: provider is not null && !method.Parameters.IsEmpty ? [provider] : [], bindArguments: false),
                exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
            return true;
        }

        return false;
    }

    private void ApplyTuplePrinting(INamedTypeSymbol type, IOperation call, IOperation tuples, QueryState state, QueryState? exceptional,
        IOperation? operand = null)
    {
        for (var index = 0; index < type.TupleElements.Length; index++)
        {
            if (TryTupleElement(tuples, index, state, out _, out var origins) || TryTupleElement(operand, index, state, out _, out origins))
            {
                ApplyPrintedValues(call, origins, state, exceptional, type.TupleElements[index].Type);
            }
        }
    }

    private void ApplySynthesizedRecordPrinting(INamedTypeSymbol type, IOperation call, IOperation receiver,
        QueryState state, QueryState? exceptional, QueryValue.CallbackArgument? element = null)
    {
        if (!functions.ActivePrintedRecords.Add(receiver))
        {
            return;
        }

        try
        {
            ApplyRecordPrinting(type, type, call, receiver, state, exceptional, element);
        }
        finally
        {
            functions.ActivePrintedRecords.Remove(receiver);
        }
    }

    private void ApplyRecordPrinting(INamedTypeSymbol type, INamedTypeSymbol actualType, IOperation call, IOperation receiver,
        QueryState state, QueryState? exceptional, QueryValue.CallbackArgument? element)
    {
        if (evaluator.RecordPrintMembers(type) is not { } print)
        {
            return;
        }

        if (!print.IsImplicitlyDeclared)
        {
            ApplyPrinter(print, call, receiver, state, exceptional, element, captureValue: false);
            return;
        }

        var parent = type.BaseType!;
        if (parent.IsRecord)
        {
            ApplyRecordPrinting(parent, actualType, call, receiver, state, exceptional, element);
        }

        foreach (var member in type.GetMembers())
        {
            var values = member switch
            {
                IFieldSymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } field => StoredValues(field),
                IPropertySymbol { IsStatic: false, IsIndexer: false, IsOverride: false, DeclaredAccessibility: Accessibility.Public, GetMethod: { } getter }
                    => ReadProperty(getter),
                _ => []
            };
            ApplyPrintedValues(call, values, state, exceptional);
        }

        ImmutableHashSet<IOperation> StoredValues(ISymbol member) =>
            [.. RecordMemberSlots(receiver, member, state).SelectMany(slot => state.GetOrigins(slot))];

        ImmutableHashSet<IOperation> ReadProperty(IMethodSymbol getter)
        {
            var implementation = QueryValue.VirtualImplementation(actualType, getter)!;
            return implementation.AssociatedSymbol is IPropertySymbol property && QueryValue.IsAutoProperty(property)
                ? StoredValues(property) : ApplyPrinter(implementation, call, receiver, state, exceptional, element, captureValue: true);
        }

    }

    private ImmutableHashSet<IOperation> ApplyPrinter(IMethodSymbol implementation, IOperation call, IOperation receiver, QueryState state,
        QueryState? exceptional, QueryValue.CallbackArgument? element, bool captureValue)
    {
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            var token = captureValue ? body.OriginalOperation : call;
            var callback = new Callback([], enumeratesResult: false, returnsResult: captureValue, binding: (null, element));
            if (AnalyzeFunction(body, method, token, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional)) is { } result)
            {
                var values = captureValue ? result.GetOrigins(token) : [];
                if (captureValue)
                {
                    result.Forget(token);
                }

                state.ReplaceWith(result);
                return values;
            }
        }
        else
        {
            InvalidateExposedValue(receiver, state);
        }

        return [];
    }

    private void ApplyPrintedValues(IOperation call, ImmutableHashSet<IOperation> values, QueryState state, QueryState? exceptional,
        ITypeSymbol? printedType = null)
    {
        if (Merge(values.Select(value =>
            {
                var path = state.Copy();
                var originType = PersistenceOperations.ArgumentValue(value).Type;
                if (printedType is not null && !evaluator.IsCollectionType(printedType) && evaluator.IsCollectionType(originType))
                {
                    ApplyEnumeratedStringValue(call, value, printedType, path, exceptional);
                }
                else
                {
                    ApplyStringConversion(call, value, path, exceptional);
                }

                return path;
            })) is { } formatted)
        {
            state.ReplaceWith(formatted);
        }
    }
}
