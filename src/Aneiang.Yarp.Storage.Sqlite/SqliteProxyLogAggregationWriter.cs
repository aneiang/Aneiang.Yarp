using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Writes minute-bucket aggregates in the same transaction as the log batch insert, so the
/// monitoring tables can never drift from the rows they summarize.
/// </summary>
internal sealed class SqliteProxyLogAggregationWriter
{
    private readonly record struct AggregateKey(
        string Bucket,
        string RouteId,
        string ClusterId,
        string Method,
        string Path
    );

    private sealed class Accumulator
    {
        public long TotalCount;
        public long ErrorCount;
        public long ServerErrorCount;
        public long GatewayErrorCount;
        public long SlowCount;
        public double LatencySum;
        public long LatencySampleCount;
        public int[] Histogram = ProxyLogHistogram.Empty();
    }

    public async Task WriteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<ProxyLogMetaEntity> entries,
        CancellationToken ct
    )
    {
        if (entries.Count == 0)
            return;

        var groups = new Dictionary<AggregateKey, Accumulator>();
        foreach (var meta in entries)
        {
            // ProxyRequest rows carry no latency/status. They are useful in the live panel
            // but must not skew the response-time aggregates.
            if (!string.Equals(meta.EventType, "ProxyResponse", StringComparison.Ordinal))
                continue;

            var key = new AggregateKey(
                MinuteBucket(meta.Timestamp),
                meta.RouteId ?? string.Empty,
                meta.ClusterId ?? string.Empty,
                meta.Method ?? string.Empty,
                NormalizePath(meta.UpstreamPath)
            );
            if (!groups.TryGetValue(key, out var accumulator))
                groups[key] = accumulator = new Accumulator();

            accumulator.TotalCount++;
            // Same taxonomy as the monitoring and history filters: gateway error wins over
            // a downstream 5xx, and a timed-out/cancelled forward is a gateway error even
            // when the recorded status is not 502.
            var gatewayError = ProxyLogErrorClassifier.IsGatewayError(
                meta.StatusCode,
                meta.GatewayError
            );
            if (ProxyLogErrorClassifier.IsError(meta.StatusCode, meta.GatewayError))
                accumulator.ErrorCount++;
            if (meta.StatusCode >= 500)
                accumulator.ServerErrorCount++;
            if (gatewayError)
                accumulator.GatewayErrorCount++;
            if (meta.ElapsedMs >= 1000)
                accumulator.SlowCount++;
            if (meta.ElapsedMs > 0)
            {
                accumulator.LatencySum += meta.ElapsedMs;
                accumulator.LatencySampleCount++;
            }
            accumulator.Histogram[ProxyLogHistogram.IndexOf(meta.ElapsedMs)]++;
        }

        foreach (var (key, delta) in groups)
        {
            var existing = await LoadAsync(conn, tx, key, ct) ?? new Accumulator();
            existing.TotalCount += delta.TotalCount;
            existing.ErrorCount += delta.ErrorCount;
            existing.ServerErrorCount += delta.ServerErrorCount;
            existing.GatewayErrorCount += delta.GatewayErrorCount;
            existing.SlowCount += delta.SlowCount;
            existing.LatencySum += delta.LatencySum;
            existing.LatencySampleCount += delta.LatencySampleCount;
            ProxyLogHistogram.MergeInto(existing.Histogram, delta.Histogram);
            await UpsertAsync(conn, tx, key, existing, ct);
        }
    }

    private static async Task<Accumulator?> LoadAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        AggregateKey key,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT TotalCount, ErrorCount, ServerErrorCount, GatewayErrorCount, SlowCount,
                   LatencySum, LatencySampleCount, Histogram
            FROM proxy_log_minute_stats
            WHERE Bucket = @bucket AND RouteId = @route AND ClusterId = @cluster
              AND Method = @method AND Path = @path
            """;
        AddKeyParameters(cmd, key);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var histogramOrdinal = reader.GetOrdinal("Histogram");
        return new Accumulator
        {
            TotalCount = reader.GetInt64(0),
            ErrorCount = reader.GetInt64(1),
            ServerErrorCount = reader.GetInt64(2),
            GatewayErrorCount = reader.GetInt64(3),
            SlowCount = reader.GetInt64(4),
            LatencySum = reader.GetDouble(5),
            LatencySampleCount = reader.GetInt64(6),
            Histogram = ProxyLogHistogram.Deserialize(
                reader.IsDBNull(histogramOrdinal) ? null : reader.GetString(histogramOrdinal)
            ),
        };
    }

    private static async Task UpsertAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        AggregateKey key,
        Accumulator value,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO proxy_log_minute_stats
                (Bucket, RouteId, ClusterId, Method, Path, TotalCount, ErrorCount,
                 ServerErrorCount, GatewayErrorCount, SlowCount, LatencySum,
                 LatencySampleCount, Histogram)
            VALUES
                (@bucket, @route, @cluster, @method, @path, @total, @errors,
                 @serverErrors, @gatewayErrors, @slow, @latencySum,
                 @latencySamples, @histogram)
            ON CONFLICT(Bucket, RouteId, ClusterId, Method, Path) DO UPDATE SET
                TotalCount = excluded.TotalCount,
                ErrorCount = excluded.ErrorCount,
                ServerErrorCount = excluded.ServerErrorCount,
                GatewayErrorCount = excluded.GatewayErrorCount,
                SlowCount = excluded.SlowCount,
                LatencySum = excluded.LatencySum,
                LatencySampleCount = excluded.LatencySampleCount,
                Histogram = excluded.Histogram
            """;
        AddKeyParameters(cmd, key);
        cmd.Parameters.AddWithValue("@total", value.TotalCount);
        cmd.Parameters.AddWithValue("@errors", value.ErrorCount);
        cmd.Parameters.AddWithValue("@serverErrors", value.ServerErrorCount);
        cmd.Parameters.AddWithValue("@gatewayErrors", value.GatewayErrorCount);
        cmd.Parameters.AddWithValue("@slow", value.SlowCount);
        cmd.Parameters.AddWithValue("@latencySum", value.LatencySum);
        cmd.Parameters.AddWithValue("@latencySamples", value.LatencySampleCount);
        cmd.Parameters.AddWithValue("@histogram", ProxyLogHistogram.Serialize(value.Histogram));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddKeyParameters(SqliteCommand cmd, AggregateKey key)
    {
        cmd.Parameters.AddWithValue("@bucket", key.Bucket);
        cmd.Parameters.AddWithValue("@route", key.RouteId);
        cmd.Parameters.AddWithValue("@cluster", key.ClusterId);
        cmd.Parameters.AddWithValue("@method", key.Method);
        cmd.Parameters.AddWithValue("@path", key.Path);
    }

    private static string MinuteBucket(string timestamp) =>
        string.IsNullOrEmpty(timestamp) || timestamp.Length < 16
            ? timestamp ?? string.Empty
            : timestamp[..16]; // ISO 8601 "yyyy-MM-ddTHH:mm:ss..." -> minute precision.

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;
        var query = path.IndexOf('?');
        return query > 0 ? path[..query] : path;
    }
}
