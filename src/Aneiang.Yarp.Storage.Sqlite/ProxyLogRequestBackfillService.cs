using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Copies legacy proxy_logs_meta rows into the new proxy_logs_requests summary table in
/// bounded chunks. Runs in the background after startup so a large history never delays
/// the host; progress is persisted per chunk and the job resumes after a restart.
/// </summary>
internal sealed class ProxyLogRequestBackfillService : BackgroundService
{
    private const int ChunkSize = 500;

    private readonly SqliteConnectionFactory _connections;
    private readonly ILogger<ProxyLogRequestBackfillService> _logger;

    public ProxyLogRequestBackfillService(
        SqliteConnectionFactory connections,
        ILogger<ProxyLogRequestBackfillService> logger
    )
    {
        _connections = connections;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield immediately: start-up must not wait on the backfill.
        await Task.Yield();
        try
        {
            await BackfillAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down; progress after the last committed chunk is kept.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Proxy log request-table backfill failed; will retry on next start"
            );
        }
    }

    internal async Task BackfillAsync(CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var (lastId, completed) = await ReadProgressAsync(conn, ct);
        if (completed)
            return;

        var total = 0;
        while (!ct.IsCancellationRequested)
        {
            var rows = await ReadMetaChunkAsync(conn, lastId, ct);
            if (rows.Count == 0)
            {
                await SaveProgressAsync(conn, lastId, completed: true, ct);
                break;
            }

            await using (var tx = conn.BeginTransaction())
            {
                var ids = new long[rows.Count];
                for (var i = 0; i < rows.Count; i++)
                    ids[i] = rows[i].Id;

                await SqliteProxyLogRequestStore.SyncFromMetaChunkAsync(
                    conn,
                    tx,
                    rows,
                    0,
                    rows.Count,
                    ids,
                    ct
                );

                lastId = ids[^1];
                var done = rows.Count < ChunkSize;
                await using (var progressCmd = conn.CreateCommand())
                {
                    progressCmd.Transaction = tx;
                    progressCmd.CommandText = """
                        INSERT INTO proxy_logs_request_backfill (Id, LastMetaId, Completed, UpdatedAt)
                        VALUES (1, @last, @done, @at)
                        ON CONFLICT(Id) DO UPDATE SET
                            LastMetaId = excluded.LastMetaId,
                            Completed = excluded.Completed,
                            UpdatedAt = excluded.UpdatedAt
                        """;
                    progressCmd.Parameters.AddWithValue("@last", lastId);
                    progressCmd.Parameters.AddWithValue("@done", done ? 1 : 0);
                    progressCmd.Parameters.AddWithValue("@at", DateTime.Now.ToString("O"));
                    await progressCmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);

                total += rows.Count;
                if (done)
                    break;
            }

            // Give the host a breather between chunks.
            await Task.Yield();
        }

        if (total > 0)
            _logger.LogInformation(
                "Backfilled {Count} proxy log meta rows into proxy_logs_requests (last meta id {LastId})",
                total,
                lastId
            );
    }

    private static async Task<(long LastId, bool Completed)> ReadProgressAsync(
        SqliteConnection conn,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText =
            "SELECT LastMetaId, Completed FROM proxy_logs_request_backfill WHERE Id = 1";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
            return (reader.GetInt64(0), reader.GetInt32(1) != 0);
        return (0, false);
    }

    private static async Task SaveProgressAsync(
        SqliteConnection conn,
        long lastId,
        bool completed,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = """
            INSERT INTO proxy_logs_request_backfill (Id, LastMetaId, Completed, UpdatedAt)
            VALUES (1, @last, @done, @at)
            ON CONFLICT(Id) DO UPDATE SET
                LastMetaId = excluded.LastMetaId,
                Completed = excluded.Completed,
                UpdatedAt = excluded.UpdatedAt
            """;
        cmd.Parameters.AddWithValue("@last", lastId);
        cmd.Parameters.AddWithValue("@done", completed ? 1 : 0);
        cmd.Parameters.AddWithValue("@at", DateTime.Now.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<ProxyLogMetaEntity>> ReadMetaChunkAsync(
        SqliteConnection conn,
        long afterId,
        CancellationToken ct
    )
    {
        var list = new List<ProxyLogMetaEntity>(ChunkSize);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText =
            "SELECT * FROM proxy_logs_meta WHERE Id > @last ORDER BY Id LIMIT " + ChunkSize;
        cmd.Parameters.AddWithValue("@last", afterId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
            columns.Add(reader.GetName(i));

        while (await reader.ReadAsync(ct))
            list.Add(MapMeta(reader, columns));
        return list;
    }

    private static ProxyLogMetaEntity MapMeta(SqliteDataReader r, HashSet<string> columns)
    {
        string? Str(string name)
        {
            if (!columns.Contains(name))
                return null;
            var ordinal = r.GetOrdinal(name);
            return r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
        }

        int Int(string name)
        {
            if (!columns.Contains(name))
                return 0;
            var ordinal = r.GetOrdinal(name);
            return r.IsDBNull(ordinal) ? 0 : Convert.ToInt32(r.GetValue(ordinal));
        }

        double Dbl(string name)
        {
            if (!columns.Contains(name))
                return 0;
            var ordinal = r.GetOrdinal(name);
            return r.IsDBNull(ordinal) ? 0 : Convert.ToDouble(r.GetValue(ordinal));
        }

        return new ProxyLogMetaEntity
        {
            Id = r.GetInt64(r.GetOrdinal("Id")),
            Timestamp = Str("Timestamp") ?? string.Empty,
            EventType = Str("EventType") ?? string.Empty,
            Level = Str("Level") ?? string.Empty,
            RouteId = Str("RouteId"),
            ClusterId = Str("ClusterId"),
            Method = Str("Method"),
            UpstreamPath = Str("UpstreamPath"),
            StatusCode = Int("StatusCode"),
            ElapsedMs = Dbl("ElapsedMs"),
            TraceId = Str("TraceId"),
            HasRequestBody = Int("HasRequestBody"),
            HasResponseBody = Int("HasResponseBody"),
            DownstreamUrl = Str("DownstreamUrl"),
            GatewayError = Str("GatewayError"),
            Destination = Str("Destination"),
        };
    }
}
