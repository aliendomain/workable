using System.Diagnostics;
using Workable.SqlServer;

namespace Workable.Tests;

public sealed partial class WorkableSqlServerPersistenceTests
{
    // The performance harness's unrestricted queue batches exercise neither of these paths.
    // Validate the paired outcomes in CI. For local timings use a warmed Release build,
    // WORKABLE_MEASURE_UPGRADE_CLAIMS=1 and the detailed console logger without coverage.
    private static bool MeasureUpgradeClaims => Environment.GetEnvironmentVariable("WORKABLE_MEASURE_UPGRADE_CLAIMS") == "1";

    private async Task MeasureClaimPairs(Func<bool, Action<string, double>, Task> run)
    {
        var samples = new Dictionary<string, List<double>>();
        var measure = MeasureUpgradeClaims;
        for (var pair = measure ? -6 : 0; pair < (measure ? 80 : 1); pair++)
        {
            await run(pair % 2 == 0, Record);
            await run(pair % 2 != 0, Record);

            void Record(string label, double elapsed)
            {
                if (!measure || pair < 0) return;
                if (!samples.TryGetValue(label, out var times)) samples[label] = times = [];
                times.Add(elapsed);
            }
        }
        foreach (var (label, times) in samples)
        {
            times.Sort();
            double Percentile(double p) => times[(int)Math.Ceiling(p * times.Count) - 1];
            this.output.WriteLine($"{label} n={times.Count} p50={Percentile(.50):F3} ms p95={Percentile(.95):F3} ms");
        }
    }

