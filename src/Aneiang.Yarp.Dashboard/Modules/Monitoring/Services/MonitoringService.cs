using Aneiang.Yarp.Dashboard.Modules.Dashboard.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Storage;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Builds endpoint and service monitoring views from persisted proxy logs.
/// Route patterns come from the live gateway configuration; the raw logs only carry IDs.
/// </summary>
public sealed class MonitoringService
{
    /// <summary>Most recent offline periods returned to the UI; the full count is reported separately.</summary>
    private const int MaxOfflineSegments = 50;

    private readonly IProxyLogRepository _logs;
    private readonly IDashboardRouteQueryService _routes;
    private readonly IDashboardClusterQueryService _clusters;

    public MonitoringService(
        IProxyLogRepository logs,
        IDashboardRouteQueryService routes,
        IDashboardClusterQueryService clusters
    )
    {
        _logs = logs;
        _routes = routes;
        _clusters = clusters;
    }

    /// <summary>
    /// Endpoints with slow requests, persistent spikes first.
    /// Slowness is decided per request and spread over time buckets so a single spike
    /// is not confused with a chronically slow endpoint.
    /// </summary>
    public async Task<EndpointMonitorPagedResult> GetSlowEndpointsAsync(
        int windowMinutes,
        int thresholdMs,
        int bucketMinutes,
        string? clusterId,
        int page,
        int pageSize,
        CancellationToken ct
    )
    {
        var items = await GetMergedEndpointsAsync(
            windowMinutes,
            clusterId,
            ct,
            thresholdMs,
            bucketMinutes
        );
        var filtered = items
            .Where(e => e.SlowCount > 0)
            .OrderByDescending(e => e.SlowPattern == "persistent")
            .ThenByDescending(e => e.SlowCount)
            .ThenByDescending(e => e.SlowRatio)
            .ToList();

        return BuildEndpointPage(filtered, items, page, pageSize);
    }

    /// <summary>
    /// Endpoints with at least one error response, most errors first.
    /// Only the requested page leaves the server.
    /// </summary>
    public async Task<EndpointMonitorPagedResult> GetErrorEndpointsAsync(
        int windowMinutes,
        int thresholdMs,
        int bucketMinutes,
        string? clusterId,
        int page,
        int pageSize,
        CancellationToken ct,
        string? errorType = null,
        string? keyword = null
    )
    {
        var items = await GetMergedEndpointsAsync(
            windowMinutes,
            clusterId,
            ct,
            thresholdMs,
            bucketMinutes
        );
        var normalizedErrorType = ProxyLogErrorClassifier.NormalizeFilter(errorType);
        var filter = keyword?.Trim();
        var filtered = items
            .Where(e => e.ErrorCount > 0 || e.GatewayErrorCount > 0)
            .Where(e =>
                normalizedErrorType switch
                {
                    ProxyLogErrorClassifier.Gateway => e.GatewayErrorCount > 0,
                    ProxyLogErrorClassifier.Downstream => e.DownstreamErrorCount > 0,
                    _ => true,
                }
            )
            .Where(e =>
                string.IsNullOrEmpty(filter)
                || e.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || e.Method.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || e.ClusterName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            )
            .OrderByDescending(e =>
                normalizedErrorType == ProxyLogErrorClassifier.Downstream
                    ? e.DownstreamErrorCount
                    : e.ErrorCount
            )
            .ThenByDescending(e => e.GatewayErrorCount)
            .ToList();

        return BuildEndpointPage(filtered, items, page, pageSize);
    }

    private static EndpointMonitorPagedResult BuildEndpointPage(
        List<EndpointMonitorItem> filtered,
        List<EndpointMonitorItem> all,
        int page,
        int pageSize
    )
    {
        var result = Slice(filtered, page, pageSize);
        return new EndpointMonitorPagedResult
        {
            Items = result.Items,
            Total = result.Total,
            Page = result.Page,
            PageSize = result.PageSize,
            Summary = new EndpointMonitorSummary
            {
                SlowCount = all.Count(e => e.SlowCount > 0),
                PersistentCount = all.Count(e => e.SlowPattern == "persistent"),
                OccasionalCount = all.Count(e => e.SlowCount > 0 && e.SlowPattern != "persistent"),
                ErrorCount = all.Count(e => e.ErrorCount > 0),
                GatewayErrorCount = all.Sum(e => e.GatewayErrorCount),
            },
        };
    }

