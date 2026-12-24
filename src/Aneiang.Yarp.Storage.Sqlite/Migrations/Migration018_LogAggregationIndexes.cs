using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Composite indexes for the monitoring aggregations. Every dashboard query filters on
/// Timestamp + EventType='ProxyResponse', optionally narrowed by ClusterId. The existing
/// single-column indexes force SQLite to scan the whole time window and then filter; these
/// composites let the aggregations seek straight to the relevant rows.
/// </summary>
internal sealed class Migration018_LogAggregationIndexes : ISchemaMigration
{
    public int Version => 18;
    public string Id => "018_log_aggregation_indexes";
    public string Description => "Composite indexes for proxy log monitoring aggregations";

    public async Task UpAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        CancellationToken ct
    )
    {
        // Time-window + event type: the common prefix of every aggregation.
        await ExecuteAsync(
            conn,
            transaction,
            "CREATE INDEX IF NOT EXISTS ix_proxy_logs_meta_time_event " +
                "ON proxy_logs_meta(Timestamp, EventType);",
            ct
        );

        // Cluster-scoped variant: used by the service monitor and cluster filters.
        await ExecuteAsync(
            conn,
            transaction,
            "CREATE INDEX IF NOT EXISTS ix_proxy_logs_meta_time_cluster " +
                "ON proxy_logs_meta(Timestamp, ClusterId, EventType);",
            ct
        );
    }

}
