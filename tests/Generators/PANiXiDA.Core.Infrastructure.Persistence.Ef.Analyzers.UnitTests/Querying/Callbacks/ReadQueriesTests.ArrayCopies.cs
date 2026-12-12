namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Invocations use the delegates copied into an array at the selected offsets")]
    [InlineData("Array.Copy(replacements, actions, 1); actions[0]();", "PEF021")]
    [InlineData("Array.Copy(replacements, actions, 0); actions[0]();", "")]
    [InlineData("Array.Copy(replacements, actions, 1L); actions[0]();", "PEF021")]
    [InlineData("Array.Copy(replacements, 0, actions, 1, 1); actions[0]();", "")]
    [InlineData("Array.Copy(replacements, 0L, actions, 1L, 1L); actions[1]();", "PEF021")]
    [InlineData("Array.Copy(replacements, 1, actions, 0, 1); actions[0]();", "")]
    [InlineData("Array.Copy(actions, replacements, 1); replacements[0]();", "")]
    [InlineData("Array.ConstrainedCopy(replacements, 0, actions, 1, 1); actions[1]();", "PEF021")]
    [InlineData("Array.Copy(replacements, 0, replacements, 1, 2); replacements[2]();", "")]
    [InlineData("Array.Copy(replacements, 1, replacements, 0, 2); replacements[1]();", "PEF021")]
    [InlineData("var alias = actions; Array.Copy(replacements, alias, 1); actions[0]();", "PEF021")]
    [InlineData("Array.Copy(replacements, actions, count); actions[0]();", "PEF021")]
    [InlineData("Array.Copy(replacements, count, actions, 0, 1); actions[0]();", "PEF021")]
    [InlineData("Array.Copy(replacements, 0, actions, count, 1); actions[1]();", "PEF021")]
    [InlineData("Array.Copy(actions, count, replacements, 0, 1); replacements[0]();", "")]
    [InlineData("var alias = choice ? actions : replacements; Array.Copy(actions, alias, 1); replacements[0]();", "PEF021")]
    [InlineData("var alias = choice ? actions : replacements; Array.Copy(alias, actions, 1); actions[0]();", "PEF021")]
    [InlineData("actions[count] = replacements[0]; Array.Copy(actions, replacements, 1); replacements[0]();", "PEF021")]
    [InlineData("actions[count] = replacements[0]; Array.Copy(replacements, 1, actions, 0, 1); actions[1]();", "PEF021")]
    [InlineData("Action[] copy = [() => { }]; copy.CopyTo(replacements, 1); replacements[0]();", "PEF021")]
    [InlineData("Action[] copy = [change]; copy.CopyTo(actions, 1); actions[1]();", "PEF021")]
    [InlineData("Action[] copy = [() => { }]; var alias = choice ? copy : replacements; alias.CopyTo(actions, 0); actions[2]();", "PEF021")]
    [InlineData("replacements.CopyTo(actions, 0); actions[0]();", "PEF021")]
    [InlineData("actions.CopyTo(replacements, 0); replacements[0]();", "")]
    public Task ArrayDelegateCopies(string statements, string expected)
    {
        return AnalyzeAsync($$"""
            public HeroReadModel[] Read(int count, bool choice)
            {
                var query = {{Sorted}};
                Action change = () => query = {{Project}};
                Action[] actions = [() => { }, () => { }, () => { }];
                Action[] replacements = [change, () => { }, change];
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }
}
