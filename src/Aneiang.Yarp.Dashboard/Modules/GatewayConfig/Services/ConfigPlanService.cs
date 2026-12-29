using System.Collections.Concurrent;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Serialization;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;

/// <summary>
/// Dry-run compilation and impact analysis for candidate configuration.
///
/// The service never publishes during planning. It reuses the live <see cref="IGatewaySnapshotCompiler"/>
/// against candidate routes/clusters to prove the configuration compiles, diffs it against the live
/// state, and enriches the result with traffic and latency context from local SQLite logs.
/// All analysis is deterministic and local — no external service is required.
/// </summary>
public sealed class ConfigPlanService
{
    private const int PlanTtlMinutes = 10;
    private const int MaxCachedPlans = 64;
    private const int TrafficWindowHours = 24;
    private const int LatencyWindowDays = 7;

    private readonly IDynamicYarpConfigService _dynamicConfig;
    private readonly IGatewaySnapshotCompiler _compiler;
    private readonly IGatewaySnapshotPublisher _publisher;
    private readonly GatewayPluginExecutionPlanProvider _executionPlans;
    private readonly IConfigurationValidator _validator;
    private readonly IProxyLogRepository _logs;

    private readonly ConcurrentDictionary<string, CachedPlan> _plans = new(StringComparer.Ordinal);

    public ConfigPlanService(
        IDynamicYarpConfigService dynamicConfig,
        IGatewaySnapshotCompiler compiler,
        IGatewaySnapshotPublisher publisher,
        GatewayPluginExecutionPlanProvider executionPlans,
        IConfigurationValidator validator,
        IProxyLogRepository logs
    )
    {
        _dynamicConfig = dynamicConfig;
        _compiler = compiler;
        _publisher = publisher;
        _executionPlans = executionPlans;
        _validator = validator;
        _logs = logs;
    }

    /// <summary>Compiles and analyses a candidate without publishing anything.</summary>
    public async Task<ConfigPlanReport> CreatePlanAsync(
        ConfigPlanRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var currentRoutes = _dynamicConfig.GetRoutes();
        var currentClusters = _dynamicConfig.GetClusters();
        var currentVersion = _executionPlans.Current.SnapshotVersion;

        var (candidateRoutes, candidateClusters, parseErrors) = ParseCandidate(
            request,
            currentRoutes,
            currentClusters
        );

        var findings = new List<ConfigPlanFinding>(parseErrors);
        var validation = await _validator.ValidateBatchAsync(
            candidateRoutes,
            candidateClusters,
            ct
        );
        findings.AddRange(
            validation.Errors.Select(i => new ConfigPlanFinding(
                "error",
                i.Field,
                i.Message,
                i.Hint
            ))
        );
        findings.AddRange(
            validation.Warnings.Select(i => new ConfigPlanFinding(
                "warning",
                i.Field,
                i.Message,
                i.Hint
            ))
        );

        var impact = BuildImpact(
            currentRoutes,
            currentClusters,
            candidateRoutes,
            candidateClusters
        );
        findings.AddRange(
            CheckCapacityAndRoutes(
                currentRoutes,
                currentClusters,
                candidateRoutes,
                candidateClusters,
                impact
            )
        );

        var now = DateTime.UtcNow;
        var traffic = await BuildTrafficEstimateAsync(
            impact,
            candidateRoutes,
            candidateClusters,
            now,
            ct
        );
        findings.AddRange(await CheckTimeoutAgainstBaselineAsync(candidateRoutes, now, ct));

        // Compile the candidate snapshot to prove plugin bindings and YARP construction succeed.
        // This is the exact same compiler used for publication, minus Publish().
        var compiled = false;
        GatewaySnapshot? candidateSnapshot = null;
        var currentSnapshot = _publisher.Current;
        try
        {
            candidateSnapshot = await _compiler.CompileAsync(
                candidateRoutes,
                candidateClusters,
                currentVersion + 1,
                ct
            );
            compiled = true;
            findings.AddRange(CheckPluginChainChanges(currentSnapshot, candidateSnapshot));
        }
        catch (Exception ex)
        {
            findings.Add(
                new ConfigPlanFinding(
                    "error",
                    "Compilation",
                    $"候选配置编译失败：{ex.Message}",
                    "请检查插件绑定与目标地址格式"
                )
            );
        }

        var hasErrors = findings.Any(f => f.Severity == "error");
        var planId = Guid.NewGuid().ToString("N");
        var report = new ConfigPlanReport
        {
            PlanId = planId,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpectedVersion = currentVersion,
            CandidateVersion = currentVersion + 1,
            CanApply = !hasErrors && compiled && impact.HasChanges,
            HasErrors = hasErrors,
            Impact = impact,
            AffectedTraffic = traffic,
            Findings = findings,
            Compiled = compiled,
            RollbackPlan = new ConfigPlanRollback
            {
                TargetVersion = currentVersion,
                Description =
                    $"回滚至当前运行版本 v{currentVersion}（预计影响 {traffic.AffectedPercent:F1}% 近 24h 流量）",
            },
        };

        if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != currentVersion)
        {
            report.CanApply = false;
            findings.Add(
                new ConfigPlanFinding(
                    "error",
                    "ExpectedVersion",
                    $"版本冲突：期望 v{request.ExpectedVersion.Value}，当前 v{currentVersion}",
                    "刷新页面后重新预演"
                )
            );
            report.HasErrors = true;
        }

