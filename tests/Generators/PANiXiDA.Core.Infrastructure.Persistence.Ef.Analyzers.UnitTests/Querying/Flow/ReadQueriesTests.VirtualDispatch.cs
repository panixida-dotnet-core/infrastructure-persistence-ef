using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Opaque read model members invalidate ordering only for exposed references")]
    [InlineData(true, "items[0]", "_ = item with { };", "PEF021")]
    [InlineData(false, "items[0]", "_ = item with { };", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = item with { };", "")]
    [InlineData(false, "new Sample.Game.Application.HeroPayload()", "_ = item with { };", "")]
    [InlineData(true, "items[0]", "_ = Convert.ToString((object)item);", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = Convert.ToString((object)item);", "")]
    [InlineData(true, "items[0]", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "PEF021")]
    [InlineData(false, "items[0]", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "")]
    [InlineData(true, "items[0]", "await item;", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "await item;", "")]
    public async Task ReferencedReadModelEffects(bool sealedModel, string item, string operation, string expected)
    {
        var modifier = sealedModel ? "sealed " : "";
        var constructorAccess = sealedModel ? "private" : "protected";
        var reference = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            using System;
            using System.Runtime.CompilerServices;
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Game.Application;
            public {{modifier}}record HeroPayload : IReadModel, IFormattable, INotifyCompletion
            {
                public HeroPayload() { }
                {{constructorAccess}} HeroPayload(HeroPayload source) => source.SortKey++;
                public int SortKey { get; set; }
                public override string ToString() => (++SortKey).ToString();
                public string ToString(string? format, IFormatProvider? provider) => ToString();
                public bool IsCompleted => false;
                public void OnCompleted(Action continuation) => continuation();
                public void GetResult() => SortKey++;
            }
            """);
        var returnType = operation.StartsWith("await ", StringComparison.Ordinal)
            ? "async Task<Sample.Game.Application.HeroPayload[]>" : "Sample.Game.Application.HeroPayload[]";

        await AnalyzeAsync($$"""
            public {{returnType}} Read()
            {
                var items = ExternalSorting.ApplySorting(ExternalMapper.ProjectTo(Query), SortingParameters.None).ToArray();
                var item = {{item}};
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed class ExternalMapper : IReadModelMapper<int, HeroReadDbModel, Sample.Game.Application.HeroPayload>
            {
                public static IQueryable<Sample.Game.Application.HeroPayload> ProjectTo(IQueryable<HeroReadDbModel> query) =>
                    query.Select(item => new Sample.Game.Application.HeroPayload());
            }
            internal sealed class ExternalSorting : IReadModelSorting<Sample.Game.Application.HeroPayload>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Sample.Game.Application.HeroPayload> ApplySorting(
                    IQueryable<Sample.Game.Application.HeroPayload> query, SortingParameters sorting) => query;
            }
            internal static class ExternalAwaiter
            {
                public static Sample.Game.Application.HeroPayload GetAwaiter(this Sample.Game.Application.HeroPayload item) => item;
            }
            """, references: reference);
    }

    [Theory(DisplayName = "Virtual calls account for the exposed receiver and exact dispatch")]
    [InlineData("items[0].MoveToEnd();", "public virtual void MoveToEnd() => SortKey++;", "PEF021")]
    [InlineData("new HeroReadModel().MoveToEnd();", "public virtual void MoveToEnd() => SortKey++;", "")]
    [InlineData("items[0].Observe();", "public void Observe() => _ = SortKey;", "")]
    [InlineData("items[0].Observe();", "public virtual void Observe() => _ = SortKey;", "PEF021")]
    [InlineData("items[0].Observe();", "public void Observe() => SortKey++;", "PEF021")]
    public async Task VirtualModelReceiverEffects(string operation, string implementation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $"internal partial record HeroReadModel {{ public int SortKey {{ get; set; }} {implementation} }}", modelAsSealed: false);
    }

    [Theory(DisplayName = "Interface calls on a known model follow its explicit implementation")]
    [InlineData("SortKey++;", "PEF021")]
    [InlineData("_ = SortKey;", "")]
    public async Task ExactVirtualModelDispatch(string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IModelAction action = items[0];
                action.Apply();
                return items;
            }
            """, expected, $$"""
            internal interface IModelAction { void Apply(); }
            internal sealed partial record HeroReadModel : IModelAction
            {
                public int SortKey { get; set; }
                void IModelAction.Apply() { {{effect}} }
            }
            """);
    }

    [Theory(DisplayName = "Virtual helper calls use the known receiver and its captured model")]
    [InlineData("IAction action = new Helper(items[0]); action.Apply();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("IAction action = new Helper(new HeroReadModel()); action.Apply();", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("IAction action = new Helper(items[0]); action.Apply();", "_ = _model.SortKey;", "")]
    [InlineData("Base action = new Helper(items[0]); action.Mutate();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("IAction action = choice ? new Helper(items[0]) : new Helper(new HeroReadModel()); action.Apply();", "_model.SortKey++;", "PEF021")]
    [InlineData("IAction action = new Helper(items[0]); try { action.Apply(); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "PEF021")]
    public async Task ExactVirtualSourceHelperDispatch(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal interface IAction { void Apply(); }
            internal abstract class Base { public abstract void Mutate(); }
            internal sealed class Helper(HeroReadModel model) : Base, IAction
            {
                private readonly HeroReadModel _model = model;
                void IAction.Apply() { {{effect}} }
                public override void Mutate() { {{effect}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Virtual getters account for the receiver and known interface dispatch")]
    [InlineData("_ = items[0].Touch;", "public virtual int Touch { get { SortKey++; return 0; } }", "PEF021")]
    [InlineData("_ = items[0].Touch;", "public virtual int Touch => SortKey;", "PEF021")]
    [InlineData("_ = items[0].Touch;", "public int Touch => SortKey;", "")]
    [InlineData("_ = new HeroReadModel().Touch;", "public virtual int Touch { get { SortKey++; return 0; } }", "")]
    public async Task VirtualGetterEffects(string operation, string getter, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $"internal partial record HeroReadModel {{ public int SortKey {{ get; set; }} {getter} }}", modelAsSealed: false);
    }

    [Theory(DisplayName = "An interface property uses the exact model accessor when the receiver is known")]
    [InlineData("SortKey++;", "PEF021")]
    [InlineData("_ = SortKey;", "")]
    public async Task ExactVirtualGetterDispatch(string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IModelProperty model = items[0];
                _ = model.Touch;
                return items;
            }
            """, expected, $$"""
            internal interface IModelProperty { int Touch { get; } }
            internal sealed partial record HeroReadModel : IModelProperty
            {
                public int SortKey { get; set; }
                int IModelProperty.Touch { get { {{effect}} return 0; } }
            }
            """);
    }
}
