using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.Storage;

/// <summary>
/// Repository interface for proxy log persistence and query operations.
/// Handles both write (batch insert) and read (history, detail, stats) operations
/// against the proxy_logs_meta and proxy_logs_body SQLite tables.
/// </summary>
public interface IProxyLogRepository
{
    /// <summary>
    /// Batch insert log entries into proxy_logs_meta and proxy_logs_body tables.
    /// Each LogEntry is split: lightweight fields go to meta, large fields go to body.
    /// Uses a single transaction for the entire batch.
    /// </summary>
    Task WriteBatchAsync(
        IReadOnlyList<ProxyLogMetaEntity> metaEntries,
        IReadOnlyList<ProxyLogBodyEntity?> bodyEntries,
        CancellationToken ct = default
    );

    /// <summary>
    /// Insert an in-flight request row (StatusCode NULL) when a proxied request starts.
    /// Upserts by TraceId so retries/replays cannot violate the unique key.
    /// </summary>
    Task RecordRequestStartedAsync(ProxyLogRequestStart start, CancellationToken ct = default);

    /// <summary>
    /// Remove an in-flight summary row when the request completed without being persisted
    /// (sampled out). Only rows without a response status are removed.
    /// </summary>
    Task DiscardRequestStartedAsync(string traceId, CancellationToken ct = default);

    /// <summary>
    /// Query request-summary rows from proxy_logs_requests (single-table indexed scan,
    /// FTS5 keyword lookup, cached count, default time window).
    /// </summary>
    Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchRequestsAsync(
        ProxyLogRequestQuery query,
        CancellationToken ct = default
    );

    /// <summary>Distinct cluster/route/status values currently present in the request log table.</summary>
    Task<ProxyLogFilterOptions> GetRequestFilterOptionsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get a single log detail (full body fields) by meta ID.
    /// Returns null if the meta ID doesn't exist or has no body row.
    /// </summary>
    Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(long metaId, CancellationToken ct = default);

    /// <summary>
    /// Get a single log meta row by ID.
    /// </summary>
    Task<ProxyLogMetaEntity?> GetMetaByIdAsync(long metaId, CancellationToken ct = default);

    /// <summary>
    /// Query historical log metadata with pagination and filtering.
    /// Only reads from the lightweight meta table — no large fields loaded.
    /// </summary>
    Task<(List<ProxyLogMetaEntity> Items, int TotalCount)> SearchAsync(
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
    );

    /// <summary>
    /// Delete expired log metadata (and cascade-delete associated body rows).
    /// meta retention: entries older than metaRetentionDays are deleted.
    /// body retention: body rows older than bodyRetentionDays are deleted (even if meta still exists).
    /// </summary>
    Task CleanupAsync(int metaRetentionDays, int bodyRetentionDays, CancellationToken ct = default);

    /// <summary>
    /// Execute WAL checkpoint (TRUNCATE mode) to keep WAL file size bounded.
    /// Should be called after cleanup operations.
    /// </summary>
    Task CheckpointAsync(CancellationToken ct = default);

    /// <summary>
    /// Get aggregate statistics from the meta table for the last N minutes.
    /// Used by DashboardApiController.GetStats() instead of scanning the in-memory buffer.
    /// </summary>
    Task<ProxyLogStatsResult> GetStatsAsync(int recentMinutes, CancellationToken ct = default);

