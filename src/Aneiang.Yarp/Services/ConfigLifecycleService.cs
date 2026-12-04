using Aneiang.Yarp.Models;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Implements configuration lifecycle operations over the shared <see cref="DynamicConfigState"/>.
/// All dependencies are injected so the class is directly constructible in tests.
/// </summary>
internal sealed class ConfigLifecycleService : IConfigLifecycleService
{
    private readonly DynamicConfigState _state;
    private readonly SemaphoreSlim _semaphore;
    private readonly IDynamicConfigPersister _persister;
    private readonly IDynamicConfigPublisher _publisher;
    private readonly IStorageEnvironmentResolver _environments;
    private readonly ILogger _logger;

    public ConfigLifecycleService(
        DynamicConfigState state,
        SemaphoreSlim semaphore,
        IDynamicConfigPersister persister,
        IDynamicConfigPublisher publisher,
        IStorageEnvironmentResolver environments,
        ILogger logger
    )
    {
        _state = state;
        _semaphore = semaphore;
        _persister = persister;
        _publisher = publisher;
        _environments = environments;
        _logger = logger;
    }

    public async Task LoadOnStartupAsync()
    {
        try
        {
            _state.Config = await _persister.LoadAsync();
            await MarkStaticConfigAsync();
            _publisher.Publish(_state.Config, _state.Version);
            _logger.LogInformation(
                "Loaded {RouteCount} routes and {ClusterCount} clusters (dynamic + static) on startup",
                _state.Config.Routes.Count,
                _state.Config.Clusters.Count
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load dynamic config on startup");
            _state.Config = new GatewayDynamicConfig();
        }
    }

    /// <summary>
    /// Marks static routes and clusters from the appsettings config.
    /// </summary>
    private async Task MarkStaticConfigAsync()
    {
        try
        {
            _state.EnsureInitialized();
            var thisStartupStaticRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var thisStartupStaticClusters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var route in _state.StaticRoutes)
                thisStartupStaticRoutes.Add(route.RouteId ?? string.Empty);

            // Only remove routes that came from appsettings.json (config source).
            // Routes added via Dashboard/Api (Source="dashboard"/"dynamic") must survive restart.
            _state.Config.Routes.RemoveAll(r =>
                r.Source == "config"
                && !thisStartupStaticRoutes.Contains(r.Config.RouteId ?? string.Empty)
            );

            var config = _state.Config;
            foreach (var route in _state.StaticRoutes)
            {
                var routeId = route.RouteId ?? string.Empty;
                _state.StaticRouteIds.Add(routeId);
                var normalizedRoute =
                    route.Order == null ? route with { Order = int.MaxValue } : route;
                var existing = config.Routes.FirstOrDefault(r =>
                    string.Equals(r.Config.RouteId, routeId, StringComparison.OrdinalIgnoreCase)
                );
                if (existing == null)
                    config.Routes.Add(
                        new DynamicRouteConfig
                        {
                            Config = normalizedRoute,
                            ClusterUid = _state.ResolveClusterUid(route.ClusterId ?? string.Empty),
                            Source = "config",
                            CreatedAt = DateTime.Now,
                            CreatedBy = "appsettings.json",
                        }
                    );
                else
                {
                    existing.Config = normalizedRoute;
                    existing.ClusterUid = _state.ResolveClusterUid(route.ClusterId ?? string.Empty);
                }
            }

            foreach (var cluster in _state.StaticClusters)
                thisStartupStaticClusters.Add(cluster.ClusterId ?? string.Empty);

            // Only remove clusters that came from appsettings.json (config source).
            _state.Config.Clusters.RemoveAll(c =>
                c.Source == "config"
                && !thisStartupStaticClusters.Contains(c.Config.ClusterId ?? string.Empty)
            );

            foreach (var cluster in _state.StaticClusters)
            {
                var clusterId = cluster.ClusterId ?? string.Empty;
                _state.StaticClusterIds.Add(clusterId);
                var existing = config.Clusters.FirstOrDefault(c =>
                    string.Equals(c.Config.ClusterId, clusterId, StringComparison.OrdinalIgnoreCase)
                );
                if (existing == null)
                    config.Clusters.Add(
                        new DynamicClusterConfig
                        {
                            Config = cluster,
                            Source = "config",
                            CreatedAt = DateTime.Now,
                            CreatedBy = "appsettings.json",
                        }
                    );
                else
                    existing.Config = cluster;
            }

            await _persister.SaveAsync(_state.Config, "MarkStaticConfig");
            _logger.LogDebug(
                "Synced {TotalRoutes} routes and {TotalClusters} clusters. Static route IDs: [{StaticRoutes}], Static cluster IDs: [{StaticClusters}]",
                config.Routes.Count,
                config.Clusters.Count,
                string.Join(", ", _state.StaticRouteIds),
                string.Join(", ", _state.StaticClusterIds)
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark static config");
        }
    }

    /// <summary>
    /// Points the control plane at another environment's store and reloads the working set from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Switching is an <b>editing</b> action. The gateway keeps forwarding whatever it was
    /// forwarding; <see cref="EnvironmentSwitchResult.Published"/> is false unless the target
    /// happens to be the runtime environment.
    /// </para>
    /// <para>
    /// The working set has to be reloaded, not just the connection: it is the source of every
    /// subsequent save. Left stale, the first save on the new environment would write the previous
    /// environment's routes into it.
    /// </para>
    /// </remarks>
    public async Task<EnvironmentSwitchResult> SwitchEnvironmentAsync(
        string environment,
        CancellationToken cancellationToken = default
    )
    {
        await _semaphore.WaitAsync(cancellationToken);
        var previous = _environments.CurrentEnvironment;
        try
        {
            // Validates the name and throws before anything is reloaded.
            _environments.SwitchTo(environment);
            var current = _environments.CurrentEnvironment;

            try
            {
                _state.Config = await _persister.LoadAsync();
                await MarkStaticConfigAsync();
            }
            catch
            {
                // A store that cannot be read must not leave the control plane pointing at it:
                // every later save would go to a half-open environment. Put the view back.
                _environments.SwitchTo(previous);
                throw;
            }

            var published = _environments.IsEditingRuntime;
            if (published)
            {
                _state.IncrementVersion();
                _publisher.Publish(_state.Config, _state.Version);
            }

            _logger.LogInformation(
                "Environment switch {Previous} → {Current}: {Routes} routes / {Clusters} clusters loaded from that store, published={Published} (serving '{Runtime}')",
                previous,
                current,
                _state.Config.Routes.Count,
                _state.Config.Clusters.Count,
                published,
                _environments.RuntimeEnvironment
            );

            return new EnvironmentSwitchResult(
                previous,
                current,
                _environments.RuntimeEnvironment,
                published,
                _state.Config.Routes.Count,
                _state.Config.Clusters.Count
            );
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
