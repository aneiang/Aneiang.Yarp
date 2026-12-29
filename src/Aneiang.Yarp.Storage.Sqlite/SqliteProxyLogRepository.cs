using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// SQLite implementation of IProxyLogRepository.
/// Thin facade that delegates to focused sub-components:
/// - <see cref="SqliteProxyLogBatchWriter"/> for batch writes
/// - <see cref="SqliteProxyLogReader"/> for paginated queries and detail retrieval
/// - <see cref="SqliteProxyLogAggregator"/> for statistical aggregation
/// </summary>
public sealed class SqliteProxyLogRepository : IProxyLogRepository
{
    private readonly SqliteConnectionFactory _connections;
    private readonly SqliteProxyLogBatchWriter _writer;
    private readonly SqliteProxyLogReader _reader;
    private readonly SqliteProxyLogAggregator _aggregator;
    private readonly SqliteProxyLogExportReader _exportReader;
    private readonly SqliteProxyLogRequestStore _requests;

    public SqliteProxyLogRepository(
        SqliteConnectionFactory connections,
        ILogger<SqliteProxyLogRepository> logger
    )
    {
        _connections = connections;
        _writer = new SqliteProxyLogBatchWriter(connections, logger);
        _reader = new SqliteProxyLogReader(connections, _writer);
        _aggregator = new SqliteProxyLogAggregator(connections, _writer);
        _exportReader = new SqliteProxyLogExportReader(connections, _writer);
        _requests = new SqliteProxyLogRequestStore(connections);
    }

    public async Task WriteBatchAsync(
        IReadOnlyList<ProxyLogMetaEntity> metaEntries,
        IReadOnlyList<ProxyLogBodyEntity?> bodyEntries,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        await _writer.WriteBatchAsync(metaEntries, bodyEntries, ct);
    }

    public async Task RecordRequestStartedAsync(
        ProxyLogRequestStart start,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        await _requests.RecordStartedAsync(start, ct);
    }

    public async Task DiscardRequestStartedAsync(string traceId, CancellationToken ct = default)
    {
        await _writer.EnsureInitializedAsync(ct);
        await _requests.DiscardStartedAsync(traceId, ct);
    }

    public async Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchRequestsAsync(
        ProxyLogRequestQuery query,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _requests.SearchAsync(query, ct);
    }

    public async Task<ProxyLogFilterOptions> GetRequestFilterOptionsAsync(
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _requests.GetFilterOptionsAsync(ct);
    }

    public async Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(
        long metaId,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _reader.GetBodyByMetaIdAsync(metaId, ct);
    }

    public async Task<ProxyLogMetaEntity?> GetMetaByIdAsync(
        long metaId,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _reader.GetMetaByIdAsync(metaId, ct);
    }

    public async Task<(List<ProxyLogMetaEntity> Items, int TotalCount)> SearchAsync(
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
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _reader.SearchAsync(
            page,
            pageSize,
            routeId,
            clusterId,
            level,
            statusCodeMin,
            statusCodeMax,
            startTime,
            endTime,
            keyword,
            eventType,
            upstreamPath,
            traceId,
            ct
        );
    }

    public async Task CleanupAsync(
        int metaRetentionDays,
        int bodyRetentionDays,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        // Delete in bounded chunks so a large backlog never holds a write lock long enough
        // to stall the persistence consumer. Each chunk commits before the next begins.
        await DeleteExpiredChunksAsync(
            conn,
            ct,
            "DELETE FROM proxy_logs_body WHERE MetaId IN ("
                + "SELECT m.Id FROM proxy_logs_meta m WHERE m.Timestamp < datetime('now', @days || ' days') "
                + "LIMIT 1000)",
            bodyRetentionDays
        );
        await DeleteExpiredChunksAsync(
            conn,
            ct,
            "DELETE FROM proxy_logs_meta WHERE Id IN ("
                + "SELECT Id FROM proxy_logs_meta WHERE Timestamp < datetime('now', @days || ' days') "
                + "LIMIT 1000)",
            metaRetentionDays
        );

        // Summary rows follow the same retention and are deleted in time-indexed chunks.
        await _requests.CleanupAsync(conn, metaRetentionDays, ct);

        // Minute aggregates are bounded by the same retention as the meta rows they summarize.
        // One DELETE is enough here: there are at most a few rows per minute and endpoint.
        await using var aggregateCmd = conn.CreateCommand();
        aggregateCmd.CommandText = "DELETE FROM proxy_log_minute_stats WHERE Bucket < @cutoff";
        aggregateCmd.Parameters.AddWithValue(
            "@cutoff",
            DateTime.Now.AddDays(-metaRetentionDays).ToString("yyyy-MM-dd'T'HH:mm")
        );
        await aggregateCmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteExpiredChunksAsync(
        SqliteConnection conn,
        CancellationToken ct,
        string sql,
        int retentionDays
    )
    {
        while (true)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 10;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@days", $"-{retentionDays}");
            var deleted = await cmd.ExecuteNonQueryAsync(ct);
            if (deleted < 1000)
                break;

            // Yield the SQLite write lock between chunks so concurrent log batches can commit.
            await Task.Delay(50, ct);
        }
    }

    public async Task CheckpointAsync(CancellationToken ct = default)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // PASSIVE never waits for active readers or writers: a busy checkpoint is skipped and
        // retried on the next retention cycle instead of stalling the proxy's SQLite writes.
        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ProxyLogStatsResult> GetStatsAsync(
        int recentMinutes,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetStatsAsync(recentMinutes, ct);
    }

    public async Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
        DateTime startTime,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetTrafficDataAsync(startTime, ct);
    }

    public async Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
        DateTime startTime,
        int count,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetTopIssuesAsync(startTime, count, ct);
    }

    public async Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct = default)
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetRecent5xxCountAsync(minutes, ct);
    }

    public async Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
        DateTime startTime,
        string? clusterId = null,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetEndpointStatsAsync(startTime, clusterId, ct);
    }

    public async Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        string? clusterId = null,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetStatusBucketsAsync(startTime, bucketMinutes, clusterId, ct);
    }

    public async Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        double thresholdMs,
        string? clusterId = null,
        CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        return await _aggregator.GetSlowEndpointBucketsAsync(
            startTime,
            bucketMinutes,
            thresholdMs,
            clusterId,
            ct
        );
    }

    public async IAsyncEnumerable<ProxyLogExportEntry> StreamForExportAsync(
        ProxyLogExportQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    )
    {
        await _writer.EnsureInitializedAsync(ct);
        await foreach (var entry in _exportReader.StreamAsync(query, ct).WithCancellation(ct))
            yield return entry;
    }
}