    /// <summary>
    /// Get traffic data aggregated by time bucket for operations dashboard.
    /// Returns time-bucketed counts of requests and errors.
    /// </summary>
    Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
        DateTime startTime,
        CancellationToken ct = default
    );

    /// <summary>
    /// Get top error routes ranked by error count for operations dashboard.
    /// </summary>
    Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
        DateTime startTime,
        int count,
        CancellationToken ct = default
    );

    /// <summary>
    /// Get alert summary: count of 5xx errors in the last N minutes.
    /// </summary>
    Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct = default);

    /// <summary>
    /// Aggregate endpoint statistics grouped by (method, upstream path, route, cluster).
    /// Percentiles are computed per group in SQL so the caller does not need to buffer logs.
    /// </summary>
    Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
        DateTime startTime,
        string? clusterId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Aggregate request and 502 counts into fixed-width time buckets for one cluster.
    /// Used by service availability timeline charts.
    /// </summary>
    Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        string? clusterId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Aggregate slow-request counts per endpoint and time bucket.
    /// A request is slow when ElapsedMs reaches the threshold.
    /// Used to tell persistent slowness from occasional spikes.
    /// </summary>
    Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        double thresholdMs,
        string? clusterId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Stream log rows matching the export query using keyset pagination. Implementations
    /// must not buffer the whole result set in memory; the dashboard export sink writes
    /// rows to the response as they arrive.
    /// </summary>
    IAsyncEnumerable<ProxyLogExportEntry> StreamForExportAsync(
        ProxyLogExportQuery query,
        CancellationToken ct = default
    );
}

/// <summary>
/// Aggregate statistics result from SQLite meta table query.
/// </summary>
public class ProxyLogStatsResult
{
    public long TotalRequests { get; set; }
    public long SuccessCount { get; set; }
    public long ErrorCount { get; set; }
    public double AvgLatencyMs { get; set; }
    public double P50LatencyMs { get; set; }
    public double P90LatencyMs { get; set; }
    public double P99LatencyMs { get; set; }
    public int RequestsPerMinute { get; set; }
}

/// <summary>
/// Time-bucketed traffic data for operations dashboard.
/// </summary>
public class ProxyLogTrafficBucket
{
    public DateTime TimeBucket { get; set; }
    public int RequestCount { get; set; }
    public int ErrorCount { get; set; }
}

/// <summary>
/// Route-level issue summary for operations dashboard.
/// </summary>
public class ProxyLogRouteIssue
{
    public string? RouteId { get; set; }
    public int TotalCount { get; set; }
    public int ErrorCount { get; set; }
}

/// <summary>
/// Aggregated statistics for one endpoint (method + normalized path within a route/cluster).
/// </summary>
public class ProxyLogEndpointStat
{
    public string? Method { get; set; }
    public string? UpstreamPath { get; set; }
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }
    public int TotalCount { get; set; }
    public int ErrorCount { get; set; }
    public int GatewayErrorCount { get; set; }
    public double AvgLatencyMs { get; set; }
    public double P50LatencyMs { get; set; }
    public double P95LatencyMs { get; set; }
    public double P99LatencyMs { get; set; }
}

/// <summary>
/// One time bucket of request / 502 counts for a cluster.
/// </summary>
public class ProxyLogStatusBucket
{
    public DateTime TimeBucket { get; set; }
    public string? ClusterId { get; set; }
    public int RequestCount { get; set; }
    public int ErrorCount { get; set; }
    public int GatewayErrorCount { get; set; }
}

/// <summary>
/// Slow-request count for one endpoint within one fixed-width time bucket.
/// </summary>
public class ProxyLogSlowEndpointBucket
{
    public string? Method { get; set; }
    public string? UpstreamPath { get; set; }
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }
    public DateTime TimeBucket { get; set; }
    public int RequestCount { get; set; }
    public int SlowCount { get; set; }
}

/// <summary>
/// Filter and safety bounds for a streaming log export. MaxRows is enforced by the
/// repository so a single request cannot walk an unbounded table.
/// </summary>
public sealed class ProxyLogExportQuery
{
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }
    public string? Level { get; set; }
    public int? StatusCodeMin { get; set; }
    public int? StatusCodeMax { get; set; }
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public string? Keyword { get; set; }
    public string? EventType { get; set; }
    public string? UpstreamPath { get; set; }
    public string? TraceId { get; set; }

    /// <summary>Include full request/response bodies and headers when true.</summary>
    public bool IncludeBody { get; set; }

    /// <summary>Hard cap on exported rows. Default 10,000; maximum 100,000.</summary>
    public int MaxRows { get; set; } = 10_000;
}

/// <summary>
/// One row yielded by a log export stream.
/// </summary>
public sealed class ProxyLogExportEntry
{
    public ProxyLogMetaEntity Meta { get; set; } = new();
    public ProxyLogBodyEntity? Body { get; set; }
}
