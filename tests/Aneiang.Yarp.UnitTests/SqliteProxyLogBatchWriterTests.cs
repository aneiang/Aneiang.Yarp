using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Verifies the multi-row batch writer keeps meta/body keys aligned, including when a batch
/// spans more than one sub-statement (SQLITE_MAX_VARIABLE_NUMBER forces a 70-row chunk).
/// </summary>
public class SqliteProxyLogBatchWriterTests
{
    private static (SqliteProxyLogRepository Repo, string Path) BuildRepository()
    {
        var path = Path.Combine(Path.GetTempPath(), $"batch-{Guid.NewGuid():N}.db");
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
        return (repo, path);
    }

    private static (ProxyLogMetaEntity Meta, ProxyLogBodyEntity? Body) Entry(int i) =>
        (
            new ProxyLogMetaEntity
            {
                Timestamp = DateTime.UtcNow.ToString("O"),
                EventType = "ProxyResponse",
                Level = "Information",
                RouteId = "route-" + i,
                ClusterId = "cluster",
                Method = "GET",
                UpstreamPath = "/api/" + i,
                StatusCode = 200,
                ElapsedMs = i,
                TraceId = "trace-" + i,
                HasRequestBody = 0,
                HasResponseBody = 0,
            },
            new ProxyLogBodyEntity
            {
                Message = "message-" + i,
                RequestBody = null,
                ResponseBody = "response-" + i,
            }
        );

    [Fact]
    public async Task WriteBatch_PreservesMetaBodyAlignment()
    {
        var (repo, path) = BuildRepository();
        try
        {
            var metas = new List<ProxyLogMetaEntity>();
            var bodies = new List<ProxyLogBodyEntity?>();
            for (var i = 0; i < 20; i++)
            {
                var (meta, body) = Entry(i);
                metas.Add(meta);
                bodies.Add(body);
            }

            await repo.WriteBatchAsync(metas, bodies, CancellationToken.None);

            for (var i = 0; i < 20; i++)
            {
                var body = await repo.GetBodyByMetaIdAsync(i + 1, CancellationToken.None);
                Assert.NotNull(body);
                Assert.Equal("message-" + i, body!.Message);
                Assert.Equal("response-" + i, body.ResponseBody);
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteBatch_SpansSubBatches_StillAligned()
    {
        var (repo, path) = BuildRepository();
        try
        {
            // 150 rows > 70-row chunk limit: exercises two sub-batches in one transaction.
            var metas = new List<ProxyLogMetaEntity>();
            var bodies = new List<ProxyLogBodyEntity?>();
            for (var i = 0; i < 150; i++)
            {
                var (meta, body) = Entry(i);
                metas.Add(meta);
                bodies.Add(body);
            }

            await repo.WriteBatchAsync(metas, bodies, CancellationToken.None);

            // Spot-check the first sub-batch, the boundary, and the last sub-batch.
            foreach (var i in new[] { 0, 69, 70, 149 })
            {
                var body = await repo.GetBodyByMetaIdAsync(i + 1, CancellationToken.None);
                Assert.NotNull(body);
                Assert.Equal("message-" + i, body!.Message);
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task SearchAsync_FiltersByExactTraceId()
    {
        var (repo, path) = BuildRepository();
        try
        {
            var metas = new List<ProxyLogMetaEntity>();
            var bodies = new List<ProxyLogBodyEntity?>();
            for (var i = 0; i < 3; i++)
            {
                var (meta, body) = Entry(i);
                meta.TraceId = i == 1 ? "target-trace" : "other-" + i;
                metas.Add(meta);
                bodies.Add(body);
            }
            await repo.WriteBatchAsync(metas, bodies, CancellationToken.None);

            var (items, total) = await repo.SearchAsync(
                1,
                10,
                traceId: "target-trace",
                ct: CancellationToken.None
            );

            Assert.Equal(1, total);
            Assert.Single(items);
            Assert.Equal("target-trace", items[0].TraceId);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteBatch_NullBodyEntries_AreSkipped()
    {
        var (repo, path) = BuildRepository();
        try
        {
            var metas = new List<ProxyLogMetaEntity>();
            var bodies = new List<ProxyLogBodyEntity?>();
            for (var i = 0; i < 5; i++)
            {
                var (meta, _) = Entry(i);
                metas.Add(meta);
                bodies.Add(i == 2 ? new ProxyLogBodyEntity { Message = "only-body" } : null);
            }

            await repo.WriteBatchAsync(metas, bodies, CancellationToken.None);

            Assert.Null(await repo.GetBodyByMetaIdAsync(1, CancellationToken.None));
            Assert.NotNull(await repo.GetBodyByMetaIdAsync(3, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
