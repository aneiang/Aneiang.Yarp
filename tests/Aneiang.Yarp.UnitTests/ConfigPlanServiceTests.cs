using System.Collections.Immutable;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure.Policies;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Covers the S2 dry-run plan: candidate compilation without publication, impact/traffic
/// estimation, blocking errors, capacity/timeout/masking warnings and optimistic apply.
/// All checks are local and deterministic.
/// </summary>
public class ConfigPlanServiceTests
{
    private static (
        ConfigPlanService Service,
        FakeDynamicConfig Config,
        FakePublisher Publisher,
        FakeLogRepository Logs
    ) Build(
        List<RouteConfig>? routes = null,
        List<ClusterConfig>? clusters = null,
        List<ProxyLogEndpointStat>? stats = null
    )
    {
        var config = new FakeDynamicConfig(routes ?? [], clusters ?? []);
        var publisher = new FakePublisher();
        var plans = new GatewayPluginExecutionPlanProvider(
            publisher,
            NullLogger<GatewayPluginExecutionPlanProvider>.Instance
        );
        var logs = new FakeLogRepository(stats ?? []);
        var validator = new ConfigurationValidator(config, new FakePolicyCatalog());
        var service = new ConfigPlanService(
            config,
            new FakeCompiler(),
            publisher,
            plans,
            validator,
            logs
        );
        return (service, config, publisher, logs);
    }

    private static JsonElement FullConfig(string routesJson, string clustersJson) =>
        JsonDocument
            .Parse(
                $"{{\"ReverseProxy\":{{\"Routes\":{{{routesJson}}},\"Clusters\":{{{clustersJson}}}}}}}"
            )
            .RootElement.Clone();

    private static ClusterConfig Cluster(string id, params (string Name, string Address)[] dests) =>
        new()
        {
            ClusterId = id,
            Destinations = dests.ToDictionary(
                d => d.Name,
                d => new DestinationConfig { Address = d.Address },
                StringComparer.OrdinalIgnoreCase
            ),
        };

    private static RouteConfig Route(
        string id,
        string clusterId,
        string path,
        int order = 0,
        TimeSpan? timeout = null
    ) =>
        new()
        {
            RouteId = id,
            ClusterId = clusterId,
            Order = order,
            Timeout = timeout,
            Match = new RouteMatch { Path = path },
        };

    [Fact]
    public async Task CreatePlan_EmptyDestinations_ProducesBlockingError()
    {
        var (service, config, publisher, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api\"}}",
            "\"c1\":{\"Destinations\":{}}"
        );

        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );

