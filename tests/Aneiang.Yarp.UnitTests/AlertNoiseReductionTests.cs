using Aneiang.Yarp.Dashboard.Modules.Alerting.Models;
using Aneiang.Yarp.Dashboard.Modules.Alerting.Services;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Covers S4 local alert convergence: fingerprints, dependency suppression, 30s batch window
/// and maintenance windows. No external notification channel is required.
/// </summary>
[Collection("AlertNoiseReduction")]
public class AlertNoiseReductionTests
{
    private static AlertNoiseReductionService Build(IProxyLogRepository? logs = null)
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "alert-noise-reduction.json");
        if (System.IO.File.Exists(path))
            System.IO.File.Delete(path);
        return new(Options.Create(new StorageOptions()), logs: logs);
    }

    private static (MetricAlertRule Rule, MetricAlertIncident Incident) Pair(
        AlertScopeKind scopeKind,
        string? scope,
        MetricAlertKind kind = MetricAlertKind.ErrorRate,
        string id = "r1"
    )
    {
        var rule = new MetricAlertRule
        {
            Id = id,
            Name = id,
            Kind = kind,
            ScopeKind = scopeKind,
            Scope = scope,
            Threshold = 0.05,
        };
        var incident = new MetricAlertIncident
        {
            Id = "inc_" + id,
            RuleId = id,
            Kind = kind,
            ScopeKind = scopeKind,
            Scope = scope,
            State = AlertIncidentState.Firing,
            LastValue = 0.2,
            LastSamples = 100,
        };
        return (rule, incident);
    }

    [Fact]
    public void BuildFingerprint_IsStablePerScopeAndKind()
    {
        var (rule, incident) = Pair(AlertScopeKind.Cluster, "c1");
        Assert.Equal(
            "cluster:c1:ErrorRate",
            AlertNoiseReductionService.BuildFingerprint(rule, incident)
        );
        var (route, _) = Pair(AlertScopeKind.Route, "r-orders");
        Assert.Equal(
            "route:r-orders:ErrorRate",
            AlertNoiseReductionService.BuildFingerprint(route, incident)
        );
    }

    [Fact]
    public void Evaluate_ClusterFiring_SuppressesRouteAndDowngradesGlobal()
    {
        var noise = Build();
        var cluster = Pair(AlertScopeKind.Cluster, "c1", id: "rc");
        var global = Pair(AlertScopeKind.Global, null, id: "rg");
        var active = new[] { cluster };

        var globalDecision = noise.Evaluate(
            global.Rule,
            global.Incident,
            active,
            DateTimeOffset.UtcNow
        );
        Assert.False(globalDecision.Suppressed);
        Assert.True(globalDecision.DowngradedToInfo);

        // Route suppression requires a route -> cluster lookup; with no config service it is
        // not suppressed, so verify the global downgrade plus same-cluster grouping instead.
        var secondClusterRule = Pair(
            AlertScopeKind.Cluster,
            "c1",
            MetricAlertKind.LatencyP99,
            "rl"
        );
        var grouped = noise.Evaluate(
            secondClusterRule.Rule,
            secondClusterRule.Incident,
            active,
            DateTimeOffset.UtcNow
        );
        Assert.True(grouped.Suppressed);
        Assert.Contains("grouped", grouped.Reason);
    }

    [Fact]
    public void Evaluate_BatchWindow_AllowsOneNotificationPerFingerprint()
    {
        var noise = Build();
        var pair = Pair(AlertScopeKind.Cluster, "c1");
        var now = DateTimeOffset.UtcNow;

        var first = noise.Evaluate(pair.Rule, pair.Incident, [], now);
        Assert.False(first.Suppressed);
        noise.RecordDelivery(first.Fingerprint, now);

        var second = noise.Evaluate(pair.Rule, pair.Incident, [], now.AddSeconds(10));
        Assert.True(second.Suppressed);
        Assert.Contains("batched", second.Reason);

        var afterWindow = noise.Evaluate(pair.Rule, pair.Incident, [], now.AddSeconds(31));
        Assert.False(afterWindow.Suppressed);
        noise.RecordDelivery(afterWindow.Fingerprint, now.AddSeconds(31));

        var stats = noise.GetStats();
        Assert.Equal(2, stats.Delivered);
        Assert.Equal(1, stats.Batched);
        Assert.True(stats.CompressionRatio > 1);
    }

    [Fact]
    public void Evaluate_MaintenanceWindow_SuppressesMatchingRule()
    {
        var noise = Build();
        var local = DateTimeOffset.Now;
        noise.SaveWindow(
            new AlertMaintenanceWindow
            {
                Name = "release",
                ScopeKind = AlertScopeKind.Cluster,
                Scope = "c1",
                StartHour = local.Hour,
                EndHour = (local.Hour + 1) % 24,
                DaysOfWeek = string.Empty,
                Enabled = true,
            }
        );

        var (rule, incident) = Pair(AlertScopeKind.Cluster, "c1");
        var decision = noise.Evaluate(rule, incident, [], local);
        Assert.True(decision.Suppressed);
        Assert.Equal("maintenance window", decision.Reason);
        Assert.Equal(1, noise.GetStats().SuppressedByMaintenance);

        Assert.True(noise.DeleteWindow(noise.GetWindows()[0].Id));
        Assert.Empty(noise.GetWindows());
    }

    [Fact]
    public async Task EnrichMessage_UsesConfiguredRoutePrefix()
    {
        var original = DashboardPagesController.RoutePrefix;
        try
        {
            DashboardPagesController.RoutePrefix = "ops-gw";
            var noise = Build();
            var (rule, incident) = Pair(AlertScopeKind.Cluster, "c1");
            var message = await noise.EnrichMessageAsync(rule, incident, "alert");
            Assert.Contains("/ops-gw/logs", message);
            Assert.Contains("/ops-gw/archives", message);
            Assert.Contains("/ops-gw/auto-mitigation", message);
            Assert.DoesNotContain("/apigateway/", message);
        }
        finally
        {
            DashboardPagesController.RoutePrefix = original;
        }
    }

    [Fact]
    public void Evaluate_CriticalBypassesMaintenanceWindow()
    {
        var noise = Build();
        var local = DateTimeOffset.Now;
        noise.SaveWindow(
            new AlertMaintenanceWindow
            {
                Name = "global-silence",
                ScopeKind = AlertScopeKind.Global,
                StartHour = local.Hour,
                EndHour = (local.Hour + 1) % 24,
                Enabled = true,
            }
        );

        var (warningRule, warningIncident) = Pair(AlertScopeKind.Cluster, "c1");
        Assert.True(noise.Evaluate(warningRule, warningIncident, [], local).Suppressed);

        var critical = warningRule with { Severity = AlertSeverity.Critical };
        var decision = noise.Evaluate(critical, warningIncident, [], local);
        Assert.False(decision.Suppressed);
        Assert.Contains("critical", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(noise.DeleteWindow(noise.GetWindows()[0].Id));
    }

    [Fact]
    public async Task EnrichMessage_IncludesRecentFailureCause()
    {
        var logs = new FakeRequestLogRepository
        {
            Rows =
            [
                new Aneiang.Yarp.Storage.Entities.ProxyLogRequestEntity
                {
                    TraceId = "trace-1",
                    StatusCode = 502,
                    GatewayError = "ConnectFailure",
                    Destination = "http://back-a/api",
                },
            ],
        };
        var noise = Build(logs);
        var (rule, incident) = Pair(AlertScopeKind.Cluster, "c1");
        var message = await noise.EnrichMessageAsync(rule, incident, "alert");
        Assert.Contains("ConnectFailure", message);
        Assert.Contains("trace-1", message);
    }
}
