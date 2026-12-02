using System.Linq.Expressions;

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
    private static readonly Expression<Func<string?, string, bool>> CompareCodes = static (code, name) => string.Equals(code, name);

    /// <summary>
    /// Declares a mapping from a public string property to a domain enumeration for the source generator.
    /// </summary>
    /// <param name="field">A lambda that directly selects the projected code property. The generator validates this lambda at build time.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public EnumerationSortMapping(Func<TReadModel, string?> field)
    {
        ArgumentNullException.ThrowIfNull(field);
    }

    /// <summary>
    /// Creates the SQL-translatable ordering selectors used by generated sorting.
    /// </summary>
    /// <param name="code">The generated code selector, including a null guard if the projection is nullable.</param>
    /// <param name="values">The declared enumeration values.</param>
    /// <param name="displayName">Selects the display name of each value.</param>
    /// <returns>Position selectors for both directions and the code selector used to break ties.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="code"/>, <paramref name="values"/> or <paramref name="displayName"/> is null.</exception>
    public (
        Expression<Func<TReadModel, int>> Ascending,
        Expression<Func<TReadModel, int>> Descending,
        Expression<Func<TReadModel, string?>> Code)
        CreateSortKeys(Expression<Func<TReadModel, string?>> code, IReadOnlyList<TEnumeration> values, Func<TEnumeration, string> displayName)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(displayName);

        var ranks = values.GroupBy(value => value.Rank).OrderBy(group => group.Key is null);
        var ascending = CreatePositionSelector(code, ranks.ThenBy(group => group.Key), displayName, descending: false);
        var descending = CreatePositionSelector(code, ranks.ThenByDescending(group => group.Key), displayName, descending: true);
        return (ascending, descending, code);
    }

    private static Expression<Func<TReadModel, int>> CreatePositionSelector(
        Expression<Func<TReadModel, string?>> code,
        IEnumerable<IGrouping<int?, TEnumeration>> ranks,
        Func<TEnumeration, string> displayName,
        bool descending)
    {
        var comparer = StringComparer.InvariantCultureIgnoreCase;
        // EF can simplify the code selector's projection guard inside a method call in a CASE condition.
        var codeEquality = (MethodCallExpression)CompareCodes.Body;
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
                        codeEquality.Update(null, [code.Body, Expression.Constant(value.Name, typeof(string))]),
                        key,
                        positionByCode);
                }
            }
        }

        return Expression.Lambda<Func<TReadModel, int>>(positionByCode, code.Parameters);
    }
}
