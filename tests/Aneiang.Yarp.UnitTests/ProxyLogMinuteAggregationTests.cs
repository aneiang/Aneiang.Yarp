using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Verifies D2: monitoring queries read minute-bucket histograms instead of the raw log rows.
/// The raw table is deliberately emptied before querying so a fallback to the old SQL fails.
/// </summary>
public class ProxyLogMinuteAggregationTests
{
    private static (
        SqliteProxyLogRepository Repo,
        SqliteConnectionFactory Factory,
        string Path
    ) BuildRepository()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agg-{Guid.NewGuid():N}.db");
        var options = new StorageOptions
        {
            Sqlite = new SqliteStorageOptions
            {
                ConnectionString = "Data Source=" + path + ";Pooling=false",
            },
        };
        var services = new ServiceCollection();
        services.AddLogging();
        var factory = new SqliteConnectionFactory(
            Options.Create(options),
            services.BuildServiceProvider()
        );
        var repo = new SqliteProxyLogRepository(
            factory,
            NullLogger<SqliteProxyLogRepository>.Instance
        );
        return (repo, factory, path);
    }

    private static ProxyLogMetaEntity Meta(double elapsedMs, int statusCode = 200) =>
        new()
        {
            Timestamp = DateTime.Now.ToString("O"),
            EventType = "ProxyResponse",
            Level = "Information",
            RouteId = "route-a",
            ClusterId = "cluster-a",
            Method = "GET",
            UpstreamPath = "/api/items?id=1", // query string must be stripped in the aggregate.
            StatusCode = statusCode,
            ElapsedMs = elapsedMs,
            HasRequestBody = 0,
            HasResponseBody = 0,
        };

    [Fact]
    public async Task EndpointStats_UseAggregates_AfterRawRowsAreDeleted()
    {
        var (repo, factory, path) = BuildRepository();
        try
        {
            var metas = Enumerable
                .Range(0, 20)
                .Select(i => Meta(1 + i * 10))
                .Cast<ProxyLogMetaEntity>()
                .ToList();
            await repo.WriteBatchAsync(metas, new ProxyLogBodyEntity?[metas.Count]);

            await using (var conn = factory.CreateConnection())
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM proxy_logs_meta";
                await cmd.ExecuteNonQueryAsync();
            }

            var stats = await repo.GetEndpointStatsAsync(DateTime.Now.AddHours(-1));

            var stat = Assert.Single(stats);
            Assert.Equal(20, stat.TotalCount);
            Assert.Equal("GET", stat.Method);
            Assert.Equal("/api/items", stat.UpstreamPath);
            Assert.Equal("route-a", stat.RouteId);
            Assert.Equal("cluster-a", stat.ClusterId);
            Assert.True(stat.P50LatencyMs > 0);
            Assert.True(stat.P95LatencyMs >= stat.P50LatencyMs);
            Assert.True(stat.P99LatencyMs >= stat.P95LatencyMs);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task GetStats_UseAggregates_AndSeparateErrorCounts()
    {
        var (repo, factory, path) = BuildRepository();
        try
        {
            var metas = new List<ProxyLogMetaEntity>
            {
                Meta(10),
                Meta(20),
                Meta(30, 500),
                Meta(40, 502),
                Meta(1200, 503), // slow + server error
            };
            await repo.WriteBatchAsync(metas, new ProxyLogBodyEntity?[metas.Count]);

            await using (var conn = factory.CreateConnection())
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM proxy_logs_meta";
                await cmd.ExecuteNonQueryAsync();
            }

            var stats = await repo.GetStatsAsync(60);

            Assert.Equal(5, stats.TotalRequests);
            Assert.Equal(2, stats.SuccessCount);
            Assert.Equal(3, stats.ErrorCount);
            Assert.Equal(3, await repo.GetRecent5xxCountAsync(60));
            Assert.True(stats.P99LatencyMs >= stats.P50LatencyMs);
            Assert.True(stats.AvgLatencyMs > 0); // latency sum survived the merge
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Cleanup_RemovesExpiredAggregateRows()
    {
        var (repo, factory, path) = BuildRepository();
        try
        {
            var meta = Meta(15);
            meta.Timestamp = DateTime.Now.AddDays(-10).ToString("O");
            await repo.WriteBatchAsync([meta], new ProxyLogBodyEntity?[] { null });

            await repo.CleanupAsync(metaRetentionDays: 1, bodyRetentionDays: 1);

            await using var conn = factory.CreateConnection();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM proxy_log_minute_stats";
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
