using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Troubleshooting archive scenes. Independent from proxy log retention: the row keeps the
/// filter JSON and a server-computed snapshot (counts + representative trace ids) so a
/// scene can be reviewed even after the raw logs have been cleaned up.
/// </summary>
internal sealed class Migration021_DiagnosticArchives : ISchemaMigration
{
    public int Version => 21;
    public string Id => "021_diagnostic_archives";
    public string Description => "Troubleshooting archive scenes with filter and snapshot";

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
            CREATE TABLE IF NOT EXISTS diagnostic_archives (
                Id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                Title              TEXT NOT NULL,
                Severity           TEXT NOT NULL DEFAULT 'medium',
                Status             TEXT NOT NULL DEFAULT 'open',
                RootCause          TEXT,
                Notes              TEXT,
                ClusterId          TEXT,
                RouteId            TEXT,
                Method             TEXT,
                Path               TEXT,
                FilterJson         TEXT NOT NULL DEFAULT '{}',
                SummaryJson        TEXT NOT NULL DEFAULT '{}',
                RecheckSummaryJson TEXT,
                RecheckedAt        TEXT,
                CreatedBy          TEXT NOT NULL DEFAULT '',
                CreatedAt          TEXT NOT NULL,
                UpdatedAt          TEXT NOT NULL
            );
            """,
            ct
        );
        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE INDEX IF NOT EXISTS ix_diagnostic_archives_created
                ON diagnostic_archives(CreatedAt DESC);
            CREATE INDEX IF NOT EXISTS ix_diagnostic_archives_status
                ON diagnostic_archives(Status, CreatedAt DESC);
            """,
            ct
        );
    }
}
