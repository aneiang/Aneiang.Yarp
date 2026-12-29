using System.Collections.Concurrent;
using System.Text;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Owns proxy_logs_requests: in-flight insert on request start, completion sync from the
/// response meta batch, indexed history search with FTS5 trigram keyword lookup, cached
/// count and distinct filter values. Kept separate from the legacy meta/body reader so the
/// hot history path never touches those tables.
/// </summary>
internal sealed class SqliteProxyLogRequestStore
{
    private const int CountCacheTtlSeconds = 10;
    private const int MaxCountCacheEntries = 512;

    private readonly SqliteConnectionFactory _connections;
    private readonly ConcurrentDictionary<string, (int Count, long ExpiresAtTicks)> _countCache =
        new(StringComparer.Ordinal);

    public SqliteProxyLogRequestStore(SqliteConnectionFactory connections)
    {
        _connections = connections;
    }

    public async Task RecordStartedAsync(ProxyLogRequestStart start, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(start.TraceId))
            return;

        var search = BuildSearchText(
            start.Method,
            start.Path,
            start.RouteId,
            start.ClusterId,
            start.TraceId,
            null,
            null,
            null
        );

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO proxy_logs_requests
                (StartedAt, TraceId, Method, Path, RouteId, ClusterId, SearchText,
                 ConfigVersion, InstanceId, PluginChain)
            VALUES (@st, @tid, @m, @p, @r, @c, @search, @cv, @iid, @chain)
            ON CONFLICT(TraceId) DO UPDATE SET
                StartedAt = excluded.StartedAt,
                Method = COALESCE(excluded.Method, Method),
                Path = COALESCE(excluded.Path, Path),
                RouteId = COALESCE(excluded.RouteId, RouteId),
                ClusterId = COALESCE(excluded.ClusterId, ClusterId),
                SearchText = excluded.SearchText,
                ConfigVersion = COALESCE(excluded.ConfigVersion, ConfigVersion),
                InstanceId = COALESCE(excluded.InstanceId, InstanceId),
                PluginChain = COALESCE(excluded.PluginChain, PluginChain)
            """;
        cmd.Parameters.AddWithValue("@st", start.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@tid", start.TraceId);
        cmd.Parameters.AddWithValue("@m", (object?)start.Method ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@p", (object?)start.Path ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@r", (object?)start.RouteId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@c", (object?)start.ClusterId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@search", search);
        cmd.Parameters.AddWithValue("@cv", (object?)start.ConfigVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@iid", (object?)start.InstanceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@chain", (object?)start.PluginChain ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Remove an in-flight row when the completed request ends up not being persisted
    /// (sampled out). Only rows that never received a response status are removed.
    /// </summary>
    public async Task DiscardStartedAsync(string traceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return;

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM proxy_logs_requests WHERE TraceId = @tid AND StatusCode IS NULL";
        cmd.Parameters.AddWithValue("@tid", traceId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Sync the request summary rows from freshly inserted meta rows inside the writer's
    /// transaction. A started row is updated by TraceId; when no start row exists (unsampled
    /// error recovered at completion, legacy writer, tests) the row is inserted here.
    /// </summary>
    public static async Task SyncFromMetaChunkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<ProxyLogMetaEntity> entries,
        int offset,
        int count,
        long[] metaIds,
        CancellationToken ct
    )
    {
        await using var updateCmd = conn.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = """
            UPDATE proxy_logs_requests SET
                Method = COALESCE(@m, Method),
                Path = COALESCE(@p, Path),
                RouteId = COALESCE(@r, RouteId),
                ClusterId = COALESCE(@c, ClusterId),
                StatusCode = @sc,
                ElapsedMs = @el,
                GatewayError = COALESCE(@ge, GatewayError),
                Destination = COALESCE(@dest, Destination),
                RequestMetaId = CASE WHEN @isreq = 1 THEN @mid ELSE RequestMetaId END,
                ResponseMetaId = CASE WHEN @isreq = 0 THEN @mid ELSE ResponseMetaId END,
                SearchText = @search,
                StartedAt = COALESCE(NULLIF(StartedAt, ''), NULLIF(@start, ''), @st),
                ConfigVersion = COALESCE(@cv, ConfigVersion),
                InstanceId = COALESCE(@iid, InstanceId),
                PluginChain = COALESCE(@chain, PluginChain)
            WHERE TraceId = @tid
            """;

        await using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText = """
            INSERT OR IGNORE INTO proxy_logs_requests
                (StartedAt, TraceId, Method, Path, RouteId, ClusterId,
                 StatusCode, ElapsedMs, GatewayError, Destination,
                 RequestMetaId, ResponseMetaId, SearchText,
                 ConfigVersion, InstanceId, PluginChain)
            VALUES (COALESCE(NULLIF(@start, ''), @st), @tid, @m, @p, @r, @c, @sc, @el, @ge, @dest,
                    @reqmid, @respmid, @search, @cv, @iid, @chain)
            """;

        for (var i = 0; i < count; i++)
        {
            var meta = entries[offset + i];
            if (string.IsNullOrWhiteSpace(meta.TraceId))
                continue;

            var isRequestMeta = string.Equals(
                meta.EventType,
                "ProxyRequest",
                StringComparison.OrdinalIgnoreCase
            );
            var destination = meta.Destination ?? meta.DownstreamUrl;
            var search = BuildSearchText(
                meta.Method,
                meta.UpstreamPath,
                meta.RouteId,
                meta.ClusterId,
                meta.TraceId,
                isRequestMeta ? null : meta.StatusCode,
                meta.GatewayError,
                destination
            );

            updateCmd.Parameters.Clear();
            updateCmd.Parameters.AddWithValue("@m", (object?)meta.Method ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@p", (object?)meta.UpstreamPath ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@r", (object?)meta.RouteId ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@c", (object?)meta.ClusterId ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue(
                "@sc",
                isRequestMeta ? DBNull.Value : meta.StatusCode
            );
            updateCmd.Parameters.AddWithValue("@el", meta.ElapsedMs);
            updateCmd.Parameters.AddWithValue("@ge", (object?)meta.GatewayError ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@dest", (object?)destination ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@isreq", isRequestMeta ? 1 : 0);
            updateCmd.Parameters.AddWithValue("@mid", metaIds[i]);
            updateCmd.Parameters.AddWithValue("@reqmid", isRequestMeta ? metaIds[i] : DBNull.Value);
            updateCmd.Parameters.AddWithValue(
                "@respmid",
                isRequestMeta ? DBNull.Value : metaIds[i]
            );
            updateCmd.Parameters.AddWithValue("@search", search);
            updateCmd.Parameters.AddWithValue("@st", meta.Timestamp ?? "");
            updateCmd.Parameters.AddWithValue("@start", (object?)meta.StartedAt ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@cv", (object?)meta.ConfigVersion ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@iid", (object?)meta.InstanceId ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@chain", (object?)meta.PluginChain ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@tid", meta.TraceId);
            var affected = await updateCmd.ExecuteNonQueryAsync(ct);
            if (affected > 0)
                continue;

            insertCmd.Parameters.Clear();
            insertCmd.Parameters.AddWithValue("@st", meta.Timestamp ?? "");
            insertCmd.Parameters.AddWithValue("@tid", meta.TraceId);
            insertCmd.Parameters.AddWithValue("@m", (object?)meta.Method ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@p", (object?)meta.UpstreamPath ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@r", (object?)meta.RouteId ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@c", (object?)meta.ClusterId ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue(
                "@sc",
                isRequestMeta ? DBNull.Value : meta.StatusCode
            );
            insertCmd.Parameters.AddWithValue("@el", meta.ElapsedMs);
            insertCmd.Parameters.AddWithValue("@ge", (object?)meta.GatewayError ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@dest", (object?)destination ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@reqmid", isRequestMeta ? metaIds[i] : DBNull.Value);
            insertCmd.Parameters.AddWithValue(
                "@respmid",
                isRequestMeta ? DBNull.Value : metaIds[i]
            );
            insertCmd.Parameters.AddWithValue("@search", search);
            insertCmd.Parameters.AddWithValue("@start", (object?)meta.StartedAt ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@cv", (object?)meta.ConfigVersion ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@iid", (object?)meta.InstanceId ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@chain", (object?)meta.PluginChain ?? DBNull.Value);
            await insertCmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchAsync(
        ProxyLogRequestQuery query,
        CancellationToken ct
    )
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var (startTime, endTime) = ResolveWindow(query);

        var where = new StringBuilder("1=1");
        var parameters = new List<(string Name, object Value)>();
        if (startTime.HasValue)
        {
            where.Append(" AND r.StartedAt >= @start");
            parameters.Add(("@start", startTime.Value.ToString("O")));
        }
        if (endTime.HasValue)
        {
            where.Append(" AND r.StartedAt <= @end");
            parameters.Add(("@end", endTime.Value.ToString("O")));
        }
        if (!string.IsNullOrWhiteSpace(query.RouteId))
        {
            where.Append(" AND r.RouteId = @route");
            parameters.Add(("@route", query.RouteId.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(query.ClusterId))
        {
            where.Append(" AND r.ClusterId = @cluster");
            parameters.Add(("@cluster", query.ClusterId.Trim()));
        }
        if (query.StatusCode.HasValue)
        {
            where.Append(" AND r.StatusCode = @status");
            parameters.Add(("@status", query.StatusCode.Value));
        }
        var errorType = ProxyLogErrorClassifier.NormalizeFilter(query.ErrorType);
        if (errorType != null)
        {
            switch (errorType)
            {
                case ProxyLogErrorClassifier.Gateway:
                    where.Append(
                        " AND ((r.GatewayError IS NOT NULL AND r.GatewayError <> '') OR r.StatusCode IN (502, 504))"
                    );
                    break;
                case ProxyLogErrorClassifier.Downstream:
                    where.Append(
                        " AND ((r.GatewayError IS NULL OR r.GatewayError = '') AND r.StatusCode >= 400 AND r.StatusCode NOT IN (502, 504))"
                    );
                    break;
                case ProxyLogErrorClassifier.Error:
                    where.Append(
                        " AND (r.StatusCode >= 400 OR (r.GatewayError IS NOT NULL AND r.GatewayError <> ''))"
                    );
                    break;
            }
        }
        if (!string.IsNullOrWhiteSpace(query.Level))
        {
            switch (query.Level.Trim())
            {
                case "Error":
                case "Critical":
                    where.Append(" AND r.StatusCode >= 500");
                    break;
                case "Warning":
                    where.Append(" AND r.StatusCode >= 400 AND r.StatusCode < 500");
                    break;
                case "Information":
                    where.Append(" AND r.StatusCode < 400");
                    break;
                // Debug: no narrowing (kept for compatibility)
            }
        }
        if (!string.IsNullOrWhiteSpace(query.UpstreamPath))
        {
            where.Append(" AND (r.Path = @path OR r.Path LIKE @pathq)");
            parameters.Add(("@path", query.UpstreamPath.Trim()));
            parameters.Add(("@pathq", query.UpstreamPath.Trim() + "?%"));
        }
        if (!string.IsNullOrWhiteSpace(query.TraceId))
        {
            where.Append(" AND r.TraceId = @trace");
            parameters.Add(("@trace", query.TraceId.Trim()));
        }

        var keyword = query.Keyword?.Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            if (keyword.Length >= 3)
            {
                // Quoted phrase: trigram tokenizer performs substring matching, including CJK.
                var ftsQuery = "\"" + keyword.Replace("\"", "\"\"") + "\"";
                where.Append(
                    " AND r.Id IN (SELECT rowid FROM proxy_logs_requests_fts WHERE proxy_logs_requests_fts MATCH @kwfts)"
                );
                parameters.Add(("@kwfts", ftsQuery));
            }
            else
            {
                var escaped = keyword.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                where.Append(" AND r.SearchText LIKE @kwlike ESCAPE '\\'");
                parameters.Add(("@kwlike", $"%{escaped}%"));
            }
        }

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var total = await GetCachedCountAsync(conn, query, where.ToString(), parameters, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT r.Id, r.StartedAt, r.TraceId, r.Method, r.Path, r.RouteId, r.ClusterId,
                   r.StatusCode, r.ElapsedMs, r.GatewayError, r.Destination,
                   r.RequestMetaId, r.ResponseMetaId, r.SearchText,
                   r.ConfigVersion, r.InstanceId, r.PluginChain
            FROM proxy_logs_requests r
            WHERE {where}
            ORDER BY r.StartedAt DESC, r.Id DESC
            LIMIT @lim OFFSET @off
            """;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.Parameters.AddWithValue("@lim", pageSize);
        cmd.Parameters.AddWithValue("@off", (page - 1) * pageSize);

