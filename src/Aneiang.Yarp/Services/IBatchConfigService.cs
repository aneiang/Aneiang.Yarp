using Aneiang.Yarp.Models;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Atomic batch operations over the dynamic configuration working set. Every method acquires
/// the shared write gate once, applies all per-item mutations, then performs a single
/// version bump, publish, and persistence pass. Extracted from
/// <see cref="DynamicYarpConfigService"/> so the batch semantics can be tested in isolation
/// and the facade can stay thin.
/// </summary>
internal interface IBatchConfigService
{
    /// <summary>
    /// Batch add-or-update clusters and routes under a single lock with one
    /// version bump, one publish, and one persistence pass.
    /// </summary>
    Task<RouteOperationResult> ImportBatchAsync(
        IReadOnlyList<ClusterConfig> clusters,
        IReadOnlyList<RouteConfig> routes,
        string source = "import",
        string? createdBy = "dashboard-user"
    );

    /// <summary>
    /// Atomically delete multiple clusters. Clusters referenced by any route are refused
    /// (per-item failure) and left intact.
    /// </summary>
    Task<BatchOperationResult> BatchDeleteClustersAsync(
        IReadOnlyList<string> clusterIds,
        string? createdBy = "dashboard-user"
    );

    /// <summary>
    /// Atomically delete multiple routes, optionally removing clusters left orphaned.
    /// </summary>
    Task<BatchOperationResult> BatchDeleteRoutesAsync(
        IReadOnlyList<string> routeIds,
        bool removeOrphanedClusters = false,
        string? createdBy = "dashboard-user"
    );

    /// <summary>
    /// Atomically enable or disable multiple routes under a single lock/persist/publish cycle.
    /// </summary>
    Task<BatchOperationResult> BatchSetRoutesEnabledAsync(
        IReadOnlyList<string> routeIds,
        bool enabled,
        string? createdBy = "dashboard-user"
    );

    /// <summary>
    /// Replace all routes and clusters in one batch operation (used for rollback).
    /// </summary>
    Task ReplaceAllConfig(
        IReadOnlyList<RouteConfig> newRoutes,
        IReadOnlyList<ClusterConfig> newClusters,
        string source = "rollback",
        string? createdBy = "dashboard-user"
    );

    /// <summary>
    /// Atomically replaces all routes and clusters only when the config version still equals
    /// <paramref name="expectedVersion"/>. Returns false when another writer published first.
    /// </summary>
    Task<bool> ReplaceAllConfigIfVersionAsync(
        long expectedVersion,
        IReadOnlyList<RouteConfig> newRoutes,
        IReadOnlyList<ClusterConfig> newClusters,
        string source = "config-plan",
        string? createdBy = "dashboard-user"
    ) => Task.FromResult(false);
}
