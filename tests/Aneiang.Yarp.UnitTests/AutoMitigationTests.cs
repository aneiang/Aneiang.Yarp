using System.Collections.Immutable;
using Aneiang.Yarp.Dashboard.Modules.Alerting.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Covers S3 local auto-mitigation rules: sustained-breach gating, capacity/step guards,
/// dispersed-error refusal, destination origin matching and Migration023 persistence.
/// </summary>
public class AutoMitigationTests
{
    private static AutoMitigationPolicy Policy(
        MitigationTrigger trigger = MitigationTrigger.GatewayErrorRate,
        MitigationActionKind action = MitigationActionKind.DrainDestination,
        MitigationScopeKind scopeKind = MitigationScopeKind.Global,
        string? scope = null,
        double threshold = 0.1,
        bool dryRun = true
    ) =>
        new()
        {
            Id = "p1",
            Name = "test",
            Enabled = true,
            ScopeKind = scopeKind,
            Scope = scope,
            Trigger = trigger,
            Threshold = threshold,
            WindowSeconds = 60,
            ForSeconds = 60,
            MinSamples = 20,
            Action = action,
            ActionValue = "30",
            MaxStepPercent = 50,
            CooldownSeconds = 300,
            DryRun = dryRun,
        };

    private static ClusterConfig Cluster(params (string Name, string Address)[] dests) =>
        new()
        {
            ClusterId = "c1",
            Destinations = dests.ToDictionary(
                d => d.Name,
                d => new DestinationConfig { Address = d.Address },
                StringComparer.OrdinalIgnoreCase
            ),
        };

    private static RouteConfig Route(string id = "r1", string clusterId = "c1") =>
        new()
        {
            RouteId = id,
            ClusterId = clusterId,
            Timeout = TimeSpan.FromSeconds(10),
            Match = new RouteMatch { Path = "/api" },
        };

    [Fact]
    public void IsBreaching_RequiresSamplesAndFullWindow()
    {
        var policy = Policy();
        Assert.False(
            AutoMitigationEvaluator.IsBreaching(policy, new MitigationMeasurement(0.5, 5, 60))
        );
        Assert.False(
            AutoMitigationEvaluator.IsBreaching(policy, new MitigationMeasurement(0.5, 30, 10))
        );
        Assert.False(
            AutoMitigationEvaluator.IsBreaching(policy, new MitigationMeasurement(0.05, 30, 60))
        );
        Assert.True(
            AutoMitigationEvaluator.IsBreaching(policy, new MitigationMeasurement(0.2, 30, 60))
        );
    }

    [Fact]
    public void IsReadyToAct_RequiresSustainedBreachAndCooldown()
    {
        var policy = Policy();
        var now = DateTimeOffset.UtcNow;
        Assert.False(AutoMitigationEvaluator.IsReadyToAct(policy, now.AddSeconds(-30), now, null));
        Assert.True(AutoMitigationEvaluator.IsReadyToAct(policy, now.AddSeconds(-61), now, null));
        Assert.False(
            AutoMitigationEvaluator.IsReadyToAct(
                policy,
                now.AddSeconds(-120),
                now,
                now.AddSeconds(-60)
            )
        );
    }