        var items = new List<ProxyLogRequestEntity>(pageSize);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                items.Add(Map(reader));
        }
        return (items, total);
    }

    private async Task<int> GetCachedCountAsync(
        SqliteConnection conn,
        ProxyLogRequestQuery query,
        string where,
        List<(string Name, object Value)> parameters,
        CancellationToken ct
    )
    {
        // Cache key follows the caller-supplied filter shape (not the computed datetime),
        // so a default "now - 24h" window still hits the cache within the TTL.
        var key = string.Join(
            "|",
            query.RouteId?.Trim(),
            query.ClusterId?.Trim(),
            query.StatusCode?.ToString(),
            query.Level?.Trim(),
            query.StartTime?.Ticks.ToString(),
            query.EndTime?.Ticks.ToString(),
            query.Keyword?.Trim(),
            query.UpstreamPath?.Trim(),
            query.TraceId?.Trim(),
            ProxyLogErrorClassifier.NormalizeFilter(query.ErrorType),
            query.DefaultWindowHours
        );
        var nowTicks = DateTime.UtcNow.Ticks;
        if (
            !query.BypassCountCache
            && _countCache.TryGetValue(key, out var cached)
            && cached.ExpiresAtTicks > nowTicks
        )
            return cached.Count;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM proxy_logs_requests r WHERE {where}";
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        var total = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

        if (_countCache.Count >= MaxCountCacheEntries)
        {
            foreach (var pair in _countCache)
            {
                if (pair.Value.ExpiresAtTicks <= nowTicks)
                    _countCache.TryRemove(pair.Key, out _);
            }
            if (_countCache.Count >= MaxCountCacheEntries)
                _countCache.Clear();
        }
        _countCache[key] = (total, nowTicks + TimeSpan.FromSeconds(CountCacheTtlSeconds).Ticks);
        return total;
    }

    public async Task<ProxyLogFilterOptions> GetFilterOptionsAsync(CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        return new ProxyLogFilterOptions
        {
            ClusterIds = await ReadDistinctStringsAsync(
                conn,
                "SELECT DISTINCT ClusterId FROM proxy_logs_requests WHERE ClusterId IS NOT NULL AND ClusterId <> '' ORDER BY ClusterId COLLATE NOCASE",
                ct
            ),
            RouteIds = await ReadDistinctStringsAsync(
                conn,
                "SELECT DISTINCT RouteId FROM proxy_logs_requests WHERE RouteId IS NOT NULL AND RouteId <> '' ORDER BY RouteId COLLATE NOCASE",
                ct
            ),
            StatusCodes = await ReadDistinctIntsAsync(
                conn,
                "SELECT DISTINCT StatusCode FROM proxy_logs_requests WHERE StatusCode IS NOT NULL ORDER BY StatusCode",
                ct
            ),
        };
    }

    public async Task CleanupAsync(SqliteConnection conn, int retentionDays, CancellationToken ct)
    {
        var cutoff = DateTime.Now.AddDays(-Math.Max(1, retentionDays)).ToString("O");
        while (true)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 30;
            cmd.CommandText =
                "DELETE FROM proxy_logs_requests WHERE Id IN ("
                + "SELECT Id FROM proxy_logs_requests WHERE StartedAt < @cutoff LIMIT 1000)";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            var deleted = await cmd.ExecuteNonQueryAsync(ct);
            if (deleted < 1000)
                break;
        }
    }

    private static (DateTime? Start, DateTime? End) ResolveWindow(ProxyLogRequestQuery query)
    {
        var hours = Math.Max(1, query.DefaultWindowHours);
        if (query.StartTime.HasValue)
            return (query.StartTime, query.EndTime);
        if (query.EndTime.HasValue)
            return (query.EndTime.Value.AddHours(-hours), query.EndTime);
        return (DateTime.Now.AddHours(-hours), null);
    }

    private static async Task<List<string>> ReadDistinctStringsAsync(
        SqliteConnection conn,
        string sql,
        CancellationToken ct
    )
    {
        var list = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0))
                list.Add(reader.GetString(0));
        }
        return list;
    }

    private static async Task<List<int>> ReadDistinctIntsAsync(
        SqliteConnection conn,
        string sql,
        CancellationToken ct
    )
    {
        var list = new List<int>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0))
                list.Add(reader.GetInt32(0));
        }
        return list;
    }

    private static ProxyLogRequestEntity Map(SqliteDataReader r) =>
        new()
        {
            Id = r.GetInt64(0),
            StartedAt = r.IsDBNull(1) ? string.Empty : r.GetString(1),
            TraceId = r.IsDBNull(2) ? string.Empty : r.GetString(2),
            Method = r.IsDBNull(3) ? null : r.GetString(3),
            Path = r.IsDBNull(4) ? null : r.GetString(4),
            RouteId = r.IsDBNull(5) ? null : r.GetString(5),
            ClusterId = r.IsDBNull(6) ? null : r.GetString(6),
            StatusCode = r.IsDBNull(7) ? null : r.GetInt32(7),
            ElapsedMs = r.IsDBNull(8) ? null : r.GetDouble(8),
            GatewayError = r.IsDBNull(9) ? null : r.GetString(9),
            Destination = r.IsDBNull(10) ? null : r.GetString(10),
            RequestMetaId = r.IsDBNull(11) ? null : r.GetInt64(11),
            ResponseMetaId = r.IsDBNull(12) ? null : r.GetInt64(12),
            SearchText = r.IsDBNull(13) ? null : r.GetString(13),
            ConfigVersion = r.IsDBNull(14) ? null : r.GetInt64(14),
            InstanceId = r.IsDBNull(15) ? null : r.GetString(15),
            PluginChain = r.IsDBNull(16) ? null : r.GetString(16),
        };

    public static string BuildSearchText(
        string? method,
        string? path,
        string? routeId,
        string? clusterId,
        string? traceId,
        int? statusCode,
        string? gatewayError,
        string? destination
    )
    {
        var sb = new StringBuilder(160);
        void Append(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(value);
        }
        Append(method);
        Append(path);
        Append(routeId);
        Append(clusterId);
        Append(traceId);
        if (statusCode.HasValue)
            Append(statusCode.Value.ToString());
        Append(gatewayError);
        Append(destination);
        return sb.ToString();
    }
}
