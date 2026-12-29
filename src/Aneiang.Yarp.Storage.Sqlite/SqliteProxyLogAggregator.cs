using System.Globalization;
using Aneiang.Yarp.Storage;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Statistical aggregation queries for proxy logs. Whenever minute-bucket aggregates are
/// available the queries read those compact rows; older databases fall back to scanning
/// proxy_logs_meta so an upgrade never makes historical charts disappear.
/// </summary>
internal sealed class SqliteProxyLogAggregator
{
    private const string BucketFormat = "yyyy-MM-dd'T'HH:mm";

    private readonly SqliteConnectionFactory _connections;
    private readonly SqliteProxyLogBatchWriter _writer;

    public SqliteProxyLogAggregator(
        SqliteConnectionFactory connections,
        SqliteProxyLogBatchWriter writer
    )
    {
        _connections = connections;
        _writer = writer;
    }

    private bool HasColumn(string name) => _writer.MetaColumns.Contains(name);

    // ─────────────────────────── Minute aggregate reader ───────────────────────────

    private sealed class AggregateRow
    {
        public string Bucket = string.Empty;
        public string RouteId = string.Empty;
        public string ClusterId = string.Empty;
        public string Method = string.Empty;
        public string Path = string.Empty;
        public long TotalCount;
        public long ErrorCount;
        public long ServerErrorCount;
        public long GatewayErrorCount;
        public long SlowCount;
        public double LatencySum;
        public long LatencySampleCount;
        public int[] Histogram = ProxyLogHistogram.Empty();
    }

