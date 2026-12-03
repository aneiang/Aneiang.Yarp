using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>Settings table for interface and service monitoring thresholds.</summary>
internal sealed class Migration017_MonitorSettingsTable : ISchemaMigration
{
    public int Version => 17;
    public string Id => "017_monitor_settings_table";
    public string Description => "Create settings table for interface and service monitoring";

    public Task UpAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        CancellationToken ct
    ) =>
        ExecuteAsync(
            conn,
            transaction,
            """
            CREATE TABLE IF NOT EXISTS monitor_settings (
                Key             TEXT PRIMARY KEY,
                Value           TEXT NOT NULL,
                UpdatedAt       TEXT NOT NULL DEFAULT (datetime('now'))
            );
            """,
            ct
        );
}