    [Fact]
    public async Task UpgradeClaimCostOfReturningAnUnusedSlot()
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        await this.MeasureClaimPairs(async (release, record) =>
        {
            var earlier = UpgradeEntry("earlier", WorkConcurrencyScope.PerDefinition, 1) with
            {
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            };
            var next = UpgradeEntry("next", WorkConcurrencyScope.PerDefinition);
            await store.Enqueue(earlier);
            await store.Enqueue(next);
            var first = Assert.Single(await ClaimReady(store, "reader", 2, FairSystem));
            Assert.Equal(earlier.WorkerId, first.Lease.WorkerId);

            var start = Stopwatch.GetTimestamp();
            if (release) await store.ReleaseUnusedReservation(first.Lease, default);
            var returned = Stopwatch.GetTimestamp();
            var second = await ClaimReady(store, "reader", 2, FairSystem);
            var end = Stopwatch.GetTimestamp();
            if (release)
            {
                Assert.Equal(next.WorkerId, Assert.Single(second).Lease.WorkerId);
                record("release only", Stopwatch.GetElapsedTime(start, returned).TotalMilliseconds);
                record("release and successful next claim", Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
            }
            else
            {
                Assert.Empty(second);
                record("blocked next claim", Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
            }

            // Clean up only this synthetic pair. A blocked follower still needs its first lease.
            await store.DeleteFinal([new(earlier.WorkerId, first.Lease)]);
            if (!release) second = await ClaimReady(store, "reader", 2, FairSystem);
            await store.DeleteFinal([new(next.WorkerId, Assert.Single(second).Lease)]);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public async Task UpgradeClaimCostOfScopedParentReadsOnFirstLeases(int width)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        await this.MeasureClaimPairs(async (readParent, record) =>
        {
            var workers = Enumerable.Range(0, width).Select(_ => WorkerId.New()).ToArray();
            var template = CreateWorkflowRun("default", "parent");
            var run = template with
            {
                Steps = [template.Steps.Single() with { Kind = WorkflowStepKind.DispatchEach, WorkerIds = workers }],
                ChildReceipts = [], PendingControlAction = null, PendingControlRequestContext = null, RunRevision = 0,
            };
            await store.UpsertWorkflowRun(run);
            var provenance = new WorkflowProvenance(run.RunId, run.DefinitionName, "dispatch");
            var system = WorkSystemId.New();
            await Task.WhenAll(workers.Select(id => store.Enqueue(
                CreateNonConcurrentDurableEnqueueRequest(system, id, "send", "sample") with { WorkflowProvenance = provenance })));

            var start = Stopwatch.GetTimestamp();
            var entries = await ClaimReady(store, "reader", width, "default");
            var claimed = Stopwatch.GetTimestamp();
            if (readParent)
            {
                foreach (var entry in entries)
                {
                    var request = new WorkflowPersistenceReadRequest("default") { RunId = entry.WorkflowProvenance!.RunId };
                    var found = false;
                    await foreach (var saved in store.ListWorkflowRuns(request))
                    {
                        found = saved.RunId == run.RunId && saved.DefinitionFingerprint == run.DefinitionFingerprint &&
                            saved.Steps.Any(s => s.Name == provenance.StepName && s.WorkerIds.Contains(entry.Lease.WorkerId));
                    }
                    if (!found) throw new InvalidOperationException("Expected the committed child dispatch.");
                }
            }
            var end = Stopwatch.GetTimestamp();
            if (readParent)
            {
                record($"width {width} reads only", Stopwatch.GetElapsedTime(claimed, end).TotalMilliseconds);
                record($"width {width} claim and reads", Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
            }
            else record($"width {width} claim only", Stopwatch.GetElapsedTime(start, claimed).TotalMilliseconds);

            Assert.Equal(width, entries.Count);
            Assert.All(entries, entry => Assert.True(entry.IsFirstClaim));
            Assert.Equal(workers.OrderBy(id => id.Value), entries.Select(e => e.Lease.WorkerId).OrderBy(id => id.Value));
            await store.DeleteFinal(entries.Select(e => new WorkQueueDurabilityCleanupRequest(e.Lease.WorkerId, e.Lease)).ToArray());
            await store.DeleteWorkflowRun(new WorkflowPersistenceDeleteRequest(run.RunId) { RunRevision = 1 });
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task WorkflowValidationReadCost(int width, bool separate)
    {
        await WorkableSqlServerSchema.Apply(this.ConnectionString, SchemaName);
        var store = new WorkableSqlServerQueueDurabilityStore(new()
        {
            ConnectionString = this.ConnectionString, SchemaName = SchemaName, AutoDeploySchema = false,
        });
        var system = WorkSystemId.New();
        for (var i = 0; i < (separate ? width : 1); i++)
        {
            var workers = Enumerable.Range(0, separate ? 1 : width).Select(_ => WorkerId.New()).ToArray();
            var template = CreateWorkflowRun("default", "parent");
            var run = template with
            {
                Steps = [template.Steps.Single() with { Kind = WorkflowStepKind.DispatchEach, WorkerIds = workers }],
                ChildReceipts = [], PendingControlAction = null, PendingControlRequestContext = null, RunRevision = 0,
            };
            await store.UpsertWorkflowRun(run);
            await Task.WhenAll(workers.Select(id => store.Enqueue(
                CreateNonConcurrentDurableEnqueueRequest(system, id, "send", "sample") with
                {
                    WorkflowProvenance = new(run.RunId, run.DefinitionName, "dispatch"),
                })));
        }

        var entries = await ClaimReady(store, "reader", width, "default");
        Assert.Equal(width, entries.Count);
        Assert.All(entries, e => Assert.True(e.IsFirstClaim));
        var claims = entries.Select(e => new WorkflowChildClaim(e.WorkflowProvenance!.RunId, e.Lease)).ToArray();
        var label = $"read {width} separate={separate}";
        await this.MeasureClaimPairs(async (batch, record) =>
        {
            var start = Stopwatch.GetTimestamp();
            if (batch)
            {
                var first = await store.ReadWorkflowClaims("default", claims, default);
                var final = await store.ReadWorkflowClaims("default", claims, default);
                record(label + " two sets", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                foreach (var claim in claims)
                {
                    Assert.Equal(claim.RunId, first[claim.Lease.WorkerId].Run.RunId);
                    Assert.Equal(claim.RunId, final[claim.Lease.WorkerId].Run.RunId);
                }
            }
            else
            {
                var found = 0;
                foreach (var claim in claims)
                {
                    await foreach (var run in store.ListWorkflowRuns(new("default") { RunId = claim.RunId }))
                        if (run.RunId == claim.RunId) found++;
                }
                record(label + " sequential", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                Assert.Equal(width, found);
            }
        });
    }
}
