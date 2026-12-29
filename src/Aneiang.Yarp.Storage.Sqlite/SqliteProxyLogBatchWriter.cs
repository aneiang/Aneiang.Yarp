using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Handles batch writes to proxy_logs_meta and proxy_logs_body tables.
/// Schema-adaptive: discovers actual table columns at init and builds SQL dynamically.
/// </summary>
internal sealed class SqliteProxyLogBatchWriter
{
    private readonly SqliteConnectionFactory _connections;
    private readonly ILogger _logger;
    private readonly SqliteProxyLogAggregationWriter _aggregationWriter = new();
    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private HashSet<string> _metaColumns = new(StringComparer.OrdinalIgnoreCase);
    private string _insertMetaColumns = null!;

    private static readonly (
        string Param,
        string SqlName,
        Func<ProxyLogMetaEntity, bool> HasValue
    )[] AllMetaColumns =
    [
        ("@ts", "Timestamp", _ => true),
        ("@et", "EventType", _ => true),
        ("@lv", "Level", _ => true),
        ("@ri", "RouteId", m => m.RouteId != null),
        ("@ci", "ClusterId", m => m.ClusterId != null),
        ("@mt", "Method", m => m.Method != null),
        ("@up", "UpstreamPath", m => m.UpstreamPath != null),
        ("@sc", "StatusCode", _ => true),
        ("@em", "ElapsedMs", _ => true),
        ("@ti", "TraceId", m => m.TraceId != null),
        ("@hrb", "HasRequestBody", _ => true),
        ("@hsb", "HasResponseBody", _ => true),
        ("@du", "DownstreamUrl", m => m.DownstreamUrl != null),
        ("@ge", "GatewayError", m => m.GatewayError != null),
        ("@dst", "Destination", m => m.Destination != null),
    ];

    public SqliteProxyLogBatchWriter(SqliteConnectionFactory connections, ILogger logger)
    {
        _connections = connections;
        _logger = logger;
    }

