using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>SQLite implementation of <see cref="IDiagnosticArchiveRepository"/>.</summary>
public sealed class SqliteDiagnosticArchiveRepository : IDiagnosticArchiveRepository
{
    private readonly SqliteConnectionFactory _connections;

    public SqliteDiagnosticArchiveRepository(SqliteConnectionFactory connections)
    {
        _connections = connections;
    }

    public async Task<List<DiagnosticArchiveEntity>> ListAsync(
        string? keyword,
        string? status,
        int limit,
        CancellationToken ct = default
    )
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var where = "1=1";
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where +=
                " AND (Title LIKE @kw OR IFNULL(RootCause,'') LIKE @kw OR IFNULL(Notes,'') LIKE @kw"
                + " OR IFNULL(ClusterId,'') LIKE @kw OR IFNULL(Path,'') LIKE @kw)";
            cmd.Parameters.AddWithValue("@kw", $"%{keyword.Trim()}%");
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            where += " AND Status = @status";
            cmd.Parameters.AddWithValue("@status", status.Trim());
        }
        cmd.CommandText = $"""
            SELECT {Columns}
            FROM diagnostic_archives
            WHERE {where}
            ORDER BY CreatedAt DESC, Id DESC
            LIMIT @lim
            """;
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 500));

        var list = new List<DiagnosticArchiveEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async Task<DiagnosticArchiveEntity?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM diagnostic_archives WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<long> SaveAsync(
        DiagnosticArchiveEntity archive,
        CancellationToken ct = default
    )
    {
        var now = DateTime.Now.ToString("O");
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        if (archive.Id <= 0)
        {
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO diagnostic_archives
                    (Title, Severity, Status, RootCause, Notes, ClusterId, RouteId, Method, Path,
                     FilterJson, SummaryJson, RecheckSummaryJson, RecheckedAt, CreatedBy,
                     CreatedAt, UpdatedAt)
                VALUES
                    (@title, @sev, @status, @cause, @notes, @cluster, @route, @method, @path,
                     @filter, @summary, @recheck, @recheckedAt, @by, @created, @updated);
                SELECT last_insert_rowid();
                """;
            Bind(insert, archive, now, isInsert: true);
            var id = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));
            archive.Id = id;
            return id;
        }

        await using var update = conn.CreateCommand();
        update.CommandText = """
            UPDATE diagnostic_archives SET
                Title = @title,
                Severity = @sev,
                Status = @status,
                RootCause = @cause,
                Notes = @notes,
                ClusterId = @cluster,
                RouteId = @route,
                Method = @method,
                Path = @path,
                FilterJson = @filter,
                SummaryJson = @summary,
                RecheckSummaryJson = @recheck,
                RecheckedAt = @recheckedAt,
                UpdatedAt = @updated
            WHERE Id = @id
            """;
        Bind(update, archive, now, isInsert: false);
        await update.ExecuteNonQueryAsync(ct);
        return archive.Id;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM diagnostic_archives WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static void Bind(
        SqliteCommand cmd,
        DiagnosticArchiveEntity a,
        string now,
        bool isInsert
    )
    {
        if (!isInsert)
            cmd.Parameters.AddWithValue("@id", a.Id);
        string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        cmd.Parameters.AddWithValue("@title", Clean(a.Title) ?? "Untitled archive");
        cmd.Parameters.AddWithValue("@sev", Clean(a.Severity) ?? "medium");
        cmd.Parameters.AddWithValue("@status", Clean(a.Status) ?? "open");
        cmd.Parameters.AddWithValue("@cause", (object?)Clean(a.RootCause) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@notes", (object?)Clean(a.Notes) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cluster", (object?)Clean(a.ClusterId) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@route", (object?)Clean(a.RouteId) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@method", (object?)Clean(a.Method) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@path", (object?)Clean(a.Path) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@filter", a.FilterJson ?? "{}");
        cmd.Parameters.AddWithValue("@summary", a.SummaryJson ?? "{}");
        cmd.Parameters.AddWithValue(
            "@recheck",
            (object?)a.RecheckSummaryJson ?? DBNull.Value
        );
        cmd.Parameters.AddWithValue(
            "@recheckedAt",
            a.RecheckedAt.HasValue
                ? a.RecheckedAt.Value.ToString("O")
                : DBNull.Value
        );
        cmd.Parameters.AddWithValue("@by", a.CreatedBy ?? string.Empty);
        cmd.Parameters.AddWithValue("@created", a.CreatedAt == default ? now : a.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@updated", now);
    }

    private const string Columns =
        "Id, Title, Severity, Status, RootCause, Notes, ClusterId, RouteId, Method, Path, "
        + "FilterJson, SummaryJson, RecheckSummaryJson, RecheckedAt, CreatedBy, CreatedAt, UpdatedAt";

    private static DiagnosticArchiveEntity Map(SqliteDataReader r) =>
        new()
        {
            Id = r.GetInt64(0),
            Title = r.IsDBNull(1) ? string.Empty : r.GetString(1),
            Severity = r.IsDBNull(2) ? "medium" : r.GetString(2),
            Status = r.IsDBNull(3) ? "open" : r.GetString(3),
            RootCause = r.IsDBNull(4) ? null : r.GetString(4),
            Notes = r.IsDBNull(5) ? null : r.GetString(5),
            ClusterId = r.IsDBNull(6) ? null : r.GetString(6),
            RouteId = r.IsDBNull(7) ? null : r.GetString(7),
            Method = r.IsDBNull(8) ? null : r.GetString(8),
            Path = r.IsDBNull(9) ? null : r.GetString(9),
            FilterJson = r.IsDBNull(10) ? "{}" : r.GetString(10),
            SummaryJson = r.IsDBNull(11) ? "{}" : r.GetString(11),
            RecheckSummaryJson = r.IsDBNull(12) ? null : r.GetString(12),
            RecheckedAt = r.IsDBNull(13) ? null : DateTime.Parse(r.GetString(13)),
            CreatedBy = r.IsDBNull(14) ? string.Empty : r.GetString(14),
            CreatedAt = r.IsDBNull(15) ? default : DateTime.Parse(r.GetString(15)),
            UpdatedAt = r.IsDBNull(16) ? default : DateTime.Parse(r.GetString(16)),
        };
}
