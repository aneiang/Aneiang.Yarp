using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Regression coverage for the raw proxy_logs_meta aggregation fallback used when
/// minute aggregates are absent. The GatewayError column must be projected through
/// the ranking CTE before being referenced by the error expressions.
/// </summary>
public class ProxyLogAggregatorRawTests
{
    [Fact]
    public async Task Raw_endpoint_stats_include_gateway_error_column()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agg-raw-{Guid.NewGuid():N}.db");
        try
        {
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
            var start = DateTime.UtcNow.AddMinutes(-30);

            await using (var conn = factory.CreateConnection())
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                // Factory runs the full migration chain, so GatewayError exists on
                // proxy_logs_meta while proxy_logs_minute_aggregates is still empty.
                cmd.CommandText = """
                    INSERT INTO proxy_logs_meta
                        (Timestamp, EventType, Level, RouteId, ClusterId, Method, UpstreamPath,
                         StatusCode, ElapsedMs, GatewayError)
                    VALUES
                        (@ts1, 'ProxyResponse', 'Information', 'r1', 'c1', 'GET', '/api/ok', 200, 10, NULL),
                        (@ts2, 'ProxyResponse', 'Error', 'r1', 'c1', 'GET', '/api/down', 500, 20, NULL),
                        (@ts3, 'ProxyResponse', 'Error', 'r1', 'c1', 'GET', '/api/gw', 504, 30, 'RequestCanceled');
                    """;
                cmd.Parameters.AddWithValue("@ts1", start.AddMinutes(1).ToString("O"));
                cmd.Parameters.AddWithValue("@ts2", start.AddMinutes(2).ToString("O"));
                cmd.Parameters.AddWithValue("@ts3", start.AddMinutes(3).ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }

            var writer = new SqliteProxyLogBatchWriter(
                factory,
                NullLogger<SqliteProxyLogBatchWriter>.Instance
            );
            await writer.EnsureInitializedAsync(CancellationToken.None);
            var aggregator = new SqliteProxyLogAggregator(factory, writer);
            var ct = CancellationToken.None;

            var stats = await aggregator.GetEndpointStatsAsync(start, null, ct);
            Assert.Equal(3, stats.Count);
            var gw = Assert.Single(stats, s => s.UpstreamPath == "/api/gw");
            Assert.Equal(1, gw.GatewayErrorCount);
            Assert.Equal(1, gw.ErrorCount);

            var buckets = await aggregator.GetStatusBucketsAsync(start, 5, null, ct);
            Assert.NotEmpty(buckets);
            Assert.Contains(buckets, b => b.GatewayErrorCount >= 1);

            var slow = await aggregator.GetSlowEndpointBucketsAsync(start, 5, 5, null, ct);
            Assert.Equal(3, slow.Sum(s => s.RequestCount));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
