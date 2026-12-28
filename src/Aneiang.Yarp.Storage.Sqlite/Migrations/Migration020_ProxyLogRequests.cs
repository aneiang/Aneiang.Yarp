using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Request-summary log table: one row per proxied request (inserted in-flight, updated on
/// completion by TraceId), with composite time/status/route/cluster indexes, a partial
/// in-flight index, and an FTS5 trigram index over SearchText for substring/Chinese search.
/// </summary>
internal sealed class Migration020_ProxyLogRequests : ISchemaMigration
{
    public int Version => 20;
    public string Id => "020_proxy_log_requests";
    public string Description => "Request-summary log table with indexes and FTS5 trigram search";

    public async Task UpAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        CancellationToken ct
    )
    {
        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE TABLE IF NOT EXISTS proxy_logs_requests (
                Id             INTEGER PRIMARY KEY AUTOINCREMENT,
                StartedAt      TEXT NOT NULL,
                TraceId        TEXT NOT NULL,
                Method         TEXT,
                Path           TEXT,
                RouteId        TEXT,
                ClusterId      TEXT,
                StatusCode     INTEGER,
                ElapsedMs      REAL,
                GatewayError   TEXT,
                Destination    TEXT,
                RequestMetaId  INTEGER,
                ResponseMetaId INTEGER,
                SearchText     TEXT
            );
            """,
            ct
        );

        // Detail lookup still reads proxy_logs_meta; keep the gateway-side failure
        // classification there as well so the detail view can show why a forward failed.
        await AddColumnIfNotExistsAsync(
            conn,
            transaction,
            "proxy_logs_meta",
            "GatewayError",
            "TEXT",
            ct
        );
        await AddColumnIfNotExistsAsync(
            conn,
            transaction,
            "proxy_logs_meta",
            "Destination",
            "TEXT",
            ct
        );

        // Progress marker for the non-blocking startup backfill from proxy_logs_meta.
        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE TABLE IF NOT EXISTS proxy_logs_request_backfill (
                Id         INTEGER PRIMARY KEY CHECK (Id = 1),
                LastMetaId INTEGER NOT NULL DEFAULT 0,
                Completed  INTEGER NOT NULL DEFAULT 0,
                UpdatedAt  TEXT
            );
            """,
            ct
        );

        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE UNIQUE INDEX IF NOT EXISTS ux_proxy_logs_requests_trace
                ON proxy_logs_requests(TraceId);
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_started_id
                ON proxy_logs_requests(StartedAt DESC, Id DESC);
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_status_started
                ON proxy_logs_requests(StatusCode, StartedAt DESC);
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_route_started
                ON proxy_logs_requests(RouteId, StartedAt DESC);
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_cluster_started
                ON proxy_logs_requests(ClusterId, StartedAt DESC);
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_inflight
                ON proxy_logs_requests(StartedAt DESC)
                WHERE StatusCode IS NULL;
            """,
            ct
        );

        // FTS5 external-content table. Trigram tokenizer enables arbitrary substring and
        // Chinese path matching; queries shorter than 3 chars fall back to LIKE.
        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE VIRTUAL TABLE IF NOT EXISTS proxy_logs_requests_fts USING fts5(
                TraceId,
                SearchText,
                content='proxy_logs_requests',
                content_rowid='Id',
                tokenize='trigram'
            );
            """,
            ct
        );

        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE TRIGGER IF NOT EXISTS trg_proxy_logs_requests_ai
            AFTER INSERT ON proxy_logs_requests BEGIN
                INSERT INTO proxy_logs_requests_fts(rowid, TraceId, SearchText)
                VALUES (new.Id, new.TraceId, new.SearchText);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_proxy_logs_requests_ad
            AFTER DELETE ON proxy_logs_requests BEGIN
                INSERT INTO proxy_logs_requests_fts(proxy_logs_requests_fts, rowid, TraceId, SearchText)
                VALUES ('delete', old.Id, old.TraceId, old.SearchText);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_proxy_logs_requests_au
            AFTER UPDATE OF TraceId, SearchText ON proxy_logs_requests BEGIN
                INSERT INTO proxy_logs_requests_fts(proxy_logs_requests_fts, rowid, TraceId, SearchText)
                VALUES ('delete', old.Id, old.TraceId, old.SearchText);
                INSERT INTO proxy_logs_requests_fts(rowid, TraceId, SearchText)
                VALUES (new.Id, new.TraceId, new.SearchText);
            END;
            """,
            ct
        );

        // Rebuild keeps the FTS index consistent if the table already had rows before this
        // migration (e.g. partially created database).
        await ExecuteAsync(
            conn,
            transaction,
            "INSERT INTO proxy_logs_requests_fts(proxy_logs_requests_fts) VALUES('rebuild');",
            ct
        );
    }
}
