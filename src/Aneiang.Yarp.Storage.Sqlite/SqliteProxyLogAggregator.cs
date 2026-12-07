using System.Globalization;
using Aneiang.Yarp.Storage;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Handles statistical aggregation queries on proxy_logs_meta:
/// stats, traffic data, top issues, recent 5xx counts.
/// </summary>
internal sealed class SqliteProxyLogAggregator
{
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

    public async Task<ProxyLogStatsResult> GetStatsAsync(int recentMinutes, CancellationToken ct)
    {
        if (!HasColumn("StatusCode"))
            return new ProxyLogStatsResult();

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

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

        var recentMinutesSpan = recentMinutes > 0 ? recentMinutes : 1;
        result.RequestsPerMinute =
            result.TotalRequests > 0 ? (int)(result.TotalRequests / recentMinutesSpan) : 0;

        if (HasColumn("ElapsedMs") && HasColumn("EventType"))
        {
            result.P50LatencyMs = await GetPercentileAsync(conn, fromTime, 0.50, ct);
            result.P90LatencyMs = await GetPercentileAsync(conn, fromTime, 0.90, ct);
            result.P99LatencyMs = await GetPercentileAsync(conn, fromTime, 0.99, ct);
        }

        return result;
    }

    public async Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
        DateTime startTime,
        CancellationToken ct
    )
    {
        if (!HasColumn("StatusCode"))
            return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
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
                    ElapsedMs, StatusCode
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
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) AS errors,
                SUM(CASE WHEN StatusCode = 502 THEN 1 ELSE 0 END) AS gw_errors,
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
        await using var cmd = conn.CreateCommand();

        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        var clusterFilter =
            clusterId != null && HasColumn("ClusterId") ? "AND ClusterId = @cluster" : "";

        cmd.CommandText = $"""
            SELECT
                COALESCE(ClusterId, '') AS cluster_id,
                strftime('%Y-%m-%dT%H:', Timestamp, 'localtime') ||
                    printf('%02d:00', (CAST(strftime('%M', Timestamp, 'localtime') AS INTEGER) / @bucket) * @bucket) AS time_bucket,
                COUNT(*) AS total,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) AS errors,
                SUM(CASE WHEN StatusCode = 502 THEN 1 ELSE 0 END) AS gw_errors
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
