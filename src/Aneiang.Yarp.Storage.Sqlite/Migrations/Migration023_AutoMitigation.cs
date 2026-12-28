using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Auto-mitigation policies and their execution ledger. All state is local SQLite so the
/// loop works identically online and in disconnected deployments.
/// </summary>
internal sealed class Migration023_AutoMitigation : ISchemaMigration
{
    public int Version => 23;
    public string Id => "023_auto_mitigation";
    public string Description => "Auto-mitigation policies and execution history";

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
            CREATE TABLE IF NOT EXISTS auto_mitigation_policies (
                Id              TEXT PRIMARY KEY,
                Name            TEXT NOT NULL,
                Enabled         INTEGER NOT NULL DEFAULT 0,
                ScopeKind       TEXT NOT NULL DEFAULT 'Global',
                Scope           TEXT,
                ClusterId       TEXT,
                Trigger         TEXT NOT NULL DEFAULT 'GatewayErrorRate',
                Threshold       REAL NOT NULL DEFAULT 0.1,
                WindowSeconds   INTEGER NOT NULL DEFAULT 60,
                ForSeconds      INTEGER NOT NULL DEFAULT 60,
                MinSamples      INTEGER NOT NULL DEFAULT 20,
                Action          TEXT NOT NULL DEFAULT 'DrainDestination',
                ActionValue     TEXT,
                MaxStepPercent  INTEGER NOT NULL DEFAULT 50,
                CooldownSeconds INTEGER NOT NULL DEFAULT 300,
                DryRun          INTEGER NOT NULL DEFAULT 1,
                CreatedBy       TEXT NOT NULL DEFAULT '',
                CreatedAt       TEXT NOT NULL,
                LastExecutedAt  TEXT,
                LastAction      TEXT
            );
            """,
            ct
        );

        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE TABLE IF NOT EXISTS auto_mitigation_actions (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                PolicyId      TEXT NOT NULL,
                ScopeKind     TEXT NOT NULL,
                Scope         TEXT,
                Action        TEXT NOT NULL,
                Target        TEXT,
                Mode          TEXT NOT NULL DEFAULT 'dry-run',
                Success       INTEGER NOT NULL DEFAULT 1,
                Message       TEXT,
                MetricValue   REAL,
                BeforeVersion INTEGER,
                AfterVersion  INTEGER,
                DetailsJson   TEXT,
                ExecutedAt    TEXT NOT NULL
            );
            """,
            ct
        );

        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE INDEX IF NOT EXISTS ix_auto_mitigation_actions_policy
                ON auto_mitigation_actions(PolicyId, ExecutedAt DESC);
            CREATE INDEX IF NOT EXISTS ix_auto_mitigation_actions_time
                ON auto_mitigation_actions(ExecutedAt DESC);
            """,
            ct
        );
    }
}