    public async ValueTask EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
            return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized)
                return;
            await SqliteRepositoryInitializer.EnsureTableExistsAsync(
                _connections,
                "proxy_logs_meta",
                ct
            );
            await DiscoverMetaColumnsAsync(ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public HashSet<string> MetaColumns => _metaColumns;

    // SQLite's conservative SQLITE_MAX_VARIABLE_NUMBER is 999. The meta row has at most 15
    // parameters, so 60 rows stays safely below the limit even with body columns added.
    private const int MaxRowsPerStatement = 60;

    public async Task WriteBatchAsync(
        IReadOnlyList<ProxyLogMetaEntity> metaEntries,
        IReadOnlyList<ProxyLogBodyEntity?> bodyEntries,
        CancellationToken ct
    )
    {
        if (metaEntries.Count != bodyEntries.Count)
            throw new ArgumentException("Meta and body entry counts must match.");
        if (metaEntries.Count == 0)
            return;

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = conn.BeginTransaction();
        try
        {
            // One multi-row INSERT for meta with RETURNING Id (SQLite guarantees insertion
            // order), then one multi-row INSERT for the matching body rows. This replaces
            // the previous 2 round trips per entry with 2 per sub-batch.
            for (var offset = 0; offset < metaEntries.Count; offset += MaxRowsPerStatement)
            {
                var count = Math.Min(MaxRowsPerStatement, metaEntries.Count - offset);
                var metaIds = await WriteMetaChunkAsync(conn, tx, metaEntries, offset, count, ct);
                // Keep the request-summary row in step inside the same transaction: the
                // in-flight row inserted at request start is completed here by TraceId,
                // or inserted when no start row exists.
                await SqliteProxyLogRequestStore.SyncFromMetaChunkAsync(
                    conn,
                    tx,
                    metaEntries,
                    offset,
                    count,
                    metaIds,
                    ct
                );
                await WriteBodyChunkAsync(conn, tx, bodyEntries, offset, count, metaIds, ct);
            }

            // Same transaction: an aggregate can never outlive or miss the log rows it summarizes.
            await _aggregationWriter.WriteAsync(conn, tx, metaEntries, ct);

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<long[]> WriteMetaChunkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<ProxyLogMetaEntity> entries,
        int offset,
        int count,
        CancellationToken ct
    )
    {
        var columns = _insertMetaColumns.Split(", ", StringSplitOptions.RemoveEmptyEntries);
        var valueGroups = new List<string>(count);
        var parameters = new List<object?>(count * columns.Length);

        for (var i = 0; i < count; i++)
        {
            var placeholders = new string[columns.Length];
            for (var c = 0; c < columns.Length; c++)
            {
                placeholders[c] = "@r" + i + "_" + c;
                parameters.Add(GetMetaValue(entries[offset + i], columns[c]));
            }
            valueGroups.Add("(" + string.Join(", ", placeholders) + ")");
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 30;
        cmd.CommandText =
            $"INSERT INTO proxy_logs_meta ({_insertMetaColumns}) VALUES "
            + string.Join(", ", valueGroups)
            + " RETURNING Id";
        for (var p = 0; p < parameters.Count; p++)
            cmd.Parameters.AddWithValue(
                "@r" + (p / columns.Length) + "_" + (p % columns.Length),
                parameters[p] ?? DBNull.Value
            );

        var ids = new long[count];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        for (var i = 0; i < count && await reader.ReadAsync(ct); i++)
            ids[i] = reader.GetInt64(0);
        return ids;
    }

    private async Task WriteBodyChunkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<ProxyLogBodyEntity?> entries,
        int offset,
        int count,
        long[] metaIds,
        CancellationToken ct
    )
    {
        // Collect only rows that actually have body content.
        var rows = new List<(long MetaId, ProxyLogBodyEntity Body)>(count);
        for (var i = 0; i < count; i++)
        {
            var body = entries[offset + i];
            if (body == null)
                continue;
            body.MetaId = metaIds[i];
            rows.Add((metaIds[i], body));
        }
        if (rows.Count == 0)
            return;

        var valueGroups = new List<string>(rows.Count);
        var parameters = new List<object?>(rows.Count * 8);
        for (var i = 0; i < rows.Count; i++)
        {
            valueGroups.Add($"(@m{i}, @msg{i}, @rb{i}, @rsb{i}, @rh{i}, @rsh{i}, @db{i}, @exc{i})");
            var b = rows[i].Body;
            parameters.Add(rows[i].MetaId);
            parameters.Add(b.Message);
            parameters.Add(b.RequestBody);
            parameters.Add(b.ResponseBody);
            parameters.Add(b.RequestHeaders);
            parameters.Add(b.ResponseHeaders);
            parameters.Add(b.DownstreamBody);
            parameters.Add(b.Exception);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 30;
        cmd.CommandText =
            "INSERT INTO proxy_logs_body (MetaId, Message, RequestBody, ResponseBody, RequestHeaders, ResponseHeaders, DownstreamBody, Exception) VALUES "
            + string.Join(", ", valueGroups);
        for (var p = 0; p < parameters.Count; p++)
            cmd.Parameters.AddWithValue(
                "@" + BodyParamName(p % 8) + (p / 8),
                parameters[p] ?? DBNull.Value
            );

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string BodyParamName(int index) =>
        index switch
        {
            0 => "m",
            1 => "msg",
            2 => "rb",
            3 => "rsb",
            4 => "rh",
            5 => "rsh",
            6 => "db",
            _ => "exc",
        };

    private static object? GetMetaValue(ProxyLogMetaEntity meta, string column) =>
        column switch
        {
            "Timestamp" => meta.Timestamp ?? "",
            "EventType" => meta.EventType ?? "",
            "Level" => meta.Level ?? "",
            "RouteId" => meta.RouteId,
            "ClusterId" => meta.ClusterId,
            "Method" => meta.Method,
            "UpstreamPath" => meta.UpstreamPath,
            "StatusCode" => meta.StatusCode,
            "ElapsedMs" => meta.ElapsedMs,
            "TraceId" => meta.TraceId,
            "HasRequestBody" => meta.HasRequestBody,
            "HasResponseBody" => meta.HasResponseBody,
            "DownstreamUrl" => meta.DownstreamUrl,
            "GatewayError" => meta.GatewayError,
            "Destination" => meta.Destination,
            _ => null,
        };

    private async Task DiscoverMetaColumnsAsync(CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = "SELECT name FROM pragma_table_info('proxy_logs_meta')";
        await using var reader = await pragmaCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(0));

        _metaColumns = columns;

        var insertColumns = new List<string>();
        foreach (var (param, sqlName, _) in AllMetaColumns)
        {
            if (columns.Contains(sqlName))
            {
                insertColumns.Add(sqlName);
            }
        }

        _insertMetaColumns = string.Join(", ", insertColumns);

        var missing = AllMetaColumns
            .Where(c => !columns.Contains(c.SqlName))
            .Select(c => c.SqlName)
            .ToList();
        if (missing.Count > 0)
            _logger.LogWarning(
                "proxy_logs_meta is missing columns: {Missing}",
                string.Join(", ", missing)
            );
    }
}