    [Fact]
    public void CanDrain_ProtectsCapacity()
    {
        var three = Cluster(("a", "http://a"), ("b", "http://b"), ("c", "http://c"));
        Assert.True(AutoMitigationEvaluator.CanDrain(three, "a", 50));

        // Two nodes -> draining one leaves exactly 50%, which is allowed.
        var two = Cluster(("a", "http://a"), ("b", "http://b"));
        Assert.True(AutoMitigationEvaluator.CanDrain(two, "a", 50));

        var single = Cluster(("a", "http://a"));
        Assert.False(AutoMitigationEvaluator.CanDrain(single, "a", 50));

        var drained = new ClusterConfig
        {
            ClusterId = "c1",
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["a"] = new()
                {
                    Address = "http://a",
                    Metadata = new Dictionary<string, string> { ["weight"] = "0" },
                },
                ["b"] = new() { Address = "http://b" },
                ["c"] = new() { Address = "http://c" },
            },
        };
        Assert.False(AutoMitigationEvaluator.CanDrain(drained, "b", 50));
    }

    [Fact]
    public void CanDrain_EnforcesMaxStepPercent()
    {
        var four = new ClusterConfig
        {
            ClusterId = "c1",
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["a"] = new()
                {
                    Address = "http://a",
                    Metadata = new Dictionary<string, string> { ["weight"] = "0" },
                },
                ["b"] = new() { Address = "http://b" },
                ["c"] = new() { Address = "http://c" },
                ["d"] = new() { Address = "http://d" },
            },
        };
        // 4 nodes, 25% -> maxStep=1; one node already drained -> refuse another.
        Assert.False(AutoMitigationEvaluator.CanDrain(four, "b", 25));
        // 50% -> maxStep=2; capacity stays >= 50% -> allowed.
        Assert.True(AutoMitigationEvaluator.CanDrain(four, "b", 50));
    }

    [Fact]
    public async Task MeasureAsync_PaginatesAndFlagsTruncation()
    {
        var now = DateTimeOffset.UtcNow;
        var logs = new FakeRequestLogRepository();
        var service = new AutoMitigationService(new FakeMitigationRepo(), logs);
        var policy = Policy();

        logs.Rows = Rows(now, failing: true);
        var single = await service.MeasureAsync(policy, now);
        Assert.Equal(30, single.Samples);
        Assert.False(single.Truncated);
        Assert.True(AutoMitigationEvaluator.IsBreaching(policy, single));

        // More than one 200-row page must be read in full rather than silently truncated.
        logs.Rows = Enumerable
            .Range(0, 250)
            .Select(i => new ProxyLogRequestEntity
            {
                TraceId = "t" + i,
                StartedAt = now.ToString("O"),
                RouteId = "r1",
                StatusCode = 502,
                GatewayError = "connection refused",
                Destination = "http://a/api",
            })
            .ToList();
        var paged = await service.MeasureAsync(policy, now);
        Assert.Equal(250, paged.Samples);
        Assert.False(paged.Truncated);
        Assert.True(AutoMitigationEvaluator.IsBreaching(policy, paged));

        // Beyond 5000 rows in the window: flag truncation and refuse to act on the sample.
        logs.Rows = Enumerable
            .Range(0, 5001)
            .Select(i => new ProxyLogRequestEntity
            {
                TraceId = "t" + i,
                StartedAt = now.ToString("O"),
                RouteId = "r1",
                StatusCode = 502,
                GatewayError = "connection refused",
                Destination = "http://a/api",
            })
            .ToList();
        var truncated = await service.MeasureAsync(policy, now);
        Assert.Equal(5000, truncated.Samples);
        Assert.True(truncated.Truncated);
        Assert.False(AutoMitigationEvaluator.IsBreaching(policy, truncated));
    }

    [Fact]
    public void PickDecision_ConcentratedFailure_DrainsFailingDestination()
    {
        var policy = Policy();
        var cluster = Cluster(
            ("a", "http://10.0.0.1:8080"),
            ("b", "http://10.0.0.2:8080"),
            ("c", "http://10.0.0.3:8080")
        );
        var measurement = new MitigationMeasurement(
            0.4,
            100,
            60,
            TopDestination: "http://10.0.0.1:8080",
            TopDestinationShare: 0.9
        );

        var decision = AutoMitigationEvaluator.PickDecision(
            policy,
            measurement,
            [Route()],
            [cluster]
        );

        Assert.True(decision.CanExecute);
        Assert.Equal(MitigationActionKind.DrainDestination, decision.Action);
        Assert.Equal("a", decision.Target);
        Assert.True(decision.DryRun);
    }

    [Fact]
    public void PickDecision_DispersedFailure_RefusesToIsolateNode()
    {
        var policy = Policy();
        var cluster = Cluster(("a", "http://a"), ("b", "http://b"), ("c", "http://c"));
        var measurement = new MitigationMeasurement(0.4, 100, 60, "http://a", 0.2);

        var decision = AutoMitigationEvaluator.PickDecision(
            policy,
            measurement,
            [Route()],
            [cluster]
        );

        Assert.False(decision.CanExecute);
        Assert.Contains("dispersed", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PickDecision_SwitchTimeout_AndApplyRateLimit()
    {
        var cluster = Cluster(("a", "http://a"), ("b", "http://b"));
        var measurement = new MitigationMeasurement(0.2, 100, 60);
        var timeoutPolicy = Policy(
            MitigationTrigger.LatencyP99,
            MitigationActionKind.SwitchTimeout,
            MitigationScopeKind.Route,
            "r1"
        );
        var decision = AutoMitigationEvaluator.PickDecision(
            timeoutPolicy,
            measurement,
            [Route()],
            [cluster]
        );
        Assert.True(decision.CanExecute);
        Assert.Equal("r1", decision.Target);
        Assert.Equal("30", decision.ActionValue);

        var rateLimit = Policy(action: MitigationActionKind.ApplyRateLimit);
        var refused = AutoMitigationEvaluator.PickDecision(
            rateLimit,
            measurement,
            [Route()],
            [cluster]
        );
        Assert.False(refused.CanExecute);
    }

    [Fact]
    public async Task Migration023_PoliciesAndActions_RoundTrip()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"am-{Guid.NewGuid():N}.db"
        );
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var factory = new SqliteConnectionFactory(
                Options.Create(
                    new StorageOptions
                    {
                        Sqlite = new SqliteStorageOptions
                        {
                            ConnectionString = "Data Source=" + path + ";Pooling=false",
                        },
                    }
                ),
                services.BuildServiceProvider()
            );
            // Lazy migration runs on first connection.
            var repo = new SqliteAutoMitigationRepository(factory);
            var entity = new AutoMitigationPolicyEntity
            {
                Id = "p-1",
                Name = "504 spike",
                Enabled = true,
                DryRun = true,
                ScopeKind = "Global",
                Trigger = "GatewayErrorRate",
                Action = "DrainDestination",
                Threshold = 0.1,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
            await repo.SavePolicyAsync(entity);
            await repo.SavePolicyAsync(entity); // idempotent upsert

            var policies = await repo.ListPoliciesAsync();
            Assert.Single(policies);
            Assert.True(policies[0].DryRun);

            await repo.AppendActionAsync(
                new AutoMitigationActionEntity
                {
                    PolicyId = "p-1",
                    Action = "DrainDestination",
                    Mode = "dry-run",
                    Target = "a",
                    Success = true,
                    Message = "dry-run decision",
                    ExecutedAt = DateTimeOffset.UtcNow.ToString("O"),
                }
            );
            var actions = await repo.ListActionsAsync("p-1");
            Assert.Single(actions);
            Assert.Equal("a", actions[0].Target);
        }
        finally
        {
            if (System.IO.File.Exists(path))
                System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task VerificationFailure_StillAutoRestoresAfterHealth()
    {
        var now = DateTimeOffset.UtcNow;
        var config = new FakeDynamicConfig { AllowReplaceAll = true };
        config.Routes.Add(Route());
        config.Clusters.Add(Cluster(("a", "http://a"), ("b", "http://b"), ("c", "http://c")));
        var plans = new GatewayPluginExecutionPlanProvider(
            new FakeSnapshotPublisher(),
            NullLogger<GatewayPluginExecutionPlanProvider>.Instance
        );
        var repo = new FakeMitigationRepo();
        var logs = new FakeRequestLogRepository { Rows = Rows(now, failing: true) };
        var service = new AutoMitigationService(repo, logs);
        await service.SavePolicyAsync(Policy(dryRun: false));
        var executor = new MitigationExecutor(
            config,
            plans,
            repo,
            NullLogger<MitigationExecutor>.Instance
        );
        var supervisor = new AutoMitigationSupervisor(
            service,
            executor,
            config,
            Options.Create(new MetricAlertOptions()),
            NullLogger<AutoMitigationSupervisor>.Instance
        );

        // Breach sustained long enough -> drain a destination (real, non-dry-run).
        await supervisor.EvaluateOnceAsync(now);
        var drainedAt = now.AddSeconds(70);
        await supervisor.EvaluateOnceAsync(drainedAt);
        Assert.Contains(repo.Actions, a =>
            a.Mode == "execute" && a.Action == "DrainDestination" && a.Success
        );

        // Verification still sees the breach -> escalate, but the drain must stay tracked.
        await supervisor.EvaluateOnceAsync(drainedAt.AddSeconds(70));
        Assert.Contains(repo.Actions, a => a.Mode == "escalate");

        logs.Rows = Rows(now, failing: false);
        await supervisor.EvaluateOnceAsync(drainedAt.AddSeconds(80));
        Assert.DoesNotContain(repo.Actions, a => a.Action == "RestoreDestination" && a.Success);

        // Metric stayed healthy for 10 minutes -> automatic restoration.
        await supervisor.EvaluateOnceAsync(drainedAt.AddSeconds(610));
        Assert.Contains(repo.Actions, a =>
            a.Mode == "execute" && a.Action == "RestoreDestination" && a.Success
        );
    }

    private static List<ProxyLogRequestEntity> Rows(DateTimeOffset now, bool failing) =>
        Enumerable
            .Range(0, 30)
            .Select(i => new ProxyLogRequestEntity
            {
                TraceId = "t" + i,
                StartedAt = now.ToString("O"),
                RouteId = "r1",
                ClusterId = "c1",
                StatusCode = failing ? 502 : 200,
                GatewayError = failing ? "connection refused" : null,
                Destination = "http://a/api",
                ElapsedMs = failing ? 120 : 10,
            })
            .ToList();

    private sealed class FakeMitigationRepo : IAutoMitigationRepository
    {
        public List<AutoMitigationPolicyEntity> Policies { get; } = new();
        public List<AutoMitigationActionEntity> Actions { get; } = new();

        public Task<List<AutoMitigationPolicyEntity>> ListPoliciesAsync(
            CancellationToken ct = default
        ) => Task.FromResult(Policies.ToList());

        public Task<AutoMitigationPolicyEntity?> GetPolicyAsync(
            string id,
            CancellationToken ct = default
        ) => Task.FromResult(Policies.FirstOrDefault(p => p.Id == id));

        public Task SavePolicyAsync(
            AutoMitigationPolicyEntity policy,
            CancellationToken ct = default
        )
        {
            Policies.RemoveAll(p => p.Id == policy.Id);
            Policies.Add(policy);
            return Task.CompletedTask;
        }

        public Task<bool> DeletePolicyAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Policies.RemoveAll(p => p.Id == id) > 0);

        public Task<long> AppendActionAsync(
            AutoMitigationActionEntity action,
            CancellationToken ct = default
        )
        {
            Actions.Add(action);
            return Task.FromResult((long)Actions.Count);
        }

        public Task<List<AutoMitigationActionEntity>> ListActionsAsync(
            string? policyId = null,
            int limit = 100,
            CancellationToken ct = default
        ) =>
            Task.FromResult(
                Actions.Where(a => policyId is null || a.PolicyId == policyId).Take(limit).ToList()
            );
    }

    private sealed class FakeSnapshotPublisher : IGatewaySnapshotPublisher
    {
        public long Version = 1;

        public GatewaySnapshot Current =>
            new(
                Version,
                DateTimeOffset.UtcNow,
                [],
                [],
                ImmutableDictionary<string, ImmutableArray<PluginBindingSnapshot>>.Empty,
                ImmutableDictionary<string, ImmutableArray<PluginBindingSnapshot>>.Empty,
                ImmutableDictionary<string, RouteExecutionPlan>.Empty,
                ImmutableDictionary<string, ClusterExecutionPlan>.Empty
            );

        public GatewaySnapshot Publish(GatewaySnapshot snapshot) => snapshot;
    }
}
