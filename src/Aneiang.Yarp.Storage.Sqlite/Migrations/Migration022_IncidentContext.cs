using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Incident context columns on proxy_logs_requests. Captured at request start so a trace can be
/// correlated with the config version, gateway instance and plugin chain that served it.
/// Existing rows keep NULL and degrade gracefully in the incident view.
/// </summary>
internal sealed class Migration022_IncidentContext : ISchemaMigration
{
    public int Version => 22;
    public string Id => "022_incident_context";
    public string Description => "Incident context columns on request summary rows";

    public async Task UpAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        CancellationToken ct
    )
    {
        await AddColumnIfNotExistsAsync(
            conn,
            transaction,
            "proxy_logs_requests",
            "ConfigVersion",
            "INTEGER",
            ct
        );
        await AddColumnIfNotExistsAsync(
            conn,
            transaction,
            "proxy_logs_requests",
            "InstanceId",
            "TEXT",
            ct
        );
        await AddColumnIfNotExistsAsync(
            conn,
            transaction,
            "proxy_logs_requests",
            "PluginChain",
            "TEXT",
            ct
        );
        await ExecuteAsync(
            conn,
            transaction,
            """
            CREATE INDEX IF NOT EXISTS ix_proxy_logs_requests_config_version
                ON proxy_logs_requests(ConfigVersion, StartedAt DESC);
            """,
            ct
        );
    }
}
