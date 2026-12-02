using System.Linq.Expressions;
using System.Reflection;

using PANiXiDA.Core.Domain.Enumerations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

/// <summary>
/// Associates a projected string code with a domain enumeration for generated sorting.
/// </summary>
/// <typeparam name="TReadModel">The projected read model type.</typeparam>
/// <typeparam name="TEnumeration">The concrete domain enumeration type.</typeparam>
public sealed class EnumerationSortMapping<TReadModel, TEnumeration>
    where TEnumeration : Enumeration<TEnumeration>
{
    private readonly Expression<Func<TReadModel, string?>> field;

    /// <summary>
    /// Creates a mapping from a public string property to a domain enumeration.
    /// </summary>
    /// <param name="field">Direct access to the projected code property.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="field"/> does not select a public string property directly.</exception>
    public EnumerationSortMapping(Expression<Func<TReadModel, string?>> field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (field.Body is not MemberExpression { Member: PropertyInfo { GetMethod.IsPublic: true } property } access
            || !IsDirectReceiver(access.Expression, field.Parameters[0]))
        {
            throw new ArgumentException("Select a public string property directly from the read model.", nameof(field));
        }

        this.field = field;
        FieldName = property.Name;
    }

    /// <summary>
    /// Gets the name of the projected code property.
    /// </summary>
    public string FieldName { get; }

    /// <summary>
    /// Creates the SQL-translatable ordering selectors used by generated sorting.
    /// </summary>
    /// <param name="values">The declared enumeration values.</param>
    /// <param name="displayName">Selects the display name of each value.</param>
    /// <param name="nullableProjection">Whether the read model can be null.</param>
    /// <returns>Position selectors for both directions and the code selector used to break ties.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="displayName"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="nullableProjection"/> is true for a non-nullable value type.</exception>
    public (
        Expression<Func<TReadModel, int>> Ascending,
        Expression<Func<TReadModel, int>> Descending,
        Expression<Func<TReadModel, string?>> Code)
        CreateSortKeys(IReadOnlyList<TEnumeration> values, Func<TEnumeration, string> displayName, bool nullableProjection)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(displayName);

        var projectionType = typeof(TReadModel);
        if (nullableProjection && projectionType.IsValueType && Nullable.GetUnderlyingType(projectionType) is null)
        {
            throw new ArgumentException("A nullable projection requires a reference or nullable value type.", nameof(nullableProjection));
        }

        var code = nullableProjection ? GuardNullProjection(field) : field;
        var ranks = values.GroupBy(value => value.Rank).OrderBy(group => group.Key is null);
        var ascending = CreatePositionSelector(code, ranks.ThenBy(group => group.Key), displayName, descending: false);
        var descending = CreatePositionSelector(code, ranks.ThenByDescending(group => group.Key), displayName, descending: true);
        return (ascending, descending, code);
    }

    private static bool IsDirectReceiver(Expression? receiver, ParameterExpression parameter)
    {
        return receiver == parameter
            || receiver is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: var owner }
            && owner == parameter && Nullable.GetUnderlyingType(parameter.Type) == receiver.Type;
    }

    private static Expression<Func<TReadModel, string?>> GuardNullProjection(Expression<Func<TReadModel, string?>> code)
    {
        var parameter = code.Parameters[0];
        var nullCode = Expression.Constant(null, typeof(string));
        Expression isNull = parameter.Type.IsValueType
            ? Expression.Not(Expression.Property(parameter, nameof(Nullable<int>.HasValue)))
            : Expression.ReferenceEqual(parameter, Expression.Constant(null, parameter.Type));

        return Expression.Lambda<Func<TReadModel, string?>>(Expression.Condition(isNull, nullCode, code.Body), parameter);
    }

    private static Expression<Func<TReadModel, int>> CreatePositionSelector(
        Expression<Func<TReadModel, string?>> code,
        IEnumerable<IGrouping<int?, TEnumeration>> ranks,
        Func<TEnumeration, string> displayName,
        bool descending)
    {
        var comparer = StringComparer.InvariantCultureIgnoreCase;
        Expression positionByCode = Expression.Constant(int.MaxValue);
        int position = 0;
        foreach (var rank in ranks)
        {
            var labels = rank.GroupBy(displayName, comparer);
            var orderedLabels = descending
                ? labels.OrderByDescending(label => label.Key, comparer)
                : labels.OrderBy(label => label.Key, comparer);

            foreach (var label in orderedLabels)
            {
                var key = Expression.Constant(position++);
                foreach (var value in label)
                {
                    positionByCode = Expression.Condition(
                        Expression.Equal(code.Body, Expression.Constant(value.Name)),
                        key,
                        positionByCode);
                }
            }
        }

        return Expression.Lambda<Func<TReadModel, int>>(positionByCode, code.Parameters);
    }
}