    /// <summary>
    /// Services (clusters) with a 12h availability timeline and offline segments.
    /// A bucket is offline when its 502 count reaches the threshold; a bucket with any
    /// non-502 response is online; a bucket with no requests is unknown.
    /// </summary>
    public async Task<ServiceMonitorPagedResult> GetServicesAsync(
        MonitorSettings settings,
        int page,
        int pageSize,
        CancellationToken ct
    )
    {
        var hours = Math.Clamp(settings.TimelineHours, 1, 72);
        var bucketMinutes = Math.Clamp(settings.BucketMinutes, 1, 60);
        var threshold = Math.Max(1, settings.Offline502Threshold);
        var now = DateTime.Now;
        var startTime = now.AddHours(-hours);

        var clusters = _clusters.GetClusters();
        var endpointCounts = await GetEndpointCountsAsync(startTime, ct);

        // One query for every cluster instead of one per cluster. The aggregator already
        // groups by cluster_id, so partitioning in memory keeps the exact same bucket values
        // while removing N-1 round trips (N = number of configured clusters).
        var allBuckets = await _logs.GetStatusBucketsAsync(startTime, bucketMinutes, null, ct);
        var bucketsByCluster = allBuckets
            .GroupBy(b => b.ClusterId ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var tasks = clusters.Select(cluster =>
        {
            var clusterKey = string.IsNullOrEmpty(cluster.ClusterKey)
                ? cluster.ClusterId
                : cluster.ClusterKey;
            var lookupKey = clusterKey ?? string.Empty;
            var buckets = bucketsByCluster.GetValueOrDefault(lookupKey) ?? [];

            var item = new ServiceMonitorItem
            {
                ClusterId = lookupKey,
                ClusterName = string.IsNullOrEmpty(cluster.DisplayName)
                    ? lookupKey
                    : cluster.DisplayName,
                EndpointCount = endpointCounts.GetValueOrDefault(lookupKey, 0),
            };

            // The strip is a fixed-width window, so fill gaps with "no traffic" instead of
            // compressing the few buckets that happen to have requests into a solid bar.
            var byBucket = buckets
                .GroupBy(b => b.TimeBucket)
                .ToDictionary(g => g.Key, g => g.First());
            var firstBucket = new DateTime(
                startTime.Year,
                startTime.Month,
                startTime.Day,
                startTime.Hour,
                startTime.Minute / bucketMinutes * bucketMinutes,
                0
            );
            var bucketCount =
                (int)Math.Ceiling((now - firstBucket).TotalMinutes / bucketMinutes) + 1;

            ServiceOfflineSegment? open = null;
            for (var i = 0; i < bucketCount; i++)
            {
                var bucketTime = firstBucket.AddMinutes(i * bucketMinutes);
                byBucket.TryGetValue(bucketTime, out var bucket);
                var requestCount = bucket?.RequestCount ?? 0;
                var gatewayErrors = bucket?.GatewayErrorCount ?? 0;
                var status =
                    requestCount == 0 ? 0
                    : gatewayErrors >= threshold ? 2
                    : 1;

                item.Timeline.Add(
                    new ServiceTimelinePoint
                    {
                        Time = bucketTime,
                        Status = status,
                        Requests = requestCount,
                        GatewayErrors = gatewayErrors,
                    }
                );

                if (status == 2)
                {
                    if (open is null)
                    {
                        open = new ServiceOfflineSegment
                        {
                            Start = bucketTime,
                            End = bucketTime.AddMinutes(bucketMinutes),
                        };
                        item.OfflineSegments.Add(open);
                    }
                    else
                    {
                        open.End = bucketTime.AddMinutes(bucketMinutes);
                    }

                    open.Max502 = Math.Max(open.Max502, gatewayErrors);
                }
                else
                {
                    open = null;
                }

                if (requestCount > 0)
                    item.LastSeen = bucketTime.AddMinutes(bucketMinutes);
            }

            var last = item.Timeline.LastOrDefault(p => p.Status != 0);
            item.Status = last switch
            {
                null => "unknown",
                { Status: 2 } => "offline",
                _ => "online",
            };
            item.LastOfflineStart = item.OfflineSegments.LastOrDefault()?.Start;

            // Keep the exact count for the KPI, but cap the payload: a 72h window with
            // 1-minute buckets can produce thousands of alternating segments. The UI
            // collapses them anyway, so sending every one only wastes JSON/DOM budget.
            item.OfflineSegmentTotal = item.OfflineSegments.Count;
            if (item.OfflineSegments.Count > MaxOfflineSegments)
            {
                item.OfflineSegments = item.OfflineSegments.TakeLast(MaxOfflineSegments).ToList();
            }
            return item;
        });

        var all = tasks
            .OrderBy(s =>
                s.Status == "offline" ? 0
                : s.Status == "online" ? 1
                : 2
            )
            .ThenBy(s => s.ClusterName, StringComparer.Ordinal)
            .ToList();

        var result = Slice(all, page, pageSize);
        return new ServiceMonitorPagedResult
        {
            Items = result.Items,
            Total = result.Total,
            Page = result.Page,
            PageSize = result.PageSize,
            Summary = new ServiceMonitorSummary
            {
                Total = all.Count,
                Offline = all.Count(s => s.Status == "offline"),
                Online = all.Count(s => s.Status == "online"),
                Unknown = all.Count(s => s.Status == "unknown"),
                OfflineSegments = all.Sum(s => s.OfflineSegmentTotal),
            },
        };
    }

    private static PagedResult<T> Slice<T>(IReadOnlyList<T> source, int page, int pageSize)
    {
        var current = Math.Max(1, page);
        var size = Math.Clamp(pageSize, 1, 100);
        return new PagedResult<T>
        {
            Items = source.Skip((current - 1) * size).Take(size).ToList(),
            Total = source.Count,
            Page = current,
            PageSize = size,
        };
    }

    private async Task<Dictionary<string, int>> GetEndpointCountsAsync(
        DateTime startTime,
        CancellationToken ct
    )
    {
        var stats = await _logs.GetEndpointStatsAsync(startTime, null, ct);
        return stats
            .Where(s => !string.IsNullOrEmpty(s.ClusterId))
            .GroupBy(s => s.ClusterId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    private async Task<List<EndpointMonitorItem>> GetMergedEndpointsAsync(
        int windowMinutes,
        string? clusterId,
        CancellationToken ct,
        int thresholdMs = 0,
        int bucketMinutes = 5
    )
    {
        var minutes = Math.Clamp(windowMinutes, 1, 10080);
        var startTime = DateTime.Now.AddMinutes(-minutes);
        var stats = await _logs.GetEndpointStatsAsync(startTime, clusterId, ct);
        var slowBuckets =
            thresholdMs <= 0
                ? []
                : await _logs.GetSlowEndpointBucketsAsync(
                    startTime,
                    bucketMinutes,
                    thresholdMs,
                    clusterId,
                    ct
                );

        var patterns = _routes
            .GetRoutes()
            .Where(r => !string.IsNullOrEmpty(r.Match?.Path))
            .GroupBy(
                r => string.IsNullOrEmpty(r.RouteKey) ? r.RouteId : r.RouteKey,
                StringComparer.Ordinal
            )
            .ToDictionary(g => g.Key, g => g.First().Match!.Path!, StringComparer.Ordinal);

        var clusterNames = _clusters
            .GetClusters()
            .ToDictionary(
                c => string.IsNullOrEmpty(c.ClusterKey) ? c.ClusterId : c.ClusterKey,
                c => string.IsNullOrEmpty(c.DisplayName) ? c.ClusterId : c.DisplayName,
                StringComparer.Ordinal
            );

        // Merge rows that collapse to the same endpoint template. Percentiles from different
        // routes are weighted by sample count; this is an approximation, not a global sort.
        var merged = new Dictionary<string, EndpointMonitorItem>(StringComparer.Ordinal);

        EndpointMonitorItem GetOrAdd(
            string? method,
            string? rawPath,
            string? routeId,
            string? clusterId
        )
        {
            var normalized = EndpointPathNormalizer.Normalize(
                rawPath,
                patterns.GetValueOrDefault(routeId ?? string.Empty)
            );
            var verb = string.IsNullOrEmpty(method) ? "ANY" : method!;
            var key = $"{verb}\u0001{normalized}\u0001{clusterId}";
            if (!merged.TryGetValue(key, out var item))
            {
                item = new EndpointMonitorItem
                {
                    Method = verb,
                    Path = normalized,
                    ClusterId = clusterId ?? string.Empty,
                    ClusterName = clusterNames.GetValueOrDefault(clusterId ?? string.Empty)
                        ?? clusterId
                        ?? string.Empty,
                };
                merged[key] = item;
            }
            if (!string.IsNullOrEmpty(routeId) && !item.RouteIds.Contains(routeId!))
                item.RouteIds.Add(routeId!);
            return item;
        }

        foreach (var stat in stats)
        {
            var item = GetOrAdd(stat.Method, stat.UpstreamPath, stat.RouteId, stat.ClusterId);
            var weight = item.TotalCount + stat.TotalCount;
            item.AvgLatencyMs =
                weight == 0
                    ? 0
                    : (item.AvgLatencyMs * item.TotalCount + stat.AvgLatencyMs * stat.TotalCount)
                        / weight;
            item.P50LatencyMs = Math.Max(item.P50LatencyMs, stat.P50LatencyMs);
            item.P95LatencyMs = Math.Max(item.P95LatencyMs, stat.P95LatencyMs);
            item.P99LatencyMs = Math.Max(item.P99LatencyMs, stat.P99LatencyMs);
            item.TotalCount += stat.TotalCount;
            item.ErrorCount += stat.ErrorCount;
            item.GatewayErrorCount += stat.GatewayErrorCount;
        }
        foreach (var item in merged.Values)
            item.DownstreamErrorCount = Math.Max(0, item.ErrorCount - item.GatewayErrorCount);

        // Slowness is measured per request, then spread over fixed time buckets.
        // A slow endpoint must be slow in at least half of its active buckets.
        var slowByKey = new Dictionary<string, EndpointMonitorItem>(StringComparer.Ordinal);
        var activeBuckets = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        var slowBucketsByKey = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        foreach (var bucket in slowBuckets)
        {
            var item = GetOrAdd(
                bucket.Method,
                bucket.UpstreamPath,
                bucket.RouteId,
                bucket.ClusterId
            );
            var key = $"{item.Method}\u0001{item.Path}\u0001{item.ClusterId}";
            slowByKey[key] = item;
            if (!activeBuckets.TryGetValue(key, out var active))
            {
                active = new HashSet<DateTime>();
                activeBuckets[key] = active;
            }
            if (!slowBucketsByKey.TryGetValue(key, out var slowSet))
            {
                slowSet = new HashSet<DateTime>();
                slowBucketsByKey[key] = slowSet;
            }
            if (bucket.RequestCount > 0)
                active.Add(bucket.TimeBucket);
            if (bucket.SlowCount <= 0)
                continue;

            item.SlowCount += bucket.SlowCount;
            slowSet.Add(bucket.TimeBucket);
        }

        foreach (var pair in slowByKey)
        {
            var item = pair.Value;
            var activeCount = activeBuckets.GetValueOrDefault(pair.Key)?.Count ?? 0;
            var slowCount = slowBucketsByKey.GetValueOrDefault(pair.Key)?.Count ?? 0;
            item.ActiveBuckets = activeCount;
            item.SlowBuckets = slowCount;
            item.SlowRatio = item.TotalCount == 0 ? 0 : 100d * item.SlowCount / item.TotalCount;
            // Persistent when most calls are slow, or when slow requests recur in
            // at least half of the buckets that had traffic.
            item.SlowPattern =
                item.SlowRatio >= 50 || (slowCount >= 2 && slowCount * 2 >= activeCount)
                    ? "persistent"
                    : "occasional";
        }

        return merged.Values.ToList();
    }
}