    private async Task<List<AggregateRow>> LoadAggregatesAsync(
        SqliteConnection conn,
        DateTime fromTime,
        string? clusterId,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        var clusterFilter = clusterId != null ? " AND ClusterId = @cluster" : string.Empty;
        cmd.CommandText = $"""
            SELECT Bucket, RouteId, ClusterId, Method, Path, TotalCount, ErrorCount,
                   ServerErrorCount, GatewayErrorCount, SlowCount, LatencySum,
                   LatencySampleCount, Histogram
            FROM proxy_log_minute_stats
            WHERE Bucket >= @from {clusterFilter}
            """;
        cmd.Parameters.AddWithValue(
            "@from",
            fromTime.ToString(BucketFormat, CultureInfo.InvariantCulture)
        );
        if (clusterId != null)
            cmd.Parameters.AddWithValue("@cluster", clusterId);

        var rows = new List<AggregateRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var histogramOrdinal = reader.GetOrdinal("Histogram");
            rows.Add(
                new AggregateRow
                {
                    Bucket = reader.GetString(0),
                    RouteId = reader.GetString(1),
                    ClusterId = reader.GetString(2),
                    Method = reader.GetString(3),
                    Path = reader.GetString(4),
                    TotalCount = reader.GetInt64(5),
                    ErrorCount = reader.GetInt64(6),
                    ServerErrorCount = reader.GetInt64(7),
                    GatewayErrorCount = reader.GetInt64(8),
                    SlowCount = reader.GetInt64(9),
                    LatencySum = reader.IsDBNull(10) ? 0 : reader.GetDouble(10),
                    LatencySampleCount = reader.IsDBNull(11) ? 0 : reader.GetInt64(11),
                    Histogram = ProxyLogHistogram.Deserialize(
                        reader.IsDBNull(histogramOrdinal)
                            ? null
                            : reader.GetString(histogramOrdinal)
                    ),
                }
            );
        }
        return rows;
    }

    private static DateTime ParseBucket(string bucket) =>
        DateTime.ParseExact(bucket, BucketFormat, CultureInfo.InvariantCulture);

    // ───────────────────────────────── Stats ──────────────────────────────────────

    public async Task<ProxyLogStatsResult> GetStatsAsync(int recentMinutes, CancellationToken ct)
    {
        if (!HasColumn("StatusCode"))
            return new ProxyLogStatsResult();

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var fromTime = DateTime.Now.AddMinutes(-recentMinutes);
        var rows = await LoadAggregatesAsync(conn, fromTime, null, ct);
        if (rows.Count == 0)
            return await GetStatsFromRawAsync(conn, recentMinutes, ct);

        var total = 0L;
        var errors = 0L;
        var latencySum = 0d;
        var latencySamples = 0L;
        var histogram = ProxyLogHistogram.Empty();
        foreach (var row in rows)
        {
            total += row.TotalCount;
            errors += row.ErrorCount;
            latencySum += row.LatencySum;
            latencySamples += row.LatencySampleCount;
            ProxyLogHistogram.MergeInto(histogram, row.Histogram);
        }

        var minutes = recentMinutes > 0 ? recentMinutes : 1;
        return new ProxyLogStatsResult
        {
            TotalRequests = total,
            SuccessCount = total - errors,
            ErrorCount = errors,
            AvgLatencyMs = latencySamples > 0 ? latencySum / latencySamples : 0,
            P50LatencyMs = ProxyLogHistogram.Quantile(histogram, 0.50),
            P90LatencyMs = ProxyLogHistogram.Quantile(histogram, 0.90),
            P99LatencyMs = ProxyLogHistogram.Quantile(histogram, 0.99),
            RequestsPerMinute = total > 0 ? (int)(total / minutes) : 0,
        };
    }

    private async Task<ProxyLogStatsResult> GetStatsFromRawAsync(
        SqliteConnection conn,
        int recentMinutes,
        CancellationToken ct
    )
    {
        var fromTime = DateTime.Now.AddMinutes(-recentMinutes).ToString("O");
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";

        await using var statsCmd = conn.CreateCommand();
        statsCmd.CommandText = $"""
            SELECT
                COUNT(*) as total,
                SUM(CASE WHEN StatusCode BETWEEN 200 AND 399 THEN 1 ELSE 0 END) as success,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as errors,
                AVG(CASE WHEN ElapsedMs > 0 THEN ElapsedMs ELSE NULL END) as avg_latency,
                COUNT(*) as recent_count
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter}
            """;
        statsCmd.Parameters.AddWithValue("@from", fromTime);
        await using var reader = await statsCmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);

        var result = new ProxyLogStatsResult
        {
            TotalRequests = reader.IsDBNull(0) ? 0 : reader.GetInt64(0),
            SuccessCount = reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
            ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
            AvgLatencyMs = reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
        };

        var minutes = recentMinutes > 0 ? recentMinutes : 1;
        result.RequestsPerMinute =
            result.TotalRequests > 0 ? (int)(result.TotalRequests / minutes) : 0;

        if (HasColumn("ElapsedMs") && HasColumn("EventType"))
        {
            result.P50LatencyMs = await GetPercentileAsync(conn, fromTime, 0.50, ct);
            result.P90LatencyMs = await GetPercentileAsync(conn, fromTime, 0.90, ct);
            result.P99LatencyMs = await GetPercentileAsync(conn, fromTime, 0.99, ct);
        }

        return result;
    }

    // ─────────────────────────────── Traffic ──────────────────────────────────────

    public async Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
        DateTime startTime,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode"))
            return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        var rows = await LoadAggregatesAsync(conn, startTime, null, ct);
        if (rows.Count == 0)
            return await GetTrafficDataFromRawAsync(conn, startTime, ct);

        var buckets = new Dictionary<string, ProxyLogTrafficBucket>();
        foreach (var row in rows)
        {
            if (!buckets.TryGetValue(row.Bucket, out var bucket))
                buckets[row.Bucket] = bucket = new ProxyLogTrafficBucket
                {
                    TimeBucket = ParseBucket(row.Bucket),
                };
            bucket.RequestCount += (int)Math.Min(int.MaxValue, row.TotalCount);
            bucket.ErrorCount += (int)Math.Min(int.MaxValue, row.ErrorCount);
        }
        return buckets.Values.OrderBy(b => b.TimeBucket).ToList();
    }

    private async Task<List<ProxyLogTrafficBucket>> GetTrafficDataFromRawAsync(
        SqliteConnection conn,
        DateTime startTime,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT
                strftime('%Y-%m-%d %H:%M', Timestamp, 'localtime') as time_bucket,
                COUNT(*) as request_count,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as error_count
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter}
            GROUP BY time_bucket
            ORDER BY time_bucket
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));

        var result = new List<ProxyLogTrafficBucket>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                new ProxyLogTrafficBucket
                {
                    TimeBucket = DateTime.Parse(
                        reader.GetString(0),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind
                    ),
                    RequestCount = reader.GetInt32(1),
                    ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                }
            );
        }
        return result;
    }

    // ─────────────────────────────── Issues ───────────────────────────────────────

    public async Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
        DateTime startTime,
        int count,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode") || !HasColumn("RouteId"))
            return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        var rows = await LoadAggregatesAsync(conn, startTime, null, ct);
        if (rows.Count == 0)
            return await GetTopIssuesFromRawAsync(conn, startTime, count, ct);

        var issues = new Dictionary<string, ProxyLogRouteIssue>();
        foreach (var row in rows)
        {
            if (!issues.TryGetValue(row.RouteId, out var issue))
                issues[row.RouteId] = issue = new ProxyLogRouteIssue { RouteId = row.RouteId };
            issue.TotalCount += (int)Math.Min(int.MaxValue, row.TotalCount);
            issue.ErrorCount += (int)Math.Min(int.MaxValue, row.ErrorCount);
        }
        return issues.Values.OrderByDescending(i => i.ErrorCount).Take(count).ToList();
    }

    private async Task<List<ProxyLogRouteIssue>> GetTopIssuesFromRawAsync(
        SqliteConnection conn,
        DateTime startTime,
        int count,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT
                RouteId,
                COUNT(*) as total_count,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as error_count
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter}
            GROUP BY RouteId
            ORDER BY error_count DESC
            LIMIT @lim
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));
        cmd.Parameters.AddWithValue("@lim", count);

        var result = new List<ProxyLogRouteIssue>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                new ProxyLogRouteIssue
                {
                    RouteId = reader.IsDBNull(0) ? null : reader.GetString(0),
                    TotalCount = reader.GetInt32(1),
                    ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                }
            );
        }
        return result;
    }

    public async Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct)
    {
        if (!HasColumn("StatusCode"))
            return 0;

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        var rows = await LoadAggregatesAsync(conn, DateTime.Now.AddMinutes(-minutes), null, ct);
        if (rows.Count > 0)
            return (int)Math.Min(int.MaxValue, rows.Sum(r => r.ServerErrorCount));

        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM proxy_logs_meta
            WHERE Timestamp >= datetime('now', @mins || ' minutes')
              AND StatusCode >= 500
              {eventFilter}
            """;
        cmd.Parameters.AddWithValue("@mins", $"-{minutes}");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    // ─────────────────────────── Endpoint stats ───────────────────────────────────

    public async Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
        DateTime startTime,
        string? clusterId,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode"))
            return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        var rows = await LoadAggregatesAsync(conn, startTime, clusterId, ct);
        if (rows.Count == 0)
            return await GetEndpointStatsFromRawAsync(conn, startTime, clusterId, ct);

        var groups =
            new Dictionary<
                (string Method, string Path, string RouteId, string ClusterId),
                (
                    long Total,
                    long Errors,
                    long GatewayErrors,
                    double LatencySum,
                    long LatencySamples,
                    int[] Histogram
                )
            >();

        foreach (var row in rows)
        {
            var key = (row.Method, row.Path, row.RouteId, row.ClusterId);
            if (!groups.TryGetValue(key, out var group))
            {
                group = (0, 0, 0, 0, 0, ProxyLogHistogram.Empty());
                groups[key] = group;
            }
            group.Total += row.TotalCount;
            group.Errors += row.ErrorCount;
            group.GatewayErrors += row.GatewayErrorCount;
            group.LatencySum += row.LatencySum;
            group.LatencySamples += row.LatencySampleCount;
            ProxyLogHistogram.MergeInto(group.Histogram, row.Histogram);
            groups[key] = group;
        }

        var result = new List<ProxyLogEndpointStat>(groups.Count);
        foreach (var ((method, path, route, cluster), group) in groups)
        {
            result.Add(
                new ProxyLogEndpointStat
                {
                    Method = method,
                    UpstreamPath = path,
                    RouteId = route,
                    ClusterId = cluster,
                    TotalCount = (int)Math.Min(int.MaxValue, group.Total),
                    ErrorCount = (int)Math.Min(int.MaxValue, group.Errors),
                    GatewayErrorCount = (int)Math.Min(int.MaxValue, group.GatewayErrors),
                    AvgLatencyMs =
                        group.LatencySamples > 0 ? group.LatencySum / group.LatencySamples : 0,
                    P50LatencyMs = ProxyLogHistogram.Quantile(group.Histogram, 0.50),
                    P95LatencyMs = ProxyLogHistogram.Quantile(group.Histogram, 0.95),
                    P99LatencyMs = ProxyLogHistogram.Quantile(group.Histogram, 0.99),
                }
            );
        }
        return result.OrderByDescending(s => s.TotalCount).ToList();
    }

    private async Task<List<ProxyLogEndpointStat>> GetEndpointStatsFromRawAsync(
        SqliteConnection conn,
        DateTime startTime,
        string? clusterId,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        var clusterFilter =
            clusterId != null && HasColumn("ClusterId") ? "AND ClusterId = @cluster" : "";
        var hasGatewayError = HasColumn("GatewayError");
        var errorExpr = hasGatewayError
            ? "(StatusCode >= 400 OR (GatewayError IS NOT NULL AND GatewayError <> ''))"
            : "StatusCode >= 400";
        var gatewayExpr = hasGatewayError
            ? "(StatusCode IN (502, 504) OR (GatewayError IS NOT NULL AND GatewayError <> ''))"
            : "StatusCode IN (502, 504)";
        // The ranked CTE selects from base, so GatewayError must be projected here too
        // before the error expressions can reference it.
        var gatewayErrorSelect = hasGatewayError ? ", GatewayError" : "";

        cmd.CommandText = $"""
            WITH base AS (
                SELECT
                    COALESCE(Method, '') AS Method,
                    CASE WHEN instr(UpstreamPath, '?') > 0
                         THEN substr(UpstreamPath, 1, instr(UpstreamPath, '?') - 1)
                         ELSE COALESCE(UpstreamPath, '') END AS Path,
                    COALESCE(RouteId, '') AS RouteId,
                    COALESCE(ClusterId, '') AS ClusterId,
                    ElapsedMs, StatusCode{gatewayErrorSelect}
                FROM proxy_logs_meta
                WHERE Timestamp >= @from {eventFilter} {clusterFilter}
            ),
            ranked AS (
                SELECT *,
                    ROW_NUMBER() OVER (
                        PARTITION BY Method, Path, RouteId, ClusterId ORDER BY ElapsedMs
                    ) AS rn,
                    COUNT(*) OVER (
                        PARTITION BY Method, Path, RouteId, ClusterId
                    ) AS cnt
                FROM base
            )
            SELECT
                Method, Path, RouteId, ClusterId,
                COUNT(*) AS total,
                SUM(CASE WHEN {errorExpr} THEN 1 ELSE 0 END) AS errors,
                SUM(CASE WHEN {gatewayExpr} THEN 1 ELSE 0 END) AS gw_errors,
                AVG(CASE WHEN ElapsedMs > 0 THEN ElapsedMs ELSE NULL END) AS avg_ms,
                MAX(CASE WHEN rn = MAX(1, CAST(cnt * 0.50 AS INTEGER)) THEN ElapsedMs ELSE 0 END) AS p50,
                MAX(CASE WHEN rn = MAX(1, CAST(cnt * 0.95 AS INTEGER)) THEN ElapsedMs ELSE 0 END) AS p95,
                MAX(CASE WHEN rn = MAX(1, CAST(cnt * 0.99 AS INTEGER)) THEN ElapsedMs ELSE 0 END) AS p99
            FROM ranked
            GROUP BY Method, Path, RouteId, ClusterId
            ORDER BY total DESC
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));
        if (clusterFilter.Length > 0)
            cmd.Parameters.AddWithValue("@cluster", clusterId!);

        var result = new List<ProxyLogEndpointStat>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                new ProxyLogEndpointStat
                {
                    Method = reader.GetString(0),
                    UpstreamPath = reader.GetString(1),
                    RouteId = reader.GetString(2),
                    ClusterId = reader.GetString(3),
                    TotalCount = reader.GetInt32(4),
                    ErrorCount = reader.GetInt32(5),
                    GatewayErrorCount = reader.GetInt32(6),
                    AvgLatencyMs = reader.IsDBNull(7) ? 0 : reader.GetDouble(7),
                    P50LatencyMs = reader.IsDBNull(8) ? 0 : reader.GetDouble(8),
                    P95LatencyMs = reader.IsDBNull(9) ? 0 : reader.GetDouble(9),
                    P99LatencyMs = reader.IsDBNull(10) ? 0 : reader.GetDouble(10),
                }
            );
        }
        return result;
    }

    // ────────────────────────── Status buckets ────────────────────────────────────

    public async Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        string? clusterId,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode"))
            return [];

        var buckets = Math.Clamp(bucketMinutes, 1, 60);
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        var rows = await LoadAggregatesAsync(conn, startTime, clusterId, ct);
        if (rows.Count == 0)
            return await GetStatusBucketsFromRawAsync(conn, startTime, buckets, clusterId, ct);

        var groups = new Dictionary<(string ClusterId, DateTime Bucket), ProxyLogStatusBucket>();
        foreach (var row in rows)
        {
            var minute = (long)
                Math.Floor((ParseBucket(row.Bucket) - DateTime.UnixEpoch).TotalMinutes);
            var aligned = DateTime.UnixEpoch.AddMinutes(minute / buckets * buckets);
            var key = (row.ClusterId, aligned);
            if (!groups.TryGetValue(key, out var bucket))
                groups[key] = bucket = new ProxyLogStatusBucket
                {
                    ClusterId = row.ClusterId,
                    TimeBucket = aligned,
                };
            bucket.RequestCount += (int)Math.Min(int.MaxValue, row.TotalCount);
            bucket.ErrorCount += (int)Math.Min(int.MaxValue, row.ErrorCount);
            bucket.GatewayErrorCount += (int)Math.Min(int.MaxValue, row.GatewayErrorCount);
        }
        return groups.Values.OrderBy(b => b.TimeBucket).ToList();
    }

    private async Task<List<ProxyLogStatusBucket>> GetStatusBucketsFromRawAsync(
        SqliteConnection conn,
        DateTime startTime,
        int buckets,
        string? clusterId,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        var clusterFilter =
            clusterId != null && HasColumn("ClusterId") ? "AND ClusterId = @cluster" : "";
        var errorExpr = HasColumn("GatewayError")
            ? "(StatusCode >= 400 OR (GatewayError IS NOT NULL AND GatewayError <> ''))"
            : "StatusCode >= 400";
        var gatewayExpr = HasColumn("GatewayError")
            ? "(StatusCode IN (502, 504) OR (GatewayError IS NOT NULL AND GatewayError <> ''))"
            : "StatusCode IN (502, 504)";

        cmd.CommandText = $"""
            SELECT
                COALESCE(ClusterId, '') AS cluster_id,
                strftime('%Y-%m-%dT%H:', Timestamp, 'localtime') ||
                    printf('%02d:00', (CAST(strftime('%M', Timestamp, 'localtime') AS INTEGER) / @bucket) * @bucket) AS time_bucket,
                COUNT(*) AS total,
                SUM(CASE WHEN {errorExpr} THEN 1 ELSE 0 END) AS errors,
                SUM(CASE WHEN {gatewayExpr} THEN 1 ELSE 0 END) AS gw_errors
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter} {clusterFilter}
            GROUP BY cluster_id, time_bucket
            ORDER BY time_bucket
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));
        cmd.Parameters.AddWithValue("@bucket", buckets);
        if (clusterFilter.Length > 0)
            cmd.Parameters.AddWithValue("@cluster", clusterId!);

        var result = new List<ProxyLogStatusBucket>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                new ProxyLogStatusBucket
                {
                    ClusterId = reader.GetString(0),
                    TimeBucket = DateTime.Parse(
                        reader.GetString(1),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind
                    ),
                    RequestCount = reader.GetInt32(2),
                    ErrorCount = reader.GetInt32(3),
                    GatewayErrorCount = reader.GetInt32(4),
                }
            );
        }
        return result;
    }

    // ──────────────────────── Slow endpoint buckets ───────────────────────────────

    // Kept on raw rows: the threshold is operator-configurable (100-600000 ms), while the
    // aggregate stores only a fixed 1000 ms slow flag. Exactness wins over speed here.
    public async Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        double thresholdMs,
        string? clusterId,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode") || !HasColumn("ElapsedMs"))
            return [];

        var buckets = Math.Clamp(bucketMinutes, 1, 60);
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();

        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        var clusterFilter =
            clusterId != null && HasColumn("ClusterId") ? "AND ClusterId = @cluster" : "";

        cmd.CommandText = $"""
            WITH base AS (
                SELECT
                    COALESCE(Method, '') AS Method,
                    CASE WHEN instr(UpstreamPath, '?') > 0
                         THEN substr(UpstreamPath, 1, instr(UpstreamPath, '?') - 1)
                         ELSE COALESCE(UpstreamPath, '') END AS Path,
                    COALESCE(RouteId, '') AS RouteId,
                    COALESCE(ClusterId, '') AS ClusterId,
                    ElapsedMs,
                    strftime('%Y-%m-%dT%H:', Timestamp, 'localtime') ||
                        printf('%02d:00', (CAST(strftime('%M', Timestamp, 'localtime') AS INTEGER) / @bucket) * @bucket) AS time_bucket
                FROM proxy_logs_meta
                WHERE Timestamp >= @from {eventFilter} {clusterFilter}
                  AND ElapsedMs IS NOT NULL
            )
            SELECT
                Method, Path, RouteId, ClusterId, time_bucket,
                COUNT(*) AS total,
                SUM(CASE WHEN ElapsedMs >= @threshold THEN 1 ELSE 0 END) AS slow
            FROM base
            GROUP BY Method, Path, RouteId, ClusterId, time_bucket
            ORDER BY time_bucket
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));
        cmd.Parameters.AddWithValue("@bucket", buckets);
        cmd.Parameters.AddWithValue("@threshold", thresholdMs);
        if (clusterFilter.Length > 0)
            cmd.Parameters.AddWithValue("@cluster", clusterId!);

        var result = new List<ProxyLogSlowEndpointBucket>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(
                new ProxyLogSlowEndpointBucket
                {
                    Method = reader.GetString(0),
                    UpstreamPath = reader.GetString(1),
                    RouteId = reader.GetString(2),
                    ClusterId = reader.GetString(3),
                    TimeBucket = DateTime.Parse(
                        reader.GetString(4),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind
                    ),
                    RequestCount = reader.GetInt32(5),
                    SlowCount = reader.GetInt32(6),
                }
            );
        }
        return result;
    }

    private static async Task<double> GetPercentileAsync(
        SqliteConnection conn,
        string fromTime,
        double percentile,
        CancellationToken ct
    )
    {
        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = """
            SELECT COUNT(*) FROM proxy_logs_meta
            WHERE Timestamp >= @from AND EventType = 'ProxyResponse' AND ElapsedMs > 0
            """;
        countCmd.Parameters.AddWithValue("@from", fromTime);
        var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));
        if (total == 0)
            return 0;

        var offset = (int)(total * percentile);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ElapsedMs FROM proxy_logs_meta
            WHERE Timestamp >= @from AND EventType = 'ProxyResponse' AND ElapsedMs > 0
            ORDER BY ElapsedMs
            LIMIT 1 OFFSET @off
            """;
        cmd.Parameters.AddWithValue("@from", fromTime);
        cmd.Parameters.AddWithValue("@off", offset);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DBNull or null ? 0 : Convert.ToDouble(result);
    }
}
