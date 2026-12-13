using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Source property accesses use the actual receiver and arguments")]
    [InlineData("_ = items[0].MoveToEnd; return items;", "PEF021")]
    [InlineData("_ = items[0].MoveToStart; return items;", "PEF021")]
    [InlineData("_ = items[0][42]; return items;", "PEF021")]
    [InlineData("_ = items[0].Observed; return items;", "")]
    [InlineData("items[0].MoveToEnd = 0; return items;", "")]
    [InlineData("items[0].Identity.SortKey++; return items;", "PEF021")]
    [InlineData("ReverseOnSet = items; return items;", "PEF021")]
    [InlineData("ObserveOnSet = items; return items;", "")]
    [InlineData("try { WriteAndThrow = items; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("try { items[0].WriteAndThrow = 5; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("try { _ = items[0].ReadAndThrow; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("_ = items[0].Recursive; return items;", "PEF021")]
    [InlineData("RecursiveOnSet = items; return items;", "PEF021,PEF022")]
    [InlineData("return SortedItems;", "")]
    public async Task SourcePropertyAccessors(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static List<HeroReadModel> ReverseOnSet { set => value.Reverse(); }
            private static List<HeroReadModel> ObserveOnSet { set => _ = value.Count; }
            private static List<HeroReadModel> WriteAndThrow { set { value.Reverse(); throw new InvalidOperationException(); } }
            private static List<HeroReadModel> RecursiveOnSet
            {
                set
                {
                    if (Environment.TickCount >= 0)
                    {
                        RecursiveOnSet = value;
                        value.Add(new HeroReadModel());
                    }
                }
            }
            private List<HeroReadModel> SortedItems => {{Sorted}}.ToList();
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int Observed => SortKey;
                public int MoveToEnd { get { SortKey = int.MaxValue; return SortKey; } set { } }
                public int MoveToStart => SortKey = int.MinValue;
                public int this[int key] => SortKey = key;
                public HeroReadModel Identity => this;
                public int WriteAndThrow { set { SortKey = value; throw new InvalidOperationException(); } }
                public int ReadAndThrow { get { SortKey++; throw new InvalidOperationException(); } }
                public int Recursive
                {
                    get
                    {
                        if (Environment.TickCount >= 0)
                        {
                            var prior = Recursive;
                            SortKey++;
                            return prior;
                        }

                        return SortKey;
                    }
                }
            }
            """);
    }

    [Theory(DisplayName = "Source event subscriptions use the actual receiver and handler")]
    [InlineData("items[0].Changed += Handler; return items;", "PEF021")]
    [InlineData("items[0].Changed -= Handler; return items;", "PEF021")]
    [InlineData("items[0].Observed += Handler; return items;", "")]
    [InlineData("items[0].Observed += () => items.Reverse(); return items;", "")]
    [InlineData("items[0].FieldEvent += () => items.Reverse(); return items;", "")]
    [InlineData("Invoked += () => items.Reverse(); return items;", "PEF021")]
    [InlineData("Invoked -= () => items.Reverse(); return items;", "")]
    public async Task SourceEventAccessors(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static event Action Invoked { add => value(); remove { } }
            private static void Handler() { }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public event Action Changed { add => SortKey = int.MaxValue; remove => SortKey = int.MinValue; }
                public event Action Observed { add => _ = value; remove { } }
                public event Action? FieldEvent;
            }
            """);
    }

    [Theory(DisplayName = "Writing through a ref property executes its getter before the write")]
    [InlineData("Reference = 0;", "PEF021")]
    [InlineData("Ordinary = 0;", "")]
    public async Task ReferencePropertyGetterEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            private HeroReadModel[] _items = [];
            private int _storage;

            private ref int Reference
            {
                get { Array.Reverse(_items); return ref _storage; }
            }

            private int Ordinary
            {
                get { Array.Reverse(_items); return _storage; }
                set { }
            }

            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _items = items;
                {{statement}}
                return items;
            }
            """, expected);
    }

    [Theory(DisplayName = "A ref property writes the evidence in the storage returned by its getter")]
    [InlineData(Sorted, "Reference = " + Project + ";", "_stored", "PEF021")]
    [InlineData(Project, "Reference = " + Sorted + ";", "_stored", "")]
    [InlineData(Sorted, "ref var alias = ref Reference; alias = " + Project + ";", "_stored", "PEF021")]
    [InlineData(Sorted, "", "ReadOnlyReference", "")]
    [InlineData(Sorted, "", "_stored", "")]
    [InlineData(Sorted, "", "this._stored", "")]
    public async Task ReferencePropertyQueryStorage(string initial, string assignment, string returned, string expected)
    {
        await AnalyzeAsync($$"""
            private IQueryable<HeroReadModel> _stored = null!;
            private ref IQueryable<HeroReadModel> Reference => ref _stored;
            private ref readonly IQueryable<HeroReadModel> ReadOnlyReference => ref _stored;

            public HeroReadModel[] Read()
            {
                _stored = {{initial}};
                {{assignment}}
                return {{returned}}.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "Unwrapping a nullable struct preserves projection")]
    public async Task NullableValueProperty()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                HeroReadModel? mapped = {{Project}}.First();
                return mapped.Value;
            }
            """, "", modelAsStruct: true);
    }

    [Theory(DisplayName = "Nullable construction preserves evidence of the wrapped struct")]
    [InlineData("new Nullable<HeroReadModel>(" + Project + ".First())", "")]
    [InlineData("new HeroReadModel?(" + Project + ".First())", "")]
    [InlineData("new Nullable<HeroReadModel>()", "PEF022")]
    [InlineData("new Nullable<HeroReadModel>(new HeroReadModel())", "PEF022")]
    public async Task NullableConstruction(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) => {expression};", expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Field-like events invoke the handlers registered on their receiver")]
    [InlineData("signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += () => query = " + Project + "; signal.Raise();", "PEF021")]
    [InlineData("Action handler = Change; signal.Changed += handler; signal.Changed -= handler; signal.Raise();", "")]
    [InlineData("signal.Changed += Change; var other = new Signal(); other.Changed -= Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; var other = new Signal(); other.Raise();", "")]
    [InlineData("signal.Changed += Change;", "")]
    [InlineData("var alias = signal; signal.Changed += Change; alias.Raise();", "PEF021")]
    [InlineData("var other = new Signal(); var target = choice ? signal : other; target.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("var other = new Signal(); var target = choice ? signal : other; target.Changed += Change; new Signal().Raise();", "")]
    [InlineData("signal.Changed += Change; var other = new Signal(); var target = choice ? signal : other; target.Changed -= Change; signal.Raise();", "PEF021")]
    [InlineData("Signal.StaticChanged += Change; Signal.RaiseStatic();", "PEF021")]
    [InlineData("if (choice) signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; signal.Changed += Restore; signal.Raise();", "")]
    [InlineData("signal.Changed += Restore; signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Set(Change); signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; signal.Set(null); signal.Raise();", "")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.RaiseDerived();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.Raise();", "")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.Set(null); child.RaiseDerived();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.Set(Change); child.Raise();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.Set(Change); child.RaiseDerived();", "")]
    [InlineData("var child = new DerivedSignal(); child.SubscribeBase(Change); child.Raise();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.SubscribeBase(Change); child.RaiseDerived();", "")]
    [InlineData("external.Changed += Change; signal.Raise();", "")]
    [InlineData("external.Changed += Change; external.Raise();", "PEF021")]
    [InlineData("var alias = external; alias.Changed += Change; external.Raise();", "PEF021")]
    [InlineData("source.Changed += Change; signal.Raise();", "")]
    [InlineData("try { ((IEventSource)(object)new object()).Changed += Change; } catch (InvalidCastException) { } signal.Raise();", "")]
    public async Task FieldLikeEventEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, Signal external, IEventSource source)
            {
                var sorted = {{Sorted}};
                var query = sorted;
                var signal = new Signal();
                void Change() => query = {{Project}};
                void Restore() => query = sorted;
                {{statement}}
                return query.ToArray();
            }
            """, expected, """
            internal class Signal
            {
                public virtual event Action? Changed;
                public static event Action? StaticChanged;
                public void Raise() => Changed?.Invoke();
                public static void RaiseStatic() => StaticChanged?.Invoke();
                public void Set(Action? handler) => Changed = handler;
            }
            internal sealed class DerivedSignal : Signal
            {
                public override event Action? Changed;
                public void RaiseDerived() => Changed?.Invoke();
                public void SubscribeBase(Action handler) => base.Changed += handler;
            }
            internal interface IEventSource
            {
                event Action? Changed { add { } remove { } }
            }
            """);
    }

    [Fact(DisplayName = "A field-like event defined in another compilation does not imply source callback effects")]
    public async Task FieldLikeEventFromAnotherCompilation()
    {
        var source = PersistenceWorkspace.Create("Sample.External", [("Signal.cs", """
            using System;
            namespace Sample.External;
            public sealed class Signal
            {
                public event Action? Changed;
                public void Raise() => Changed?.Invoke();
            }
            """)]).ToMetadataReference();
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Sample.External.Signal signal)
            {
                var query = {{Sorted}};
                signal.Changed += () => query = {{Project}};
                return query.ToArray();
            }
            """, "", references: source);
    }
}
