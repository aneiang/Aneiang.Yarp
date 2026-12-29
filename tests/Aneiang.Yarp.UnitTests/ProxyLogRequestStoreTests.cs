using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Covers the request-summary log table lifecycle: in-flight insert at request start,
/// completion sync from the meta batch, FTS5/LIKE keyword search, cached count, filter
/// options and discarding an in-flight row that was never persisted.
/// </summary>
public class ProxyLogRequestStoreTests
{
    private static (
        SqliteProxyLogRepository Repo,
        SqliteConnectionFactory Factory,
        string Path
    ) BuildRepository()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reqlog-{Guid.NewGuid():N}.db");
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

    private static ProxyLogRequestStart Start(
        string traceId,
        DateTime at,
        string path = "/api/orders"
    ) =>
        new()
        {
            StartedAt = at,
            TraceId = traceId,
            Method = "GET",
            Path = path,
            RouteId = "route-a",
            ClusterId = "cluster-a",
        };

    private static ProxyLogMetaEntity Completion(
        string traceId,
        DateTime at,
        string path = "/api/orders"
    ) =>
        new()
        {
            Timestamp = at.ToString("O"),
            EventType = "ProxyResponse",
            Level = "Information",
            RouteId = "route-a",
            ClusterId = "cluster-a",
            Method = "GET",
            UpstreamPath = path,
            StatusCode = 200,
            ElapsedMs = 12.5,
            TraceId = traceId,
            Destination = "http://backend" + path,
        };

    [Fact]
    public async Task StartedRow_IsCompletedInPlace_ByMetaBatch()
    {
        var (repo, _, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("trace-1", now), CancellationToken.None);

            // In-flight: StatusCode NULL marks the request as still running.
            var (inflight, totalInflight) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery(),
                CancellationToken.None
            );
            Assert.Equal(1, totalInflight);
            Assert.Null(Assert.Single(inflight).StatusCode);

            await repo.WriteBatchAsync(
                new[] { Completion("trace-1", now.AddMilliseconds(12)) },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );

