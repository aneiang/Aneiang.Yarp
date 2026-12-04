using Microsoft.Data.Sqlite;
using static Aneiang.Yarp.Storage.Sqlite.Migrations.MigrationHelper;

namespace Aneiang.Yarp.Storage.Sqlite.Migrations;

/// <summary>
/// Minute-bucket pre-aggregation for proxy logs. Dashboard monitoring queries used to
/// scan/sort every ProxyResponse row in the window to compute P50/P95/P99. The compact
/// aggregate table stores one row per minute and endpoint with a fixed latency histogram,
/// so the same queries read a few hundred small rows instead of millions of log rows.
/// </summary>
internal sealed class Migration019_LogMinuteAggregates : ISchemaMigration
{
    public int Version => 19;
    public string Id => "019_log_minute_aggregates";
    public string Description => "Minute-bucket latency histograms for proxy log monitoring";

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
            CREATE TABLE IF NOT EXISTS proxy_log_minute_stats (
                Bucket TEXT NOT NULL,
                RouteId TEXT NOT NULL DEFAULT '',
                ClusterId TEXT NOT NULL DEFAULT '',
                Method TEXT NOT NULL DEFAULT '',
                Path TEXT NOT NULL DEFAULT '',
                TotalCount INTEGER NOT NULL DEFAULT 0,
                ErrorCount INTEGER NOT NULL DEFAULT 0,
                ServerErrorCount INTEGER NOT NULL DEFAULT 0,
                GatewayErrorCount INTEGER NOT NULL DEFAULT 0,
                SlowCount INTEGER NOT NULL DEFAULT 0,
                LatencySum REAL NOT NULL DEFAULT 0,
                LatencySampleCount INTEGER NOT NULL DEFAULT 0,
                Histogram TEXT NOT NULL,
                PRIMARY KEY (Bucket, RouteId, ClusterId, Method, Path)
            );
            """,
            ct
        );

        await ExecuteAsync(
            conn,
            transaction,
            "CREATE INDEX IF NOT EXISTS ix_proxy_log_minute_stats_bucket " +
                "ON proxy_log_minute_stats(Bucket);",
            ct
        );
        await ExecuteAsync(
            conn,
            transaction,
            "CREATE INDEX IF NOT EXISTS ix_proxy_log_minute_stats_bucket_cluster " +
                "ON proxy_log_minute_stats(Bucket, ClusterId);",
            ct
        );
    }
}
