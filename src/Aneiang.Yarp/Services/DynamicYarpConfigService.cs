using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services.ProxyConfigHealth;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Dynamic YARP config service: add, update, and delete routes and clusters at runtime.
/// Thread-safe with SemaphoreSlim protection. Delegates CRUD to <see cref="IRouteConfigManager"/>
/// and <see cref="IClusterConfigManager"/>, persistence to <see cref="IDynamicConfigPersister"/>,
/// and snapshot publishing to <see cref="IDynamicConfigPublisher"/>.
/// </summary>
public class DynamicYarpConfigService : IDynamicYarpConfigService, IHostedService
{
    private readonly ILogger<DynamicYarpConfigService> _logger;
    private readonly SemaphoreSlim _semaphore;

    private readonly DynamicConfigState _state;
    private readonly IDynamicConfigPersister _persister;
    private readonly IDynamicConfigPublisher _publisher;
    private readonly IRouteConfigManager _routeManager;
    private readonly IClusterConfigManager _clusterManager;
    private readonly IBatchConfigService _batchService;
    private readonly IConfigLifecycleService _lifecycle;

    public DynamicYarpConfigService(
        AneiangProxyConfigProvider configProvider,
        IRouteRepository routeRepo,
        IClusterRepository clusterRepo,
        IConfigChangeAuditLog auditLog,
        ILoggerFactory loggerFactory,
        IGatewaySnapshotCompiler snapshotCompiler,
        IGatewaySnapshotPublisher snapshotPublisher,
        IConfigValidator configValidator,
        IProxyConfigErrorStore errorStore,
        IStorageEnvironmentResolver environments
    )
    {
        _logger = loggerFactory.CreateLogger<DynamicYarpConfigService>();
        _semaphore = new SemaphoreSlim(1, 1);
        _state = new DynamicConfigState();

        _persister = new DynamicConfigPersister(
            routeRepo,
            clusterRepo,
            loggerFactory.CreateLogger<DynamicConfigPersister>()
        );
        _publisher = new DynamicConfigPublisher(
            configProvider,
            snapshotCompiler,
            snapshotPublisher,
            configValidator,
            errorStore,
            environments,
            loggerFactory.CreateLogger<DynamicConfigPublisher>()
        );

        _routeManager = new RouteConfigManager(
            _state,
            _semaphore,
            _persister,
            _publisher,
            auditLog,
            loggerFactory.CreateLogger<RouteConfigManager>()
        );
        _clusterManager = new ClusterConfigManager(
            configProvider,
            _state,
            _semaphore,
            _persister,
            _publisher,
            auditLog,
            loggerFactory.CreateLogger<ClusterConfigManager>()
        );

        _batchService = new BatchConfigService(
            _state,
            _semaphore,
            _persister,
            _publisher,
            auditLog,
            _logger
        );
        _lifecycle = new ConfigLifecycleService(
            _state,
            _semaphore,
            _persister,
            _publisher,
            environments,
            _logger
        );

        // Capture static config from the provider's initial snapshot.
        var initialConfig = configProvider.GetConfig();
        _state.StaticRoutes = initialConfig.Routes ?? Array.Empty<RouteConfig>();
        _state.StaticClusters = initialConfig.Clusters ?? Array.Empty<ClusterConfig>();
    }

    #region IHostedService

    /// <summary>
    /// Initializes a new instance of the <see cref="DynamicYarpConfigService"/> class.
    /// </summary>
    Task IHostedService.StartAsync(CancellationToken cancellationToken) =>
        _lifecycle.LoadOnStartupAsync();

    /// <summary>
    /// Stops the hosted service.
    /// </summary>
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    #endregion


    #region IDynamicYarpConfigService delegation

    /// <inheritdoc />
    public Task<EnvironmentSwitchResult> SwitchEnvironmentAsync(
        string environment,
        CancellationToken cancellationToken = default
    ) => _lifecycle.SwitchEnvironmentAsync(environment, cancellationToken);

    /// <inheritdoc />
    public IReadOnlyList<RouteConfig> GetRoutes() => _routeManager.GetRoutes();

    public IReadOnlyList<ClusterConfig> GetClusters() => _clusterManager.GetClusters();

    public ClusterConfig? GetCluster(string clusterId) => _clusterManager.GetCluster(clusterId);

    public GatewayDynamicConfig? GetDynamicConfig() => _state.Config;

    public Task<RouteOperationResult> TryAddRoute(
        RegisterRouteRequest request,
        string source = "dynamic",
        string? createdBy = null
    ) => _routeManager.TryAddRoute(request, source, createdBy);

    public Task<RouteOperationResult> TryAddRouteConfig(
        RouteConfig route,
        string source = "dashboard",
        string? createdBy = "dashboard-user"
    ) => _routeManager.TryAddRouteConfig(route, source, createdBy);

    public Task<RouteOperationResult> TryRemoveRoute(
        string routeName,
        string? clientIp = null,
        bool removeOrphanedCluster = true
    ) => _routeManager.TryRemoveRoute(routeName, clientIp, removeOrphanedCluster);

    public Task<RouteOperationResult> TryRenameRoute(
        string oldRouteId,
        string newRouteId,
        RegisterRouteRequest request,
        string source = "dashboard",
        string? createdBy = "dashboard-user"
    ) => _routeManager.TryRenameRoute(oldRouteId, newRouteId, request, source, createdBy);

    public Task<RouteOperationResult> TrySetRouteEnabled(
        string routeId,
        bool enabled,
        string? createdBy = "dashboard-user"
    ) => _routeManager.TrySetRouteEnabled(routeId, enabled, createdBy);