            var (items, total) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery(),
                CancellationToken.None
            );
            Assert.Equal(1, total);
            var row = Assert.Single(items);
            Assert.Equal("trace-1", row.TraceId);
            Assert.Equal(200, row.StatusCode);
            Assert.Equal(12.5, row.ElapsedMs);
            Assert.Equal("http://backend/api/orders", row.Destination);
            Assert.Equal(now, row.StartedAt == null ? default : DateTime.Parse(row.StartedAt));
            Assert.Equal(1, row.ResponseMetaId);
            Assert.Null(row.RequestMetaId);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task GatewayError_IsPersisted_OnSummaryRow()
    {
        var (repo, _, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("trace-err", now), CancellationToken.None);
            var meta = Completion("trace-err", now);
            meta.StatusCode = 502;
            meta.GatewayError = "Request";
            meta.Destination = "http://down";

            await repo.WriteBatchAsync(
                new[] { meta },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );

            var (items, _) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery { StatusCode = 502 },
                CancellationToken.None
            );
            var row = Assert.Single(items);
            Assert.Equal("Request", row.GatewayError);
            Assert.Equal("http://down", row.Destination);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task KeywordSearch_UsesFts5_ForLongTerms_AndLike_ForShort()
    {
        var (repo, _, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(
                Start("t1", now, "/api/%E8%AE%A2%E5%8D%95"),
                CancellationToken.None
            );
            await repo.WriteBatchAsync(
                new[] { Completion("t1", now, "/api/订单列表") },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );
            await repo.WriteBatchAsync(
                new[] { Completion("t2", now.AddMilliseconds(1), "/api/users") },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );

            // >= 3 chars: FTS5 trigram substring match (CJK path).
            var (fts, ftsTotal) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery { Keyword = "订单列" },
                CancellationToken.None
            );
            Assert.Equal(1, ftsTotal);
            Assert.Equal("t1", Assert.Single(fts).TraceId);

            // < 3 chars: LIKE fallback.
            var (like, likeTotal) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery { Keyword = "订单" },
                CancellationToken.None
            );
            Assert.Equal(1, likeTotal);
            Assert.Equal("t1", Assert.Single(like).TraceId);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task FilterOptions_ReturnsDistinctValues()
    {
        var (repo, _, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            var metas = new[] { Completion("a", now), Completion("b", now.AddMilliseconds(1)) };
            metas[1].RouteId = "route-b";
            metas[1].ClusterId = "cluster-b";
            metas[1].StatusCode = 503;
            await repo.WriteBatchAsync(
                metas,
                new ProxyLogBodyEntity?[] { null, null },
                CancellationToken.None
            );

            var options = await repo.GetRequestFilterOptionsAsync(CancellationToken.None);
            Assert.Equal(new[] { "cluster-a", "cluster-b" }, options.ClusterIds);
            Assert.Equal(new[] { "route-a", "route-b" }, options.RouteIds);
            Assert.Equal(new[] { 200, 503 }, options.StatusCodes);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task DiscardStarted_RemovesOnlyInFlightRow()
    {
        var (repo, _, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("pending", now), CancellationToken.None);
            await repo.RecordRequestStartedAsync(Start("done", now), CancellationToken.None);
            await repo.WriteBatchAsync(
                new[] { Completion("done", now) },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );

            await repo.DiscardRequestStartedAsync("pending", CancellationToken.None);
            await repo.DiscardRequestStartedAsync("done", CancellationToken.None);

            var (items, total) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery(),
                CancellationToken.None
            );
            Assert.Equal(1, total);
            Assert.Equal("done", Assert.Single(items).TraceId);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Backfill_CopiesLegacyMetaRows_IntoRequestTable()
    {
        var (repo, factory, path) = BuildRepository();
        try
        {
            var now = DateTime.Now;
            // Trigger migration + legacy meta rows without going through the new pipeline.
            await repo.GetRequestFilterOptionsAsync(CancellationToken.None);
            await using (var conn = factory.CreateConnection())
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO proxy_logs_meta
                        (Timestamp, EventType, Level, RouteId, ClusterId, Method, UpstreamPath,
                         StatusCode, ElapsedMs, TraceId, HasRequestBody, HasResponseBody, DownstreamUrl)
                    VALUES
                        (@ts, 'ProxyResponse', 'Information', 'r1', 'c1', 'GET', '/legacy/a',
                         200, 5.0, 'legacy-trace-1', 0, 0, NULL),
                        (@ts, 'ProxyResponse', 'Error', 'r1', 'c1', 'GET', '/legacy/b',
                         502, 7.0, 'legacy-trace-2', 0, 0, NULL);
                    """;
                cmd.Parameters.AddWithValue("@ts", now.ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }

            var service = new ProxyLogRequestBackfillService(
                factory,
                NullLogger<ProxyLogRequestBackfillService>.Instance
            );
            await service.BackfillAsync(CancellationToken.None);

            var (items, total) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery(),
                CancellationToken.None
            );
            Assert.Equal(2, total);
            Assert.Contains(items, i => i.TraceId == "legacy-trace-2" && i.StatusCode == 502);
            Assert.All(items, i => Assert.NotNull(i.ResponseMetaId));

            // A second run must be a no-op (progress marker persisted).
            await service.BackfillAsync(CancellationToken.None);
            var (_, totalAgain) = await repo.SearchRequestsAsync(
                new ProxyLogRequestQuery(),
                CancellationToken.None
            );
            Assert.Equal(2, totalAgain);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task CompletedRequest_RemainsSearchable_AfterStorageProviderRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reqlog-restart-{Guid.NewGuid():N}.db");
        try
        {
            var connectionString = "Data Source=" + path + ";Pooling=false";
            var options = new StorageOptions
            {
                Sqlite = new SqliteStorageOptions { ConnectionString = connectionString },
            };

            var firstServices = new ServiceCollection();
            firstServices.AddLogging();
            var firstFactory = new SqliteConnectionFactory(
                Options.Create(options),
                firstServices.BuildServiceProvider()
            );
            var firstRepository = new SqliteProxyLogRepository(
                firstFactory,
                NullLogger<SqliteProxyLogRepository>.Instance
            );
            var timestamp = DateTime.UtcNow;
            await firstRepository.WriteBatchAsync(
                new[] { Completion("restart-trace", timestamp, "/api/restart-check") },
                new ProxyLogBodyEntity?[] { null },
                CancellationToken.None
            );

            // Recreate the storage provider around the same file, as the next gateway
            // process would after a normal restart.
            var secondServices = new ServiceCollection();
            secondServices.AddLogging();
            var secondFactory = new SqliteConnectionFactory(
                Options.Create(options),
                secondServices.BuildServiceProvider()
            );
            var secondRepository = new SqliteProxyLogRepository(
                secondFactory,
                NullLogger<SqliteProxyLogRepository>.Instance
            );
            var (items, total) = await secondRepository.SearchRequestsAsync(
                new ProxyLogRequestQuery { TraceId = "restart-trace" },
                CancellationToken.None
            );

            Assert.Equal(1, total);
            var row = Assert.Single(items);
            Assert.Equal("restart-trace", row.TraceId);
            Assert.Equal("/api/restart-check", row.Path);
            Assert.Equal(200, row.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
