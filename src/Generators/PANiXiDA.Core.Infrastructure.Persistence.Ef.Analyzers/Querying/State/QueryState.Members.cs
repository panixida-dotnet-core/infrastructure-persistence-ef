using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    internal void ForgetMemberValues(object instance)
    {
        foreach (var member in _values.Keys.OfType<ObjectMember>().Where(member => BelongsTo(member, instance)).ToArray())
        {
            _values.Remove(member);
        }

        static bool BelongsTo(ObjectMember member, object instance) => Equals(member.Instance, instance)
            || member.Instance is ObjectMember parent && BelongsTo(parent, instance);
    }

    internal void CopyMemberValues(IEnumerable<object> sources, object instance, QueryState? input = null, bool replaces = true,
        INamedTypeSymbol? declaringType = null)
    {
        input ??= this;
        var owners = sources.ToImmutableHashSet();
        var members = input._values.Keys.OfType<ObjectMember>()
            .Where(member => declaringType is null || SymbolEqualityComparer.Default.Equals(RootMemberType(member), declaringType.OriginalDefinition))
            .Select(member => (Source: member, Target: CopyMemberSlot(member, owners, instance)))
            .Where(member => member.Target.HasValue)
            .GroupBy(member => member.Target.GetValueOrDefault(), member => member.Source);
        var values = members.Select(group =>
        {
            var evidence = group.Aggregate(QueryGuarantees.Both, (known, member) => known & input.Get(member));
            var origins = group.SelectMany(member => input.GetOrigins(member)).ToImmutableHashSet();
            return (Target: group.Key, Evidence: group.Count() == owners.Count ? evidence : QueryGuarantees.None, Origins: origins);
        }).ToArray();

        if (replaces && declaringType is null)
        {
            ForgetMemberValues(instance);
        }

        foreach (var (Target, Evidence, Origins) in values)
        {
            Assign(Target, replaces ? Evidence : Get(Target) & Evidence,
                replaces ? Origins : GetOrigins(Target).Union(Origins));
        }
    }

    private static INamedTypeSymbol RootMemberType(ObjectMember member)
    {
        while (member.Instance is ObjectMember parent)
        {
            member = parent;
        }

        return member.Symbol.ContainingType!.OriginalDefinition;
    }

    private static ObjectMember? CopyMemberSlot(ObjectMember member, ImmutableHashSet<object> owners, object destination)
    {
        if (member.Instance is { } owner && owners.Contains(owner))
        {
            return new ObjectMember(destination, member.Symbol);
        }

        return member.Instance is ObjectMember parent && CopyMemberSlot(parent, owners, destination) is { } copied
            ? new ObjectMember(copied, member.Symbol) : null;
    }
}
