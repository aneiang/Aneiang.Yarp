using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Behaviour snapshot for the batch write pipeline extracted out of DynamicYarpConfigService.
/// These pin the semantics that callers rely on: one version bump and one publish per batch,
/// per-item failure isolation, orphan cleanup, and best-effort persistence for deletes.
/// </summary>
public class BatchConfigServiceTests
{
    private static (
        BatchConfigService Svc,
        DynamicConfigState State,
        FakePersister Persister,
        FakePublisher Publisher
    ) Build()
    {
        var state = new DynamicConfigState();
        state.EnsureInitialized();
        var persister = new FakePersister();
        var publisher = new FakePublisher();
        var gate = new SemaphoreSlim(1, 1);
        var svc = new BatchConfigService(
            state,
            gate,
            persister,
            publisher,
            new FakeAuditLog(),
            NullLogger.Instance
        );
        return (svc, state, persister, publisher);
    }

    private static RouteConfig Route(string id, string? cluster = null) =>
        new() { RouteId = id, ClusterId = cluster };

    private static ClusterConfig Cluster(string id) => new() { ClusterId = id };

    private static DynamicRouteConfig DynRoute(string id, string? cluster = null) =>
        new() { Config = Route(id, cluster), ClusterUid = cluster };

    private static DynamicClusterConfig DynCluster(string id) => new() { Config = Cluster(id) };

    // ---------- ImportBatchAsync ----------

    [Fact]
    public async Task ImportBatch_EmptyInput_IsNoOp_WithoutVersionBumpOrPublish()
    {
        var (svc, state, _, pub) = Build();

        var result = await svc.ImportBatchAsync(
            Array.Empty<ClusterConfig>(),
            Array.Empty<RouteConfig>()
        );

        Assert.True(result.Success);
        Assert.Equal(0, state.Version);
        Assert.Equal(0, pub.PublishCount);
    }

    [Fact]
    public async Task ImportBatch_AddsClustersAndRoutes_WithOneVersionBumpAndOnePublish()
    {
        var (svc, state, persister, pub) = Build();

        var result = await svc.ImportBatchAsync(
            new[] { Cluster("c1"), Cluster("c2") },
            new[] { Route("r1", "c1"), Route("r2", "c2") }
        );

        Assert.True(result.Success);
        Assert.Equal(2, state.Config.Clusters.Count);
        Assert.Equal(2, state.Config.Routes.Count);
        // ResolveClusterUid returns the cluster's internal UID, not the raw cluster id.
        Assert.Equal(state.Config.Clusters[0].ClusterUid, state.Config.Routes[0].ClusterUid);
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
        Assert.Equal(1, persister.SaveCount);
    }

    [Fact]
    public async Task ImportBatch_ExistingIds_UpdateInPlace_PreservingIdentity()
    {
        var (svc, state, _, _) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Routes.Add(DynRoute("r1", "c1"));
        var clusterUid = state.Config.Clusters[0].ClusterUid;
        var routeUid = state.Config.Routes[0].RouteUid;

        await svc.ImportBatchAsync(new[] { Cluster("c1") }, new[] { Route("r1", "c1") });

        Assert.Single(state.Config.Clusters);
        Assert.Single(state.Config.Routes);
        Assert.Equal(clusterUid, state.Config.Clusters[0].ClusterUid);
        Assert.Equal(routeUid, state.Config.Routes[0].RouteUid);
    }

    [Fact]
    public async Task ImportBatch_NormalizesMissingRouteOrder_ToMaxValue()
    {
        var (svc, state, _, _) = Build();

        await svc.ImportBatchAsync(Array.Empty<ClusterConfig>(), new[] { Route("r1") });

        Assert.Equal(int.MaxValue, state.Config.Routes[0].Config.Order);
    }

    // ---------- BatchDeleteClustersAsync ----------

    [Fact]
    public async Task BatchDeleteClusters_ReferencedCluster_IsRefused_AndLeftIntact()
    {
        var (svc, state, _, pub) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Routes.Add(DynRoute("r1", "c1"));

        var result = await svc.BatchDeleteClustersAsync(new[] { "c1" });

        Assert.Equal(1, result.Failed);
        Assert.False(result.Items[0].Success);
        Assert.Single(state.Config.Clusters);
        Assert.Equal(0, state.Version);
        Assert.Equal(0, pub.PublishCount);
    }