        PruneExpired();
        _plans[planId] = new CachedPlan(
            report,
            candidateRoutes,
            candidateClusters,
            DateTimeOffset.UtcNow.AddMinutes(PlanTtlMinutes)
        );
        return report;
    }

    /// <summary>Returns a cached plan report, or null when missing/expired.</summary>
    public ConfigPlanReport? GetPlan(string planId) =>
        _plans.TryGetValue(planId, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow
            ? cached.Report
            : null;

    /// <summary>
    /// Publishes a previously validated plan under an optimistic version guard.
    /// Returns null when the plan does not exist, 409-equivalent result when stale.
    /// </summary>
    public async Task<(ConfigPlanApplyResult? Result, bool Conflict)> ApplyPlanAsync(
        string planId,
        long? expectedVersion,
        string? clientIp = null,
        CancellationToken ct = default
    )
    {
        if (
            !_plans.TryGetValue(planId, out var cached)
            || cached.ExpiresAt <= DateTimeOffset.UtcNow
        )
            return (null, false);

        var currentVersion = _executionPlans.Current.SnapshotVersion;
        var guard = expectedVersion ?? cached.Report.ExpectedVersion;
        if (
            guard != cached.Report.ExpectedVersion
            || currentVersion != cached.Report.ExpectedVersion
        )
            return (
                new ConfigPlanApplyResult
                {
                    Success = false,
                    Message =
                        $"配置版本已变更：预演基于 v{cached.Report.ExpectedVersion}，当前 v{currentVersion}，请重新预演",
                    AppliedVersion = currentVersion,
                },
                true
            );

        if (cached.Report.HasErrors || !cached.Report.Compiled)
            return (
                new ConfigPlanApplyResult
                {
                    Success = false,
                    Message = "预演存在阻断性错误，拒绝发布",
                    AppliedVersion = currentVersion,
                },
                false
            );

        // Atomic compare-and-swap under the config write gate: the version check above is
        // only a fast path; this guard closes the race with concurrent publishers.
        var applied = await _dynamicConfig.ReplaceAllConfigIfVersionAsync(
            guard,
            cached.CandidateRoutes,
            cached.CandidateClusters,
            "config-plan",
            "dashboard-user"
        );
        if (!applied)
        {
            var latest = _executionPlans.Current.SnapshotVersion;
            return (
                new ConfigPlanApplyResult
                {
                    Success = false,
                    Message = $"配置版本已变更：预演基于 v{guard}，当前 v{latest}，请重新预演",
                    AppliedVersion = latest,
                },
                true
            );
        }
        _plans.TryRemove(planId, out _);

        return (
            new ConfigPlanApplyResult
            {
                Success = true,
                Message = $"已按预演方案 v{cached.Report.CandidateVersion} 发布配置",
                AppliedVersion = _executionPlans.Current.SnapshotVersion,
            },
            false
        );
    }

    private static (
        List<RouteConfig> Routes,
        List<ClusterConfig> Clusters,
        List<ConfigPlanFinding> Errors
    ) ParseCandidate(
        ConfigPlanRequest request,
        IReadOnlyList<RouteConfig> currentRoutes,
        IReadOnlyList<ClusterConfig> currentClusters
    )
    {
        var errors = new List<ConfigPlanFinding>();
        var routes = currentRoutes.ToList();
        var clusters = currentClusters.ToList();
        var config = request.Config;

        if (config.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new ConfigPlanFinding("error", "config", "候选配置必须是 JSON 对象"));
            return (routes, clusters, errors);
        }

        var kind = request.Kind.Trim().ToLowerInvariant();
        try
        {
            if (kind is "full" or "all" or "")
            {
                var reverseProxy = GetProperty(config, "ReverseProxy", "reverseProxy");
                if (reverseProxy.ValueKind != JsonValueKind.Object)
                {
                    errors.Add(
                        new ConfigPlanFinding("error", "ReverseProxy", "缺少 ReverseProxy 配置节")
                    );
                    return (routes, clusters, errors);
                }

                var rpRoutes = GetProperty(reverseProxy, "Routes", "routes");
                var rpClusters = GetProperty(reverseProxy, "Clusters", "clusters");
                if (
                    rpRoutes.ValueKind != JsonValueKind.Object
                    || rpClusters.ValueKind != JsonValueKind.Object
                )
                {
                    errors.Add(
                        new ConfigPlanFinding(
                            "error",
                            "ReverseProxy",
                            "ReverseProxy 必须包含 Routes 与 Clusters 对象"
                        )
                    );
                    return (routes, clusters, errors);
                }

                clusters.Clear();
                routes.Clear();
                foreach (var entry in rpClusters.EnumerateObject())
                {
                    var cluster = YarpJsonConfig.DeserializeCluster(entry.Value);
                    if (cluster != null)
                        clusters.Add(cluster with { ClusterId = entry.Name });
                }
                foreach (var entry in rpRoutes.EnumerateObject())
                {
                    var route = YarpJsonConfig.DeserializeRoute(entry.Value);
                    if (route != null)
                        routes.Add(route with { RouteId = entry.Name });
                }
                return (routes, clusters, errors);
            }

            if (kind == "route")
            {
                var route = YarpJsonConfig.DeserializeRoute(config);
                if (route == null)
                {
                    errors.Add(new ConfigPlanFinding("error", "config", "无法解析路由配置"));
                    return (routes, clusters, errors);
                }
                var id = !string.IsNullOrWhiteSpace(request.Id)
                    ? request.Id!
                    : route.RouteId ?? string.Empty;
                route = route with { RouteId = id };
                ReplaceById(routes, id, route, r => r.RouteId);

                // A route payload may carry destinations to create its cluster inline.
                var dests = GetProperty(config, "destinations", "Destinations");
                if (dests.ValueKind == JsonValueKind.Object && dests.EnumerateObject().Any())
                {
                    var clusterId = route.ClusterId ?? id;
                    if (!string.IsNullOrWhiteSpace(clusterId))
                    {
                        var existing = clusters.FirstOrDefault(c =>
                            string.Equals(
                                c.ClusterId,
                                clusterId,
                                StringComparison.OrdinalIgnoreCase
                            )
                        );
                        var destinations = existing?.Destinations is null
                            ? new Dictionary<string, DestinationConfig>(
                                StringComparer.OrdinalIgnoreCase
                            )
                            : new Dictionary<string, DestinationConfig>(
                                existing.Destinations,
                                StringComparer.OrdinalIgnoreCase
                            );
                        foreach (var dest in dests.EnumerateObject())
                        {
                            var address =
                                dest.Value.ValueKind == JsonValueKind.String
                                    ? dest.Value.GetString()
                                    : GetProperty(dest.Value, "address", "Address").GetString();
                            if (!string.IsNullOrWhiteSpace(address))
                                destinations[dest.Name] = new DestinationConfig
                                {
                                    Address = address,
                                };
                        }
                        var updated = (existing ?? new ClusterConfig { ClusterId = clusterId }) with
                        {
                            ClusterId = clusterId,
                            Destinations = destinations,
                        };
                        ReplaceById(clusters, clusterId, updated, c => c.ClusterId);
                    }
                }
                return (routes, clusters, errors);
            }

            if (kind == "cluster")
            {
                var cluster = YarpJsonConfig.DeserializeCluster(config);
                if (cluster == null)
                {
                    errors.Add(new ConfigPlanFinding("error", "config", "无法解析集群配置"));
                    return (routes, clusters, errors);
                }
                var id = !string.IsNullOrWhiteSpace(request.Id)
                    ? request.Id!
                    : cluster.ClusterId ?? string.Empty;
                cluster = cluster with { ClusterId = id };
                ReplaceById(clusters, id, cluster, c => c.ClusterId);
                return (routes, clusters, errors);
            }

            errors.Add(
                new ConfigPlanFinding("error", "kind", "kind 必须是 full、route 或 cluster")
            );
        }
        catch (JsonException ex)
        {
            errors.Add(new ConfigPlanFinding("error", "config", $"JSON 解析失败：{ex.Message}"));
        }

        return (routes, clusters, errors);
    }

    private static JsonElement GetProperty(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value))
                return value;
        }
        return default;
    }

    private static void ReplaceById<T>(
        List<T> items,
        string id,
        T replacement,
        Func<T, string?> getId
    )
    {
        var index = items.FindIndex(x =>
            string.Equals(getId(x), id, StringComparison.OrdinalIgnoreCase)
        );
        if (index >= 0)
            items[index] = replacement;
        else
            items.Add(replacement);
    }

    private static ConfigPlanImpact BuildImpact(
        IReadOnlyList<RouteConfig> currentRoutes,
        IReadOnlyList<ClusterConfig> currentClusters,
        IReadOnlyList<RouteConfig> candidateRoutes,
        IReadOnlyList<ClusterConfig> candidateClusters
    )
    {
        var impact = new ConfigPlanImpact();
        var currentRouteMap = currentRoutes.ToDictionary(
            r => r.RouteId ?? string.Empty,
            StringComparer.OrdinalIgnoreCase
        );
        var candidateRouteMap = candidateRoutes.ToDictionary(
            r => r.RouteId ?? string.Empty,
            StringComparer.OrdinalIgnoreCase
        );
        var currentClusterMap = currentClusters.ToDictionary(
            c => c.ClusterId ?? string.Empty,
            StringComparer.OrdinalIgnoreCase
        );
        var candidateClusterMap = candidateClusters.ToDictionary(
            c => c.ClusterId ?? string.Empty,
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var id in candidateRouteMap.Keys)
        {
            if (!currentRouteMap.TryGetValue(id, out var current))
                impact.AddedRoutes.Add(id);
            else if (!AreEqual(current, candidateRouteMap[id]))
                impact.ChangedRoutes.Add(id);
        }
        foreach (var id in currentRouteMap.Keys)
        {
            if (!candidateRouteMap.ContainsKey(id))
                impact.RemovedRoutes.Add(id);
        }

        foreach (var id in candidateClusterMap.Keys)
        {
            if (!currentClusterMap.TryGetValue(id, out var current))
                impact.AddedClusters.Add(id);
            else if (!AreEqual(current, candidateClusterMap[id]))
            {
                impact.ChangedClusters.Add(id);
                var delta = new ConfigPlanDestinationDelta { ClusterId = id };
                var oldDests = current.Destinations ?? new Dictionary<string, DestinationConfig>();
                var newDests = candidateClusterMap[id].Destinations
                    ?? new Dictionary<string, DestinationConfig>();
                foreach (var name in newDests.Keys)
                {
                    if (!oldDests.ContainsKey(name))
                        delta.Added.Add(name);
                    else if (!Equals(oldDests[name]?.Address, newDests[name]?.Address))
                        delta.Changed.Add(name);
                }
                foreach (var name in oldDests.Keys)
                {
                    if (!newDests.ContainsKey(name))
                        delta.Removed.Add(name);
                }
                if (delta.Added.Count > 0 || delta.Removed.Count > 0 || delta.Changed.Count > 0)
                    impact.DestinationDeltas.Add(delta);
            }
        }
        foreach (var id in currentClusterMap.Keys)
        {
            if (!candidateClusterMap.ContainsKey(id))
                impact.RemovedClusters.Add(id);
        }

        impact.AddedRoutes.Sort(StringComparer.Ordinal);
        impact.RemovedRoutes.Sort(StringComparer.Ordinal);
        impact.ChangedRoutes.Sort(StringComparer.Ordinal);
        impact.AddedClusters.Sort(StringComparer.Ordinal);
        impact.RemovedClusters.Sort(StringComparer.Ordinal);
        impact.ChangedClusters.Sort(StringComparer.Ordinal);
        return impact;
    }

    private static bool AreEqual(RouteConfig a, RouteConfig b) =>
        string.Equals(a.ClusterId, b.ClusterId, StringComparison.Ordinal)
        && string.Equals(a.Match?.Path, b.Match?.Path, StringComparison.Ordinal)
        && a.Order == b.Order
        && a.Timeout == b.Timeout
        && string.Equals(a.TimeoutPolicy, b.TimeoutPolicy, StringComparison.Ordinal)
        && string.Equals(a.AuthorizationPolicy, b.AuthorizationPolicy, StringComparison.Ordinal)
        && string.Equals(a.CorsPolicy, b.CorsPolicy, StringComparison.Ordinal)
        && string.Equals(a.RateLimiterPolicy, b.RateLimiterPolicy, StringComparison.Ordinal)
        && string.Equals(a.OutputCachePolicy, b.OutputCachePolicy, StringComparison.Ordinal)
        && EqualDictionary(a.Metadata, b.Metadata)
        && EqualDictionary(SerializeHeaders(a.Match?.Headers), SerializeHeaders(b.Match?.Headers));

    private static Dictionary<string, string>? SerializeHeaders(
        IReadOnlyList<RouteHeader>? headers
    ) =>
        headers
            ?.Select(
                (h, i) =>
                    (Key: $"{i}:{h.Name}", Value: $"{HeaderValues(h)}|{h.IsCaseSensitive}|{h.Mode}")
            )
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);

    private static string HeaderValues(RouteHeader header) =>
        header.Values is null ? string.Empty : string.Join(',', header.Values);

    private static bool AreEqual(ClusterConfig a, ClusterConfig b) =>
        string.Equals(a.LoadBalancingPolicy, b.LoadBalancingPolicy, StringComparison.Ordinal)
        && EqualDictionary(
            a.Destinations?.ToDictionary(k => k.Key, v => v.Value?.Address ?? string.Empty),
            b.Destinations?.ToDictionary(k => k.Key, v => v.Value?.Address ?? string.Empty)
        )
        && EqualDictionary(a.Metadata, b.Metadata);

    private static bool EqualDictionary<T>(
        IEnumerable<KeyValuePair<string, T>>? a,
        IEnumerable<KeyValuePair<string, T>>? b
    )
    {
        var left = a?.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        var right = b?.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        return left.Count == right.Count
            && left.All(kv => right.TryGetValue(kv.Key, out var v) && Equals(v, kv.Value));
    }

    private static bool EqualDictionary(
        IReadOnlyDictionary<string, string>? a,
        IReadOnlyDictionary<string, string>? b
    ) =>
        EqualDictionary<string>(
            a?.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value ?? string.Empty)),
            b?.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value ?? string.Empty))
        );

    private static IEnumerable<ConfigPlanFinding> CheckCapacityAndRoutes(
        IReadOnlyList<RouteConfig> currentRoutes,
        IReadOnlyList<ClusterConfig> currentClusters,
        IReadOnlyList<RouteConfig> candidateRoutes,
        IReadOnlyList<ClusterConfig> candidateClusters,
        ConfigPlanImpact impact
    )
    {
        var changed = new HashSet<string>(
            impact.AddedRoutes.Concat(impact.ChangedRoutes),
            StringComparer.OrdinalIgnoreCase
        );
        var otherRoutes = candidateRoutes
            .Where(r => !changed.Contains(r.RouteId ?? string.Empty))
            .ToList();

        foreach (
            var route in candidateRoutes.Where(r => changed.Contains(r.RouteId ?? string.Empty))
        )
        {
            var path = route.Match?.Path;
            if (string.IsNullOrWhiteSpace(path))
                continue;

            foreach (var other in otherRoutes)
            {
                var otherPath = other.Match?.Path;
                if (string.IsNullOrWhiteSpace(otherPath))
                    continue;
                if (!string.Equals(path, otherPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var higherPriority =
                    route.Order < other.Order
                    || (
                        route.Order == other.Order
                        && string.CompareOrdinal(route.RouteId, other.RouteId) < 0
                    );
                if (higherPriority)
                {
                    yield return new ConfigPlanFinding(
                        "warning",
                        $"Routes.{route.RouteId}.Match.Path",
                        $"路由 '{route.RouteId}' 与 '{other.RouteId}' 的匹配路径相同（{path}）且优先级更高，会遮蔽原路由",
                        "确认是否需要调整 Order 或路径"
                    );
                }
            }
        }

        var currentClusterMap = currentClusters.ToDictionary(
            c => c.ClusterId ?? string.Empty,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var cluster in candidateClusters)
        {
            var dests = cluster.Destinations;
            if (dests is null || dests.Count == 0)
            {
                yield return new ConfigPlanFinding(
                    "error",
                    $"Clusters.{cluster.ClusterId}.Destinations",
                    $"集群 '{cluster.ClusterId}' 无可用目标节点"
                );
                continue;
            }

            var usable = dests.Count(d =>
                !string.IsNullOrWhiteSpace(d.Value?.Address) && !IsZeroWeight(d.Value?.Metadata)
            );
            if (usable == 0)
            {
                yield return new ConfigPlanFinding(
                    "error",
                    $"Clusters.{cluster.ClusterId}.Destinations",
                    $"集群 '{cluster.ClusterId}' 所有节点地址为空或权重为 0，无法转发流量"
                );
            }

            if (
                currentClusterMap.TryGetValue(cluster.ClusterId ?? string.Empty, out var old)
                && old.Destinations is { Count: > 0 }
            )
            {
                var oldUsable = old.Destinations.Count(d =>
                    !string.IsNullOrWhiteSpace(d.Value?.Address) && !IsZeroWeight(d.Value?.Metadata)
                );
                if (oldUsable > 0 && usable < oldUsable * 0.5)
                {
                    yield return new ConfigPlanFinding(
                        "warning",
                        $"Clusters.{cluster.ClusterId}.Destinations",
                        $"集群 '{cluster.ClusterId}' 可用节点由 {oldUsable} 降至 {usable}（< 50%），存在容量风险",
                        "确认是否为计划内缩容"
                    );
                }
            }
        }
    }

    private static bool IsZeroWeight(IReadOnlyDictionary<string, string>? metadata) =>
        MitigationDestinationHelper.IsZeroWeight(metadata);

    private async Task<ConfigPlanTrafficEstimate> BuildTrafficEstimateAsync(
        ConfigPlanImpact impact,
        IReadOnlyList<RouteConfig> candidateRoutes,
        IReadOnlyList<ClusterConfig> candidateClusters,
        DateTime now,
        CancellationToken ct
    )
    {
        var routeIds = new HashSet<string>(
            impact.AddedRoutes.Concat(impact.RemovedRoutes).Concat(impact.ChangedRoutes),
            StringComparer.OrdinalIgnoreCase
        );

        // A cluster deletion or destination change affects every route bound to that cluster.
        var changedClusters = new HashSet<string>(
            impact.RemovedClusters.Concat(impact.DestinationDeltas.Select(d => d.ClusterId)),
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var route in candidateRoutes)
        {
            if (
                !string.IsNullOrWhiteSpace(route.ClusterId)
                && changedClusters.Contains(route.ClusterId!)
            )
                routeIds.Add(route.RouteId ?? string.Empty);
        }

        var stats = await SafeGetEndpointStatsAsync(now.AddHours(-TrafficWindowHours), ct);
        var total = stats.Sum(s => (long)s.TotalCount);
        var affected = stats
            .Where(s => !string.IsNullOrWhiteSpace(s.RouteId) && routeIds.Contains(s.RouteId!))
            .Sum(s => (long)s.TotalCount);

        return new ConfigPlanTrafficEstimate
        {
            WindowHours = TrafficWindowHours,
            TotalRequests = total,
            AffectedRequests = affected,
            AffectedPercent = total > 0 ? affected * 100.0 / total : 0,
            AffectedRouteIds = routeIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
    }

    private async Task<List<ConfigPlanFinding>> CheckTimeoutAgainstBaselineAsync(
        IReadOnlyList<RouteConfig> candidateRoutes,
        DateTime now,
        CancellationToken ct
    )
    {
        var findings = new List<ConfigPlanFinding>();
        var timed = candidateRoutes.Where(r => r.Timeout is { } t && t > TimeSpan.Zero).ToList();
        if (timed.Count == 0)
            return findings;

        var stats = await SafeGetEndpointStatsAsync(now.AddDays(-LatencyWindowDays), ct);
        var p95ByRoute = stats
            .Where(s => !string.IsNullOrWhiteSpace(s.RouteId))
            .GroupBy(s => s.RouteId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Max(s => s.P95LatencyMs),
                StringComparer.OrdinalIgnoreCase
            );

        foreach (var route in timed)
        {
            var id = route.RouteId ?? string.Empty;
            if (!p95ByRoute.TryGetValue(id, out var p95) || p95 <= 0)
                continue;
            if (route.Timeout!.Value.TotalMilliseconds < p95)
            {
                findings.Add(
                    new ConfigPlanFinding(
                        "warning",
                        $"Routes.{id}.Timeout",
                        $"超时 {route.Timeout.Value.TotalMilliseconds:F0}ms 小于近 7 天 p95 {p95:F0}ms，可能误杀正常请求",
                        "结合 p99 调整超时或先优化下游延迟"
                    )
                );
            }
        }
        return findings;
    }

    private async Task<List<ProxyLogEndpointStat>> SafeGetEndpointStatsAsync(
        DateTime since,
        CancellationToken ct
    )
    {
        try
        {
            return await _logs.GetEndpointStatsAsync(since, null, ct);
        }
        catch
        {
            // Log store unavailability must not block a configuration plan.
            return new List<ProxyLogEndpointStat>();
        }
    }

    private static IEnumerable<ConfigPlanFinding> CheckPluginChainChanges(
        GatewaySnapshot current,
        GatewaySnapshot candidate
    )
    {
        foreach (var (routeId, plan) in candidate.RouteExecutionPlans)
        {
            if (!current.RouteExecutionPlans.TryGetValue(routeId, out var oldPlan))
                continue;
            if (oldPlan.Plugins.Length > 0 && plan.Plugins.Length == 0)
            {
                yield return new ConfigPlanFinding(
                    "info",
                    $"Routes.{routeId}.Plugins",
                    $"路由 '{routeId}' 原有 {oldPlan.Plugins.Length} 个插件绑定在候选配置中不再生效",
                    "如非预期，请检查路由 ID 或插件绑定"
                );
            }
        }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, plan) in _plans)
        {
            if (plan.ExpiresAt <= now)
                _plans.TryRemove(id, out _);
        }
        while (_plans.Count > MaxCachedPlans)
        {
            var oldest = _plans.OrderBy(kv => kv.Value.ExpiresAt).FirstOrDefault();
            if (oldest.Key is null)
                break;
            _plans.TryRemove(oldest.Key, out _);
        }
    }

    private sealed record CachedPlan(
        ConfigPlanReport Report,
        List<RouteConfig> CandidateRoutes,
        List<ClusterConfig> CandidateClusters,
        DateTimeOffset ExpiresAt
    );
}
