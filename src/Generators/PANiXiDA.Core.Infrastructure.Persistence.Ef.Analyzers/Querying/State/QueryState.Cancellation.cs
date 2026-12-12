using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    private static readonly ImmutableDictionary<IOperation, ImmutableDictionary<IOperation, CancellationRegistration>> EmptyCancellationRegistrations =
        ImmutableDictionary<IOperation, ImmutableDictionary<IOperation, CancellationRegistration>>.Empty;

    private ImmutableDictionary<IOperation, ImmutableDictionary<IOperation, CancellationRegistration>> _cancellationRegistrations =
        EmptyCancellationRegistrations;

    internal bool HasCancellationRegistrations => !_cancellationRegistrations.IsEmpty;

    internal void InitializeCancellationSource(IOperation source)
    {
        Forget(new CanceledSource(source));
        if (source is IObjectCreationOperation { Arguments.IsEmpty: true })
        {
            Assign(new ActiveSource(source), QueryGuarantees.Both, []);
        }

        _cancellationRegistrations = _cancellationRegistrations.Remove(source);
    }

    internal bool IsCancellationRequested(IOperation source) => Get(new CanceledSource(source)) == QueryGuarantees.Both;

    internal bool IsKnownActive(IOperation source) => Get(new ActiveSource(source)) == QueryGuarantees.Both;

    internal void MarkCancellationRequested(IOperation source)
    {
        Forget(new ActiveSource(source));
        Assign(new CanceledSource(source), QueryGuarantees.Both, []);
    }

    internal void RetainCancellationRegistration(IOperation source, IOperation operation,
        ImmutableHashSet<IOperation> targets, ImmutableArray<QueryValue.CallbackArgument> arguments, bool optional, IOperation? linkedSource = null)
    {
        var registrations = Registrations(source);
        var order = registrations.Values.Select(registration => registration.Order).DefaultIfEmpty(-1).Max() + 1;
        var attributes = optional ? CancellationRegistrationAttributes.Optional : CancellationRegistrationAttributes.None;
        var registration = new CancellationRegistration(targets, arguments, order, attributes, linkedSource);
        _cancellationRegistrations = _cancellationRegistrations.SetItem(source, registrations.SetItem(operation,
            registrations.TryGetValue(operation, out var previous) ? previous.Merge(registration, CancellationRegistrationAttributes.Repeated) : registration));
    }

    internal IEnumerable<CancellationRegistration> TakeCancellationRegistrations(IOperation source)
    {
        if (IsCancellationRequested(source))
        {
            yield break;
        }

        MarkCancellationRequested(source);
        var pending = Registrations(source).OrderByDescending(pair => pair.Value.Order)
            .ThenByDescending(pair => pair.Key.Syntax.SpanStart)
            .Select(pair => pair.Key);
        foreach (var operation in pending)
        {
            var current = Registrations(source);
            if (current.TryGetValue(operation, out var registration))
            {
                SetRegistrations(source, current.Remove(operation));
                yield return registration;
            }
        }
    }

    internal void ReleaseCancellationRegistration(IOperation operation)
    {
        foreach (var pair in _cancellationRegistrations)
        {
            if (!pair.Value.TryGetValue(operation, out var registration))
            {
                continue;
            }

            var remaining = registration.Repeated
                ? pair.Value.SetItem(operation, registration.AsOptional()) : pair.Value.Remove(operation);
            SetRegistrations(pair.Key, remaining);
        }
    }

    internal bool HasCancellationRegistration(IOperation operation) =>
        _cancellationRegistrations.Values.Any(registrations => registrations.ContainsKey(operation));

    private ImmutableDictionary<IOperation, CancellationRegistration> Registrations(IOperation source) =>
        _cancellationRegistrations.TryGetValue(source, out var registrations)
            ? registrations : ImmutableDictionary<IOperation, CancellationRegistration>.Empty;

    private void SetRegistrations(IOperation source, ImmutableDictionary<IOperation, CancellationRegistration> registrations) =>
        _cancellationRegistrations = registrations.IsEmpty
            ? _cancellationRegistrations.Remove(source) : _cancellationRegistrations.SetItem(source, registrations);

    private void MergeCancellationRegistrations(QueryState other)
    {
        if (_cancellationRegistrations == other._cancellationRegistrations)
        {
            return;
        }

        foreach (var source in _cancellationRegistrations.Keys.Union(other._cancellationRegistrations.Keys))
        {
            var current = Registrations(source);
            var alternative = other.Registrations(source);
            var optional = current.Where(pair => !alternative.ContainsKey(pair.Key))
                .Concat(alternative.Where(pair => !current.ContainsKey(pair.Key)))
                .ToImmutableDictionary(pair => pair.Key, pair => pair.Value.AsOptional());
            var common = current.Keys.Intersect(alternative.Keys)
                .Select(operation => new KeyValuePair<IOperation, CancellationRegistration>(operation, current[operation].Merge(alternative[operation])));
            _cancellationRegistrations = _cancellationRegistrations.SetItem(source, optional.AddRange(common));
        }
    }

    private static bool SameCancellationRegistrations(ImmutableDictionary<IOperation, CancellationRegistration> first,
        ImmutableDictionary<IOperation, CancellationRegistration> second) =>
        SameEntries(first, second, static (left, right) => left.SameAs(right));

    private readonly struct ActiveSource(IOperation source)
    {
        internal IOperation Source { get; } = source;
    }

    private readonly struct CanceledSource(IOperation source)
    {
        internal IOperation Source { get; } = source;
    }
}