    public Task<RouteOperationResult> TryAddClusterConfig(
        ClusterConfig cluster,
        string source = "dashboard",
        string? createdBy = "dashboard-user"
    ) => _clusterManager.TryAddClusterConfig(cluster, source, createdBy);

    public Task<RouteOperationResult> TryAddCluster(
        string clusterId,
        Dictionary<string, string> destinations,
        string? loadBalancingPolicy = null,
        Models.HealthCheckConfig? healthCheck = null,
        string source = "dynamic",
        string? createdBy = null,
        Dictionary<string, string>? metadata = null
    ) =>
        _clusterManager.TryAddCluster(
            clusterId,
            destinations,
            loadBalancingPolicy,
            healthCheck,
            source,
            createdBy,
            metadata
        );

    public Task<RouteOperationResult> TryAddCluster(
        CreateClusterRequest request,
        string source = "dynamic",
        string? createdBy = null
    ) => _clusterManager.TryAddCluster(request, source, createdBy);

    public Task<RouteOperationResult> TryUpdateCluster(
        string clusterId,
        UpdateClusterRequest request
    ) => _clusterManager.TryUpdateCluster(clusterId, request);

    public Task<RouteOperationResult> TryRemoveCluster(string clusterId) =>
        _clusterManager.TryRemoveCluster(clusterId);

    public Task<RouteOperationResult> TryRenameCluster(
        string oldClusterId,
        string newClusterId,
        Dictionary<string, string> destinations,
        string? loadBalancingPolicy = null,
        Models.HealthCheckConfig? healthCheck = null,
        string source = "dashboard",
        string? createdBy = "dashboard-user"
    ) =>
        _clusterManager.TryRenameCluster(
            oldClusterId,
            newClusterId,
            destinations,
            loadBalancingPolicy,
            healthCheck,
            source,
            createdBy
        );

    #endregion

    #region RefreshConfig / SaveDynamicConfig

    /// <summary>
    /// Refreshes the configuration by republishing the current state.
    /// </summary>
    public void RefreshConfig()
    {
        _semaphore.Wait();
        try
        {
            _publisher.Publish(_state.Config, _state.Version);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Saves the dynamic configuration to persistence.
    /// </summary>
    public async Task SaveDynamicConfig()
    {
        await _semaphore.WaitAsync();
        try
        {
            await _persister.SaveAsync(_state.Config, "SaveDynamicConfig");
        }
        finally
        {
            _semaphore.Release();
        }
    }

    #endregion

    #region Batch operations (delegated to IBatchConfigService)

    /// <inheritdoc />
    public Task<RouteOperationResult> ImportBatchAsync(
        IReadOnlyList<ClusterConfig> clusters,
        IReadOnlyList<RouteConfig> routes,
        string source = "import",
        string? createdBy = "dashboard-user"
    ) => _batchService.ImportBatchAsync(clusters, routes, source, createdBy);

    /// <inheritdoc />
    public Task<BatchOperationResult> BatchDeleteClustersAsync(
        IReadOnlyList<string> clusterIds,
        string? createdBy = "dashboard-user"
    ) => _batchService.BatchDeleteClustersAsync(clusterIds, createdBy);

    /// <inheritdoc />
    public Task<BatchOperationResult> BatchDeleteRoutesAsync(
        IReadOnlyList<string> routeIds,
        bool removeOrphanedClusters = false,
        string? createdBy = "dashboard-user"
    ) => _batchService.BatchDeleteRoutesAsync(routeIds, removeOrphanedClusters, createdBy);

    /// <inheritdoc />
    public Task<BatchOperationResult> BatchSetRoutesEnabledAsync(
        IReadOnlyList<string> routeIds,
        bool enabled,
        string? createdBy = "dashboard-user"
    ) => _batchService.BatchSetRoutesEnabledAsync(routeIds, enabled, createdBy);

    /// <inheritdoc />
    public Task ReplaceAllConfig(
        IReadOnlyList<RouteConfig> newRoutes,
        IReadOnlyList<ClusterConfig> newClusters,
        string source = "rollback",
        string? createdBy = "dashboard-user"
    ) => _batchService.ReplaceAllConfig(newRoutes, newClusters, source, createdBy);

    /// <inheritdoc />
    public Task<bool> ReplaceAllConfigIfVersionAsync(
        long expectedVersion,
        IReadOnlyList<RouteConfig> newRoutes,
        IReadOnlyList<ClusterConfig> newClusters,
        string source = "config-plan",
        string? createdBy = "dashboard-user"
    ) =>
        _batchService.ReplaceAllConfigIfVersionAsync(
            expectedVersion,
            newRoutes,
            newClusters,
            source,
            createdBy
        );

    #endregion


    #region Heartbeat

    /// <summary>
    /// Updates the heartbeat timestamp for a route's cluster.
    /// </summary>
    /// <param name="routeName">The route name.</param>
    /// <param name="clientIp">The client IP.</param>
    /// <returns>True if the heartbeat was updated.</returns>
    public bool UpdateHeartbeat(string routeName, string? clientIp = null)
    {
        _semaphore.Wait();
        try
        {
            _state.EnsureInitialized();
            var route = _state.Config.Routes.FirstOrDefault(r =>
                (r.Config.RouteId ?? string.Empty).Equals(
                    routeName,
                    StringComparison.OrdinalIgnoreCase
                )
            );
            if (route == null)
                return false;
            var cluster = _state.Config.Clusters.FirstOrDefault(c =>
                (c.Config.ClusterId ?? string.Empty).Equals(
                    route.Config.ClusterId ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase
                )
            );
            if (cluster != null)
            {
                cluster.LastHeartbeat = DateTime.Now;
                return true;
            }
            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    #endregion
}