        Assert.True(report.HasErrors);
        Assert.False(report.CanApply);
        Assert.Contains(report.Findings, f =>
            f.Severity == "error" && f.Field.Contains("Destinations")
        );
        Assert.Empty(config.Replacements);
        Assert.Null(publisher.Published);
    }

    [Fact]
    public async Task CreatePlan_UnknownPolicy_IsReportedAsError()
    {
        var (service, _, _, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api\"},\"AuthorizationPolicy\":\"missing-policy\"}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );

        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );

        Assert.True(report.HasErrors);
        Assert.Contains(report.Findings, f =>
            f.Severity == "error" && f.Field.Contains("AuthorizationPolicy")
        );
    }

    [Fact]
    public async Task CreatePlan_TimeoutBelowP95_AndCapacityDrop_AreWarnings()
    {
        var (service, _, _, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"), ("b", "http://b"), ("c", "http://c"))],
            [
                new ProxyLogEndpointStat
                {
                    RouteId = "r1",
                    TotalCount = 100,
                    P95LatencyMs = 900,
                },
            ]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api\"},\"Timeout\":\"00:00:00.200\"}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );

        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );

        Assert.False(report.HasErrors);
        Assert.Contains(report.Findings, f =>
            f.Severity == "warning" && f.Field.Contains("Timeout")
        );
        Assert.Contains(report.Findings, f => f.Severity == "warning" && f.Message.Contains("50%"));
        Assert.True(report.Compiled);
        Assert.Equal(100, report.AffectedTraffic.AffectedRequests);
    }

    [Fact]
    public async Task CreatePlan_HigherPrioritySamePath_ReportsShadowing()
    {
        var (service, _, _, _) = Build(
            [Route("r1", "c1", "/api/orders", order: 10)],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Order\":10,\"Match\":{\"Path\":\"/api/orders\"}},"
                + "\"r2\":{\"ClusterId\":\"c1\",\"Order\":1,\"Match\":{\"Path\":\"/api/orders\"}}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );

        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );

        Assert.Contains(report.Findings, f =>
            f.Severity == "warning" && f.Message.Contains("遮蔽")
        );
        Assert.Contains(report.Impact.AddedRoutes, r => r == "r2");
    }

    [Fact]
    public async Task ApplyPlan_VersionGuard_RejectsStaleVersion()
    {
        var (service, config, publisher, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api/v2\"}}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );
        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );
        Assert.True(report.CanApply);

        // Simulate another writer advancing the live snapshot version.
        publisher.Version = 42;
        var (result, conflict) = await service.ApplyPlanAsync(
            report.PlanId,
            report.ExpectedVersion
        );

        Assert.True(conflict);
        Assert.False(result!.Success);
        Assert.Empty(config.Replacements);
    }

    [Fact]
    public async Task ApplyPlan_ValidVersion_PublishesWithConfigPlanSource()
    {
        var (service, config, publisher, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api/v2\"}}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );
        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );

        var (result, conflict) = await service.ApplyPlanAsync(
            report.PlanId,
            report.ExpectedVersion
        );

        Assert.False(conflict);
        Assert.True(result!.Success);
        Assert.Equal("config-plan", config.Replacements.Single().Source);
        Assert.Single(config.Replacements.Single().Routes);
        Assert.Equal("/api/v2", config.Replacements.Single().Routes[0].Match?.Path);
    }

    [Fact]
    public async Task ApplyPlan_AtomicCas_RejectsConcurrentWriter()
    {
        var (service, config, _, _) = Build(
            [Route("r1", "c1", "/api")],
            [Cluster("c1", ("a", "http://a"))]
        );
        var candidate = FullConfig(
            "\"r1\":{\"ClusterId\":\"c1\",\"Match\":{\"Path\":\"/api/v2\"}}",
            "\"c1\":{\"Destinations\":{\"a\":{\"Address\":\"http://a\"}}}"
        );
        var report = await service.CreatePlanAsync(
            new ConfigPlanRequest { Kind = "full", Config = candidate }
        );
        Assert.True(report.CanApply);

        // Another writer advances the authoritative config gate after the fast-path check.
        config.Version = report.ExpectedVersion + 1;
        var (result, conflict) = await service.ApplyPlanAsync(
            report.PlanId,
            report.ExpectedVersion
        );

        Assert.True(conflict);
        Assert.False(result!.Success);
        Assert.Empty(config.Replacements);
    }

    // ── Test doubles ──

    private sealed class FakeDynamicConfig : IDynamicYarpConfigService
    {
        private readonly List<RouteConfig> _routes;
        private readonly List<ClusterConfig> _clusters;
        public List<(
            IReadOnlyList<RouteConfig> Routes,
            IReadOnlyList<ClusterConfig> Clusters,
            string Source
        )> Replacements { get; } = new();

        public FakeDynamicConfig(List<RouteConfig> routes, List<ClusterConfig> clusters)
        {
            _routes = routes;
            _clusters = clusters;
        }

        public IReadOnlyList<RouteConfig> GetRoutes() => _routes;

        public IReadOnlyList<ClusterConfig> GetClusters() => _clusters;

        public ClusterConfig? GetCluster(string clusterId) =>
            _clusters.FirstOrDefault(c =>
                string.Equals(c.ClusterId, clusterId, StringComparison.OrdinalIgnoreCase)
            );

        public long Version = 1;

        public Task ReplaceAllConfig(
            IReadOnlyList<RouteConfig> newRoutes,
            IReadOnlyList<ClusterConfig> newClusters,
            string source = "rollback",
            string? createdBy = "dashboard-user"
        )
        {
            _routes.Clear();
            _routes.AddRange(newRoutes);
            _clusters.Clear();
            _clusters.AddRange(newClusters);
            Version++;
            Replacements.Add((newRoutes, newClusters, source));
            return Task.CompletedTask;
        }

        public Task<bool> ReplaceAllConfigIfVersionAsync(
            long expectedVersion,
            IReadOnlyList<RouteConfig> newRoutes,
            IReadOnlyList<ClusterConfig> newClusters,
            string source = "config-plan",
            string? createdBy = "dashboard-user"
        )
        {
            if (Version != expectedVersion)
                return Task.FromResult(false);
            _routes.Clear();
            _routes.AddRange(newRoutes);
            _clusters.Clear();
            _clusters.AddRange(newClusters);
            Version++;
            Replacements.Add((newRoutes, newClusters, source));
            return Task.FromResult(true);
        }

        public GatewayDynamicConfig? GetDynamicConfig() => null;

        public Task<RouteOperationResult> TryAddRoute(
            RegisterRouteRequest request,
            string source = "dynamic",
            string? createdBy = null
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryAddRouteConfig(
            RouteConfig route,
            string source = "dashboard",
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryAddClusterConfig(
            ClusterConfig cluster,
            string source = "dashboard",
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryRemoveRoute(
            string routeName,
            string? clientIp = null,
            bool removeOrphanedCluster = true
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryAddCluster(
            string clusterId,
            Dictionary<string, string> destinations,
            string? loadBalancingPolicy = null,
            Aneiang.Yarp.Models.HealthCheckConfig? healthCheck = null,
            string source = "dynamic",
            string? createdBy = null,
            Dictionary<string, string>? metadata = null
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryAddCluster(
            CreateClusterRequest request,
            string source = "dynamic",
            string? createdBy = null
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryUpdateCluster(
            string clusterId,
            UpdateClusterRequest request
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TryRemoveCluster(string clusterId) =>
            throw new NotSupportedException();

        public Task<RouteOperationResult> TryRenameCluster(
            string oldClusterId,
            string newClusterId,
            Dictionary<string, string> destinations,
            string? loadBalancingPolicy = null,
            Aneiang.Yarp.Models.HealthCheckConfig? healthCheck = null,
            string source = "dashboard",
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public void RefreshConfig() { }

        public Task SaveDynamicConfig() => Task.CompletedTask;

        public Task<RouteOperationResult> ImportBatchAsync(
            IReadOnlyList<ClusterConfig> clusters,
            IReadOnlyList<RouteConfig> routes,
            string source = "import",
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public bool UpdateHeartbeat(string routeName, string? clientIp = null) => false;

        public Task<RouteOperationResult> TryRenameRoute(
            string oldRouteId,
            string newRouteId,
            RegisterRouteRequest request,
            string source = "dashboard",
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<RouteOperationResult> TrySetRouteEnabled(
            string routeId,
            bool enabled,
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<BatchOperationResult> BatchDeleteClustersAsync(
            IReadOnlyList<string> clusterIds,
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<BatchOperationResult> BatchDeleteRoutesAsync(
            IReadOnlyList<string> routeIds,
            bool removeOrphanedClusters = false,
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<BatchOperationResult> BatchSetRoutesEnabledAsync(
            IReadOnlyList<string> routeIds,
            bool enabled,
            string? createdBy = "dashboard-user"
        ) => throw new NotSupportedException();

        public Task<EnvironmentSwitchResult> SwitchEnvironmentAsync(
            string environment,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }

    private sealed class FakePublisher : IGatewaySnapshotPublisher
    {
        public long Version = 1;
        public GatewaySnapshot? Published;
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

        public GatewaySnapshot Publish(GatewaySnapshot snapshot) => Published = snapshot;
    }

    private sealed class FakeCompiler : IGatewaySnapshotCompiler
    {
        public Task<GatewaySnapshot> CompileAsync(
            IReadOnlyList<RouteConfig> routes,
            IReadOnlyList<ClusterConfig> clusters,
            long version,
            CancellationToken ct = default,
            IReadOnlyList<PluginBindingEntity>? candidateBindings = null
        ) =>
            Task.FromResult(
                new GatewaySnapshot(
                    version,
                    DateTimeOffset.UtcNow,
                    routes.ToImmutableArray(),
                    clusters.ToImmutableArray(),
                    ImmutableDictionary<string, ImmutableArray<PluginBindingSnapshot>>.Empty,
                    ImmutableDictionary<string, ImmutableArray<PluginBindingSnapshot>>.Empty,
                    routes.ToImmutableDictionary(
                        r => r.RouteId ?? string.Empty,
                        r => RouteExecutionPlan.Empty(r.RouteId ?? string.Empty)
                    ),
                    ImmutableDictionary<string, ClusterExecutionPlan>.Empty
                )
            );
    }

    private sealed class FakePolicyCatalog : IGatewayPolicyCatalog
    {
        public IReadOnlyList<GatewayPolicyInfo> GetPolicies(GatewayPolicyKind kind) => [];

        public IReadOnlyList<GatewayPolicyInfo> GetAll() => [];

        public Task<PolicyResolution> ResolveAsync(GatewayPolicyKind kind, string? name) =>
            Task.FromResult(new PolicyResolution(PolicyResolutionStatus.Unknown, name));
    }

    private sealed class FakeLogRepository : IProxyLogRepository
    {
        private readonly List<ProxyLogEndpointStat> _stats;

        public FakeLogRepository(List<ProxyLogEndpointStat> stats) => _stats = stats;

        public Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
            DateTime startTime,
            string? clusterId = null,
            CancellationToken ct = default
        ) => Task.FromResult(_stats.Where(s => s.RouteId != null).ToList());

        public Task WriteBatchAsync(
            IReadOnlyList<ProxyLogMetaEntity> metaEntries,
            IReadOnlyList<ProxyLogBodyEntity?> bodyEntries,
            CancellationToken ct = default
        ) => Task.CompletedTask;

        public Task RecordRequestStartedAsync(
            ProxyLogRequestStart start,
            CancellationToken ct = default
        ) => Task.CompletedTask;

        public Task DiscardRequestStartedAsync(string traceId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchRequestsAsync(
            ProxyLogRequestQuery query,
            CancellationToken ct = default
        ) => Task.FromResult<(List<ProxyLogRequestEntity>, int)>(([], 0));

        public Task<ProxyLogFilterOptions> GetRequestFilterOptionsAsync(
            CancellationToken ct = default
        ) => Task.FromResult(new ProxyLogFilterOptions());

        public Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(
            long metaId,
            CancellationToken ct = default
        ) => Task.FromResult<ProxyLogBodyEntity?>(null);

        public Task<ProxyLogMetaEntity?> GetMetaByIdAsync(
            long metaId,
            CancellationToken ct = default
        ) => Task.FromResult<ProxyLogMetaEntity?>(null);

        public Task<(List<ProxyLogMetaEntity> Items, int TotalCount)> SearchAsync(
            int page,
            int pageSize,
            string? routeId = null,
            string? clusterId = null,
            string? level = null,
            int? statusCodeMin = null,
            int? statusCodeMax = null,
            DateTime? startTime = null,
            DateTime? endTime = null,
            string? keyword = null,
            string? eventType = null,
            string? upstreamPath = null,
            string? traceId = null,
            CancellationToken ct = default
        ) => Task.FromResult<(List<ProxyLogMetaEntity>, int)>(([], 0));

        public Task CleanupAsync(
            int metaRetentionDays,
            int bodyRetentionDays,
            CancellationToken ct = default
        ) => Task.CompletedTask;

        public Task CheckpointAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ProxyLogStatsResult> GetStatsAsync(
            int recentMinutes,
            CancellationToken ct = default
        ) => Task.FromResult(new ProxyLogStatsResult());

        public Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
            DateTime startTime,
            CancellationToken ct = default
        ) => Task.FromResult<List<ProxyLogTrafficBucket>>([]);

        public Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
            DateTime startTime,
            int count,
            CancellationToken ct = default
        ) => Task.FromResult<List<ProxyLogRouteIssue>>([]);

        public Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
            DateTime startTime,
            int bucketMinutes,
            string? clusterId = null,
            CancellationToken ct = default
        ) => Task.FromResult<List<ProxyLogStatusBucket>>([]);

        public Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
            DateTime startTime,
            int bucketMinutes,
            double thresholdMs,
            string? clusterId = null,
            CancellationToken ct = default
        ) => Task.FromResult<List<ProxyLogSlowEndpointBucket>>([]);

        public IAsyncEnumerable<ProxyLogExportEntry> StreamForExportAsync(
            ProxyLogExportQuery query,
            CancellationToken ct = default
        ) => EmptyAsync();

        private static async IAsyncEnumerable<ProxyLogExportEntry> EmptyAsync()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
