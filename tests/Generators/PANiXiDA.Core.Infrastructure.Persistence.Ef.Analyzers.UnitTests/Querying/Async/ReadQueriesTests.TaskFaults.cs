namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Suppressing task exceptions retains the faulted execution path")]
    [InlineData("await Sort();", "")]
    [InlineData("await Sort().ConfigureAwait(ConfigureAwaitOptions.None);", "")]
    [InlineData("await Sort().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);", "PEF021")]
    [InlineData("var configured = Sort().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); await configured;", "PEF021")]
    [InlineData("var pending = Sort(); await pending.ConfigureAwait(choice ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None);", "PEF021")]
    public async Task SuppressedTaskFaults(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Project}};
                async Task Sort()
                {
                    await Task.Yield();
                    if (choice) throw new Exception();
                    query = {{Sorted}};
                }

                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "A suppressed fault retains a query change from before the throw")]
    public async Task EffectsBeforeSuppressedFault()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                async Task Change()
                {
                    await Task.Yield();
                    if (choice)
                    {
                        query = {{Project}};
                        throw new Exception();
                    }
                }

                await Change().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Theory(DisplayName = "Task completion exposes faulted helper mutations to consuming handlers")]
    [InlineData("try { await Change(); } catch { }", "PEF021")]
    [InlineData("try { await Change().ConfigureAwait(false); } catch { }", "PEF021")]
    [InlineData("var pending = Change(); try { await pending; } catch { }", "PEF021")]
    [InlineData("var pending = Change(); try { await pending.ConfigureAwait(false); } catch { }", "PEF021")]
    [InlineData("Task Forward() => Change(); try { await Forward(); } catch { }", "PEF021")]
    [InlineData("Func<Task> change = Change; try { await change(); } catch { }", "PEF021")]
    [InlineData("try { Change().GetAwaiter().GetResult(); } catch { }", "PEF021")]
    [InlineData("try { Change().Wait(); } catch { }", "PEF021")]
    [InlineData("try { await Task.WhenAll(Change(), Task.CompletedTask); } catch { }", "PEF021")]
    [InlineData("try { Task.WaitAll(Change(), Task.CompletedTask); } catch { }", "PEF021")]
    [InlineData("try { await Task.Run(Change); } catch { }", "PEF021")]
    [InlineData("try { await Task.Run(async () => await Change()); } catch { }", "PEF021")]
    [InlineData("try { await Change().WaitAsync(TimeSpan.FromSeconds(1)); } catch { }", "PEF021")]
    [InlineData("try { _ = ChangeResult().Result; } catch { }", "PEF021")]
    [InlineData("try { await Change(); } catch { query = prior; }", "")]
    [InlineData("await Change();", "")]
    public async Task AsyncHelperFaultPaths(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var prior = query;
                async Task Change()
                {
                    await Task.Yield();
                    if (choice) { query = {{Project}}; throw new Exception(); }
                }
                async ValueTask<int> ChangeResult() { await Change(); return 0; }
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Directly awaiting an always-faulting helper preserves its handler path")]
    [InlineData("query.ToArray()", "PEF021")]
    [InlineData("snapshot", "")]
    public async Task DirectAwaitOfAlwaysFaultingHelper(string returned, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var query = {{Sorted}};
                var snapshot = query.ToArray();
                async Task Reset()
                {
                    await Task.Yield();
                    query = {{Project}};
                    throw new InvalidOperationException();
                }

                try { await Reset(); } catch (InvalidOperationException) { }
                return {{returned}};
            }
            """, expected);
    }

    [Theory(DisplayName = "A stored task that always faults retains the query writes seen by its await handler")]
    [InlineData("query.ToArray()", "PEF021")]
    [InlineData("before", "")]
    public async Task StoredAsyncFaultEffects(string returned, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var query = {{Sorted}};
                var before = query.ToArray();
                async Task Change()
                {
                    await Task.Yield();
                    query = {{Project}};
                    throw new InvalidOperationException();
                }

                var task = Change();
                try { await task; }
                catch (InvalidOperationException) { }
                return {{returned}};
            }
            """, expected);
    }
}
