namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "An empty result path does not excuse a nonempty unprojected path")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) throw new Exception(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Project + ".ToArray();", "PEF021")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return [new HeroReadModel()];", "PEF021,PEF022")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Project + "; choice = false; } return query.ToArray();", "PEF021")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Sorted + "; choice = false; } return query.ToArray();", "")]
    [InlineData("var query = " + Sorted + "; Change(out query); return query.ToArray();", "PEF021")]
    public async Task ReachableResults(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice) { {{body}} }
            private void Change(out IQueryable<HeroReadModel> query) { query = {{Project}}; }
            """, expected);
    }

    [Theory(DisplayName = "Branch assignments and unused calls are tracked separately")]
    [InlineData("if (choice) query = " + Project + ";", "PEF021")]
    [InlineData("if (choice) query = " + Sorted + ";", "")]
    [InlineData("if (choice) query = " + Project + "; else query = " + Project + "; _ = " + Sorted + ";", "PEF021")]
    public async Task Assignments(string branch, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{branch}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Cleanup propagates only the query changes it actually makes")]
    [InlineData("try { GC.KeepAlive(choice); } finally { GC.KeepAlive(choice); }", "")]
    [InlineData("using (var disposable = new System.IO.MemoryStream()) { GC.KeepAlive(choice); }", "")]
    [InlineData("try { GC.KeepAlive(choice); } finally { query = " + Project + "; }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { if (choice) query = " + Project + "; }", "PEF021")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } finally { query = " + Sorted + "; }", "")]
    public async Task Cleanup(string cleanup, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{cleanup}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Catch handlers preserve input evidence across possible exceptional paths")]
    [InlineData("var result = query.ToArray(); try { return result; } catch { return [new()]; }", "")]
    [InlineData("var result = query.ToArray(); try { if (choice) return result; return result; } catch { return [new()]; }", "")]
    [InlineData("var result = query.ToArray(); try { GC.KeepAlive(choice); return result; } catch { return [new()]; }", "PEF021,PEF022")]
    [InlineData("try { GC.KeepAlive(choice); } catch { return query.ToArray(); }", "")]
    [InlineData("try { query = " + Project + "; GC.KeepAlive(choice); } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } catch (Exception) when (choice) { return query.ToArray(); } catch { return query.ToArray(); }", "")]
    [InlineData("try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { throw new Exception(); } catch (Exception) when (choice && (query = " + Project + ") == null) { throw; } catch (Exception) when (choice) { return query.ToArray(); } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { throw new Exception(); } catch (Exception) when ((query = " + Sorted + ") == null) { throw; } catch { return query.ToArray(); }", "")]
    [InlineData("try { try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { throw; } } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = " + Project + "; } } catch (Exception) when ((query = " + Sorted + ") != null) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; } } catch (Exception) when ((query = " + Project + ") != null) { return query.ToArray(); }", "")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; if (choice) throw new InvalidOperationException(); } } catch (Exception) when ((query = " + Project + ") != null) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; } } catch (Exception) when ((prior = " + Project + ") == null) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; throw new InvalidOperationException(); } try { throw new Exception(); } catch (Exception) when (Reject()) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; throw new InvalidOperationException(); } try { throw new Exception(); } catch (Exception) when (Reject()) { throw; } catch { return " + Sorted + ".ToArray(); }", "")]
    [InlineData("try { try { throw new ArgumentException(); } finally { query = " + Project + "; throw new InvalidOperationException(); } } catch (InvalidOperationException) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new ArgumentException(); } finally { query = " + Sorted + "; throw new InvalidOperationException(); } } catch (InvalidOperationException) { return query.ToArray(); }", "")]
    [InlineData("do { if (choice) { query = " + Project + "; break; } } while (choice);", "PEF021")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = " + Project + "; choice = false; } }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = " + Sorted + "; choice = false; } }", "")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = Array.Empty<HeroReadModel>().AsQueryable(); choice = false; } }", "")]
    public async Task CatchPaths(string statement, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statement} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Caller exception handlers observe effects of synchronous helpers on throwing paths")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } void Outer() => Change(); try { Outer(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; GC.KeepAlive(choice); query = " + Sorted + "; } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch (Exception) when (choice) { return query.ToArray(); }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch { query = " + Sorted + "; }", "")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } Change();", "")]
    [InlineData("void Change() { if (choice) { try { query = " + Project + "; throw new Exception(); } catch { query = prior; } } } try { Change(); } catch { }", "")]
    [InlineData("void Change() { if (choice) { try { throw new Exception(); } finally { query = " + Project + "; } } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { query = prior; } } } try { Change(); } catch { }", "PEF021")]
    [InlineData("try { throw new InvalidOperationException(); } catch (InvalidOperationException) when (false) { query = " + Project + "; } catch (InvalidOperationException) { }", "")]
    [InlineData("try { throw new InvalidOperationException(); } catch (InvalidOperationException) when (true) { query = " + Project + "; }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; return false; } try { throw new InvalidOperationException(); } catch (Exception) when (Reject()) { } catch { }", "PEF021")]
    [InlineData("bool Reject() { query = prior; return false; } try { throw new InvalidOperationException(); } catch (Exception) when (Reject()) { query = " + Project + "; } catch { }", "")]
    [InlineData("bool Reject() { if (choice) return false; return false; } try { throw new Exception(); } catch (Exception) when (Reject()) { query = " + Project + "; } catch { }", "")]
    [InlineData("bool Accept() { if (choice) return true; return true; } try { throw new Exception(); } catch (Exception) when (Accept()) { query = " + Project + "; } catch { }", "PEF021")]
    [InlineData("bool Maybe() { if (choice) return false; return true; } try { throw new Exception(); } catch (Exception) when (Maybe()) { query = " + Project + "; } catch { }", "PEF021")]
    [InlineData("bool Verify() => choice; try { throw new Exception(); } catch (Exception) when (Verify()) { query = " + Project + "; } catch { }", "PEF021")]
    public async Task HelperExceptionalPaths(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statements} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Caller handlers observe mutations from exceptional delegate paths")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = delegate { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch (Exception) when (choice) { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } Action change = Change; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; Action outer = () => change(); try { outer(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; change += () => query = prior; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; Action keep = () => query = prior; change += keep; change -= keep; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch { query = prior; }", "")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; change();", "")]
    [InlineData("Action change = () => { if (choice) { try { query = " + Project + "; throw new Exception(); } catch { query = prior; } } }; try { change(); } catch { }", "")]
    public async Task DelegateExceptionalPaths(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statements} return query.ToArray(); }}", expected);
    }

    [Fact(DisplayName = "An ordinary source delegate method propagates ref writes before a caught throw")]
    public async Task MethodGroupExceptionalPath()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                QueryChange change = Change;
                try { change(ref query, choice); } catch { }
                return query.ToArray();
            }
            private void Change(ref IQueryable<HeroReadModel> query, bool choice)
            {
                if (choice)
                {
                    query = {{Project}};
                    throw new Exception();
                }
            }
            """, "PEF021", "internal delegate void QueryChange(ref IQueryable<HeroReadModel> query, bool choice);");
    }

    [Theory(DisplayName = "Constant loop conditions exclude impossible backward edges")]
    [InlineData("false", "")]
    [InlineData("1 == 2", "")]
    [InlineData("choice", "PEF021")]
    public async Task LoopConditions(string condition, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var next = {{Sorted}};
                var query = {{Project}};
                do
                {
                    query = next;
                    next = {{Project}};
                }
                while ({{condition}});
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Empty iterators and paths that always throw do not return unverified models")]
    [InlineData("public HeroReadModel[] Read(bool choice) => throw new Exception();")]
    [InlineData("public IEnumerable<HeroReadModel> Read(bool choice) { yield break; }")]
    [InlineData("public HeroReadModel[] Read(bool choice) { try { return [new HeroReadModel()]; } finally { throw new Exception(); } }")]
    public async Task NoReturnedValues(string method)
    {
        await AnalyzeAsync(method, "");
    }

    [Theory(DisplayName = "Read repository query diagnostics honor the method's source location and opt-in")]
    [InlineData("Repository.cs", true, "PEF021,PEF022")]
    [InlineData("Repository.cs", false, "")]
    [InlineData("Generated/Repository.cs", true, "")]
    [InlineData("Persistence/Core/Migrations/Repository.cs", true, "")]
    public async Task QuerySourceOptions(string file, bool enabled, string expected)
    {
        await AnalyzeAsync("public HeroReadModel[] Read() => [new()];", expected, sourcePath: file, enableQuery: enabled);
    }
}