    [Fact]
    public async Task BatchDeleteClusters_UnreferencedCluster_Deleted_WithOnePublish()
    {
        var (svc, state, persister, pub) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));

        var result = await svc.BatchDeleteClustersAsync(new[] { "c1" });

        Assert.Equal(1, result.Succeeded);
        Assert.Empty(state.Config.Clusters);
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
        Assert.Equal(1, persister.SaveCount);
    }

    [Fact]
    public async Task BatchDeleteClusters_MixedBatch_IsolatesPerItemFailures()
    {
        var (svc, state, _, _) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Clusters.Add(DynCluster("c2"));
        state.Config.Routes.Add(DynRoute("r1", "c2")); // c2 referenced

        var result = await svc.BatchDeleteClustersAsync(new[] { "c1", "c2", "missing" });

        Assert.Equal(1, result.Succeeded);
        Assert.Equal(2, result.Failed);
        Assert.Single(state.Config.Clusters);
        Assert.Equal("c2", state.Config.Clusters[0].Config.ClusterId);
    }

    // ---------- BatchDeleteRoutesAsync ----------

    [Fact]
    public async Task BatchDeleteRoutes_RemovesRoutes_AndCleansOrphans_WhenRequested()
    {
        var (svc, state, _, _) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Routes.Add(DynRoute("r1", "c1"));

        var result = await svc.BatchDeleteRoutesAsync(new[] { "r1" }, removeOrphanedClusters: true);

        Assert.Equal(1, result.Succeeded);
        Assert.Empty(state.Config.Routes);
        Assert.Empty(state.Config.Clusters);
    }

    [Fact]
    public async Task BatchDeleteRoutes_KeepsCluster_WhenAnotherRouteStillReferencesIt()
    {
        var (svc, state, _, _) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Routes.Add(DynRoute("r1", "c1"));
        state.Config.Routes.Add(DynRoute("r2", "c1"));

        await svc.BatchDeleteRoutesAsync(new[] { "r1" }, removeOrphanedClusters: true);

        Assert.Single(state.Config.Routes);
        Assert.Single(state.Config.Clusters);
    }

    [Fact]
    public async Task BatchDeleteRoutes_OrphanCleanupOff_LeavesClusterIntact()
    {
        var (svc, state, _, _) = Build();
        state.Config.Clusters.Add(DynCluster("c1"));
        state.Config.Routes.Add(DynRoute("r1", "c1"));

        await svc.BatchDeleteRoutesAsync(new[] { "r1" });

        Assert.Empty(state.Config.Routes);
        Assert.Single(state.Config.Clusters);
    }

    // ---------- BatchSetRoutesEnabledAsync ----------

    [Fact]
    public async Task BatchSetRoutesEnabled_ChangesState_WithOnePublish()
    {
        var (svc, state, _, pub) = Build();
        state.Config.Routes.Add(DynRoute("r1"));
        state.Config.Routes.Add(DynRoute("r2"));

        var result = await svc.BatchSetRoutesEnabledAsync(new[] { "r1", "r2" }, false);

        Assert.Equal(2, result.Succeeded);
        Assert.All(state.Config.Routes, r => Assert.False(r.Enabled));
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
    }

    [Fact]
    public async Task BatchSetRoutesEnabled_AlreadyInTargetState_ReportsAlready_AndStillBumps()
    {
        var (svc, state, _, pub) = Build();
        state.Config.Routes.Add(DynRoute("r1")); // Enabled = true by default

        var result = await svc.BatchSetRoutesEnabledAsync(new[] { "r1" }, true);

        Assert.True(result.Items[0].Success);
        Assert.Contains("already enabled", result.Items[0].Message);
        // Existing behaviour: "already in target state" counts as Success, so the
        // changed count is non-zero and the batch still publishes once. Pinned here
        // so a future optimisation of this quirk is a deliberate, visible change.
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
    }

    [Fact]
    public async Task BatchSetRoutesEnabled_MissingRoute_IsReportedAsFailure()
    {
        var (svc, _, _, _) = Build();

        var result = await svc.BatchSetRoutesEnabledAsync(new[] { "missing" }, false);

        Assert.Equal(1, result.Failed);
        Assert.Contains("not found", result.Items[0].Message);
    }

    // ---------- ReplaceAllConfig ----------

    [Fact]
    public async Task ReplaceAll_OverwritesWorkingSet_WithOneVersionBump()
    {
        var (svc, state, persister, pub) = Build();
        state.Config.Routes.Add(DynRoute("old"));
        state.Config.Clusters.Add(DynCluster("oldc"));

        await svc.ReplaceAllConfig(new[] { Route("new", "newc") }, new[] { Cluster("newc") });

        Assert.Single(state.Config.Routes);
        Assert.Single(state.Config.Clusters);
        Assert.Equal("new", state.Config.Routes[0].Config.RouteId);
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
        Assert.Equal(1, persister.SaveCount);
    }

    [Fact]
    public async Task ReplaceAll_PreservesIdentityOfReusedIds()
    {
        var (svc, state, _, _) = Build();
        state.Config.Routes.Add(DynRoute("r1", "c1"));
        state.Config.Clusters.Add(DynCluster("c1"));
        var routeUid = state.Config.Routes[0].RouteUid;
        var clusterUid = state.Config.Clusters[0].ClusterUid;

        await svc.ReplaceAllConfig(new[] { Route("r1", "c1") }, new[] { Cluster("c1") });

        Assert.Equal(routeUid, state.Config.Routes[0].RouteUid);
        Assert.Equal(clusterUid, state.Config.Clusters[0].ClusterUid);
    }

    [Fact]
    public async Task ReplaceAllIfVersion_RejectsStaleVersion_WithoutPublish()
    {
        var (svc, state, persister, pub) = Build();

        Assert.False(
            await svc.ReplaceAllConfigIfVersionAsync(99, [Route("r1", "c1")], [Cluster("c1")])
        );
        Assert.Empty(state.Config.Routes);
        Assert.Equal(0, state.Version);
        Assert.Equal(0, pub.PublishCount);
        Assert.Equal(0, persister.SaveCount);

        Assert.True(
            await svc.ReplaceAllConfigIfVersionAsync(0, [Route("r1", "c1")], [Cluster("c1")])
        );
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
        Assert.Equal(1, persister.SaveCount);

        Assert.False(
            await svc.ReplaceAllConfigIfVersionAsync(0, [Route("r2", "c2")], [Cluster("c2")])
        );
        Assert.Equal(1, state.Version);
        Assert.Equal(1, pub.PublishCount);
    }

    // ---------- fakes ----------

    private sealed class FakePersister : IDynamicConfigPersister
    {
        public int SaveCount { get; private set; }

        public Task<GatewayDynamicConfig> LoadAsync() =>
            Task.FromResult(new GatewayDynamicConfig());

        public Task SaveAsync(
            GatewayDynamicConfig config,
            string operationName,
            string? targetName = null
        )
        {
            SaveCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakePublisher : IDynamicConfigPublisher
    {
        public int PublishCount { get; private set; }
        public long LastVersion { get; private set; }

        public void Publish(GatewayDynamicConfig config, long version)
        {
            PublishCount++;
            LastVersion = version;
        }

        public ClusterConfig SanitizeCluster(ClusterConfig cluster) => cluster;
    }

    private sealed class FakeAuditLog : IConfigChangeAuditLog
    {
        public void Record(ConfigChangeAudit entry) { }

        public void RecordSuccess(
            string action,
            string target,
            string? operatorName = null,
            string? clientIp = null,
            object? before = null,
            object? after = null
        ) { }

        public void RecordFailure(
            string action,
            string target,
            string errorMessage,
            string? operatorName = null
        ) { }

        public IReadOnlyList<ConfigChangeAudit> GetRecent(int count = 50) =>
            Array.Empty<ConfigChangeAudit>();

        public (IReadOnlyList<ConfigChangeAudit> Entries, int Total) GetPage(
            int page = 1,
            int pageSize = 50,
            string? action = null
        ) => (Array.Empty<ConfigChangeAudit>(), 0);

        public int Count => 0;
        public long EvictedCount => 0;

        public bool TryDequeuePendingNotification(out PendingNotification notification)
        {
            notification = default;
            return false;
        }

        public void InvokeOnConfigChanged(
            string eventType,
            string target,
            string? @operator,
            object? details
        ) { }

        public event Action<string, string, string?, object?>? OnConfigChanged
        {
            add { }
            remove { }
        }
    }
}
