using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    [Flags]
    internal enum CancellationRegistrationFlags
    {
        None = 0,
        Optional = 1,
        Repeated = 2
    }

    internal readonly struct CancellationRegistration(ImmutableHashSet<IOperation> targets,
        ImmutableArray<QueryValue.CallbackArgument> arguments, int order, CancellationRegistrationFlags flags,
        IOperation? linkedSource)
    {
        internal ImmutableHashSet<IOperation> Targets { get; } = targets;
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal int Order { get; } = order;
        internal bool Optional => (Flags & CancellationRegistrationFlags.Optional) != 0;
        internal bool Repeated => (Flags & CancellationRegistrationFlags.Repeated) != 0;
        internal IOperation? LinkedSource { get; } = linkedSource;

        private CancellationRegistrationFlags Flags { get; } = flags;

        internal CancellationRegistration AsOptional() =>
            new(Targets, Arguments, Order, Flags | CancellationRegistrationFlags.Optional, LinkedSource);

        internal CancellationRegistration Merge(CancellationRegistration other, CancellationRegistrationFlags additional = CancellationRegistrationFlags.None) =>
            new(Targets.Union(other.Targets),
                [.. Arguments.Zip(other.Arguments, (left, right) =>
                    new QueryValue.CallbackArgument(left.Evidence & right.Evidence, left.Origins.Union(right.Origins)))],
                Math.Min(Order, other.Order), Flags | other.Flags | additional, LinkedSource);

        internal bool SameAs(CancellationRegistration other) =>
            Order == other.Order && Flags == other.Flags && Targets.SetEquals(other.Targets)
            && Arguments.Length == other.Arguments.Length
            && Arguments.Zip(other.Arguments, (left, right) =>
                left.Origins.SetEquals(right.Origins) && left.Evidence == right.Evidence).All(equal => equal);
    }
}
