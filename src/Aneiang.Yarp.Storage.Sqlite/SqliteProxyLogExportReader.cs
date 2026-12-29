using System.Runtime.CompilerServices;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Keyset-paginated streaming reader for log exports. Avoids OFFSET (which gets slower the
/// deeper an export goes) and never materializes the full result set in memory.
/// </summary>
internal sealed class SqliteProxyLogExportReader
{
    private const int BatchSize = 500;

    private readonly SqliteConnectionFactory _connections;
    private readonly SqliteProxyLogBatchWriter _writer;

    public SqliteProxyLogExportReader(
        SqliteConnectionFactory connections,
        SqliteProxyLogBatchWriter writer
    )
    {
        _connections = connections;
        _writer = writer;
    }

    // Read through the writer: its column set is discovered on first use, after this
    // reader has already been constructed by the repository.
    private bool HasColumn(string name) => _writer.MetaColumns.Contains(name);

    private SqliteProxyLogQueryHelper QueryHelper => new(_writer.MetaColumns);

    public async IAsyncEnumerable<ProxyLogExportEntry> StreamAsync(
        ProxyLogExportQuery query,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        var maxRows = Math.Clamp(query.MaxRows, 1, 100_000);
        var queryHelper = QueryHelper;
        var where = queryHelper.BuildWhereClause(
            query.RouteId,
            query.ClusterId,
            query.Level,
            query.StatusCodeMin,
            query.StatusCodeMax,
            query.StartTime,
            query.EndTime,
            query.Keyword,
            query.EventType,
            query.UpstreamPath,
            query.TraceId
        );

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var lastTimestamp = "9999-12-31T23:59:59.9999999";
        var lastId = long.MaxValue;
        var emitted = 0;

        while (emitted < maxRows)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.*,
                       b.Message AS ExportMessage,
                       b.RequestBody AS ExportRequestBody,
                       b.ResponseBody AS ExportResponseBody,
                       b.RequestHeaders AS ExportRequestHeaders,
                       b.ResponseHeaders AS ExportResponseHeaders,
                       b.DownstreamBody AS ExportDownstreamBody,
                       b.Exception AS ExportException
                FROM proxy_logs_meta m
                LEFT JOIN proxy_logs_body b ON b.MetaId = m.Id
                WHERE {where}
                  AND (m.Timestamp < @lastTs OR (m.Timestamp = @lastTs AND m.Id < @lastId))
                ORDER BY m.Timestamp DESC, m.Id DESC
                LIMIT @lim
                """;
            cmd.Parameters.AddWithValue("@lastTs", lastTimestamp);
            cmd.Parameters.AddWithValue("@lastId", lastId);
            cmd.Parameters.AddWithValue("@lim", Math.Min(BatchSize, maxRows - emitted));
            queryHelper.AddParams(
                cmd,
                query.RouteId,
                query.ClusterId,
                query.Level,
                query.StatusCodeMin,
                query.StatusCodeMax,
                query.StartTime,
                query.EndTime,
                query.Keyword,
                query.EventType,
                query.UpstreamPath,
                query.TraceId
            );

            var rows = new List<(ProxyLogMetaEntity Meta, ProxyLogBodyEntity? Body)>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    rows.Add((MapMeta(reader), query.IncludeBody ? MapBody(reader) : null));
                }
            }
            if (rows.Count == 0)
                break;

            foreach (var (meta, body) in rows)
            {
                yield return new ProxyLogExportEntry { Meta = meta, Body = body };
                emitted++;
                if (emitted >= maxRows)
                    break;
            }

            var last = rows[^1].Meta;
            lastTimestamp = last.Timestamp;
            lastId = last.Id;
            if (rows.Count < BatchSize)
                break;
        }
    }

    private ProxyLogMetaEntity MapMeta(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetInt64(reader.GetOrdinal("Id")),
            Timestamp = SafeReadString(reader, "Timestamp") ?? string.Empty,
            EventType = SafeReadString(reader, "EventType") ?? string.Empty,
            Level = SafeReadString(reader, "Level") ?? string.Empty,
            RouteId = SafeReadString(reader, "RouteId"),
            ClusterId = SafeReadString(reader, "ClusterId"),
            Method = SafeReadString(reader, "Method"),
            UpstreamPath = SafeReadString(reader, "UpstreamPath"),
            StatusCode = SafeReadInt32(reader, "StatusCode"),
            ElapsedMs = SafeReadDouble(reader, "ElapsedMs"),
            TraceId = SafeReadString(reader, "TraceId"),
            HasRequestBody = SafeReadInt32(reader, "HasRequestBody"),
            HasResponseBody = SafeReadInt32(reader, "HasResponseBody"),
            DownstreamUrl = SafeReadString(reader, "DownstreamUrl"),
        };

    private static ProxyLogBodyEntity MapBody(SqliteDataReader reader) =>
        new()
        {
            MetaId = reader.GetInt64(reader.GetOrdinal("Id")),
            Message = ReadString(reader, "ExportMessage"),
            RequestBody = ReadString(reader, "ExportRequestBody"),
            ResponseBody = ReadString(reader, "ExportResponseBody"),
            RequestHeaders = ReadString(reader, "ExportRequestHeaders"),
            ResponseHeaders = ReadString(reader, "ExportResponseHeaders"),
            DownstreamBody = ReadString(reader, "ExportDownstreamBody"),
            Exception = ReadString(reader, "ExportException"),
        };

    private string? SafeReadString(SqliteDataReader reader, string name) =>
        HasColumn(name) ? ReadString(reader, name) : null;

    private static string? ReadString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private int SafeReadInt32(SqliteDataReader reader, string name)
    {
        if (!HasColumn(name))
            return 0;
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? 0 : reader.GetInt32(ordinal);
    }

    private double SafeReadDouble(SqliteDataReader reader, string name)
    {
        if (!HasColumn(name))
            return 0;
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? 0 : reader.GetDouble(ordinal);
    }
}
