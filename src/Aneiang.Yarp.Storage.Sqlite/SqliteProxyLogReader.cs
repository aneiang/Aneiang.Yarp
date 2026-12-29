using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Handles paginated queries and detail retrieval from proxy_logs_meta and proxy_logs_body.
/// </summary>
internal sealed class SqliteProxyLogReader
{
    private readonly SqliteConnectionFactory _connections;
    private readonly SqliteProxyLogBatchWriter _writer; // for MetaColumns access

    public SqliteProxyLogReader(
        SqliteConnectionFactory connections,
        SqliteProxyLogBatchWriter writer
    )
    {
        _connections = connections;
        _writer = writer;
    }

    // MetaColumns is replaced when schema discovery runs on first use, so never capture
    // the set at construction time.
    private SqliteProxyLogQueryHelper QueryHelper => new(_writer.MetaColumns);

    private bool HasColumn(string name) => _writer.MetaColumns.Contains(name);

    public async Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(long metaId, CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM proxy_logs_body WHERE MetaId = @id";
        cmd.Parameters.AddWithValue("@id", metaId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapBody(reader) : null;
    }

    public async Task<ProxyLogMetaEntity?> GetMetaByIdAsync(long metaId, CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM proxy_logs_meta WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", metaId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapMeta(reader) : null;
    }

    public async Task<(List<ProxyLogMetaEntity> Items, int TotalCount)> SearchAsync(
        int page,
        int pageSize,
        string? routeId,
        string? clusterId,
        string? level,
        int? statusCodeMin,
        int? statusCodeMax,
        DateTime? startTime,
        DateTime? endTime,
        string? keyword,
        string? eventType,
        string? upstreamPath,
        string? traceId,
        CancellationToken ct
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var where = BuildWhereClause(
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
            traceId
        );

        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = $"SELECT COUNT(*) FROM proxy_logs_meta WHERE {where}";
        AddSearchParams(
            countCmd,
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
            traceId
        );
        var totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));

        var offset = (page - 1) * pageSize;
        await using var dataCmd = conn.CreateCommand();
        dataCmd.CommandText =
            $"SELECT * FROM proxy_logs_meta WHERE {where} ORDER BY Timestamp DESC LIMIT @lim OFFSET @off";
        dataCmd.Parameters.AddWithValue("@lim", pageSize);
        dataCmd.Parameters.AddWithValue("@off", offset);
        AddSearchParams(
            dataCmd,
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
            traceId
        );

        var items = new List<ProxyLogMetaEntity>(pageSize);
        await using (var reader = await dataCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                items.Add(MapMeta(reader));
        }

        return (items, totalCount);
    }

    // ---- Helpers ----

    private ProxyLogMetaEntity MapMeta(SqliteDataReader r) =>
        new()
        {
            Id = r.GetInt64(r.GetOrdinal("Id")),
            Timestamp = SafeReadString(r, "Timestamp") ?? string.Empty,
            EventType = SafeReadString(r, "EventType") ?? string.Empty,
            Level = SafeReadString(r, "Level") ?? string.Empty,
            RouteId = SafeReadString(r, "RouteId"),
            ClusterId = SafeReadString(r, "ClusterId"),
            Method = SafeReadString(r, "Method"),
            UpstreamPath = SafeReadString(r, "UpstreamPath"),
            StatusCode = SafeReadInt32(r, "StatusCode"),
            ElapsedMs = SafeReadDouble(r, "ElapsedMs"),
            TraceId = SafeReadString(r, "TraceId"),
            HasRequestBody = SafeReadInt32(r, "HasRequestBody"),
            HasResponseBody = SafeReadInt32(r, "HasResponseBody"),
            DownstreamUrl = SafeReadString(r, "DownstreamUrl"),
            GatewayError = SafeReadString(r, "GatewayError"),
            Destination = SafeReadString(r, "Destination"),
        };

    private static ProxyLogBodyEntity MapBody(SqliteDataReader r) =>
        new()
        {
            MetaId = r.GetInt64(r.GetOrdinal("MetaId")),
            Message = ReadString(r, "Message"),
            RequestBody = ReadString(r, "RequestBody"),
            ResponseBody = ReadString(r, "ResponseBody"),
            RequestHeaders = ReadString(r, "RequestHeaders"),
            ResponseHeaders = ReadString(r, "ResponseHeaders"),
            DownstreamBody = ReadString(r, "DownstreamBody"),
            Exception = ReadString(r, "Exception"),
        };

    private static string? ReadString(SqliteDataReader r, string name)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
    }

    private string? SafeReadString(SqliteDataReader r, string name) =>
        HasColumn(name) ? ReadString(r, name) : null;

    private int SafeReadInt32(SqliteDataReader r, string name)
    {
        if (!HasColumn(name))
            return 0;
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? 0 : r.GetInt32(ordinal);
    }

    private double SafeReadDouble(SqliteDataReader r, string name)
    {
        if (!HasColumn(name))
            return 0;
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? 0 : r.GetDouble(ordinal);
    }

    private string BuildWhereClause(
        string? routeId,
        string? clusterId,
        string? level,
        int? statusCodeMin,
        int? statusCodeMax,
        DateTime? startTime,
        DateTime? endTime,
        string? keyword,
        string? eventType,
        string? upstreamPath,
        string? traceId
    ) =>
        QueryHelper.BuildWhereClause(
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
            traceId
        );

    private void AddSearchParams(
        SqliteCommand command,
        string? routeId,
        string? clusterId,
        string? level,
        int? statusCodeMin,
        int? statusCodeMax,
        DateTime? startTime,
        DateTime? endTime,
        string? keyword,
        string? eventType,
        string? upstreamPath,
        string? traceId
    ) =>
        QueryHelper.AddParams(
            command,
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
            traceId
        );
}
