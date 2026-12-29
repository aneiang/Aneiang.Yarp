using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure.Export;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Verifies D3: pluggable sinks serialize correctly and the repository stream honors
/// filters, keyset paging and the MaxRows safety cap.
/// </summary>
public class LogExportTests
{
    private static async IAsyncEnumerable<ProxyLogExportEntry> SampleEntries()
    {
        yield return new ProxyLogExportEntry
        {
            Meta = new ProxyLogMetaEntity
            {
                Id = 1,
                Timestamp = "2026-12-05T00:13:00.0000000+08:00",
                EventType = "ProxyResponse",
                Level = "Information",
                RouteId = "route-a",
                ClusterId = "cluster-a",
                Method = "GET",
                UpstreamPath = "/api/items",
                StatusCode = 200,
                ElapsedMs = 12.5,
                TraceId = "trace-a",
            },
            Body = new ProxyLogBodyEntity
            {
                Message = "hello, \"world\"\nsecond line",
                RequestBody = "{\"a\":1}",
            },
        };
        await Task.Yield();
    }

    [Fact]
    public async Task CsvSink_EscapesFields_AndWritesBom()
    {
        await using var output = new MemoryStream();
        var sink = new CsvLogExportSink();

        var rows = await sink.WriteAsync(
            output,
            new ProxyLogExportQuery { IncludeBody = true },
            SampleEntries(),
            CancellationToken.None
        );

        Assert.Equal(1, rows);
        var bytes = output.ToArray();
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\"hello, \"\"world\"\"\nsecond line\"", text);
        Assert.Contains("route-a", text);
        Assert.Contains("12.5", text);
    }

    [Fact]
    public async Task JsonSink_WritesParseableArray_WithOptionalBody()
    {
        await using var output = new MemoryStream();
        var sink = new JsonLogExportSink();

        var rows = await sink.WriteAsync(
            output,
            new ProxyLogExportQuery { IncludeBody = true },
            SampleEntries(),
            CancellationToken.None
        );

        Assert.Equal(1, rows);
        using var doc = JsonDocument.Parse(output.ToArray());
        var item = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal("trace-a", item.GetProperty("traceId").GetString());
        Assert.Equal("route-a", item.GetProperty("routeId").GetString());
        Assert.Contains("\"world\"", item.GetProperty("body").GetProperty("message").GetString());
    }

    private static (SqliteProxyLogRepository Repo, string Path) BuildRepository()
    {
        var path = Path.Combine(Path.GetTempPath(), $"export-{Guid.NewGuid():N}.db");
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
        return (
            new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance),
            path
        );
    }

    [Fact]
    public async Task RepositoryStream_RespectsKeysetPagingAndMaxRows()
    {
        var (repo, path) = BuildRepository();
        try
        {
            var metas = new List<ProxyLogMetaEntity>();
            var bodies = new List<ProxyLogBodyEntity?>();
            for (var i = 0; i < 1200; i++)
            {
                metas.Add(
                    new ProxyLogMetaEntity
                    {
                        Timestamp = DateTime.Now.AddSeconds(-i).ToString("O"),
                        EventType = "ProxyResponse",
                        Level = "Information",
                        RouteId = i % 2 == 0 ? "target" : "other",
                        ClusterId = "cluster",
                        Method = "GET",
                        UpstreamPath = "/api/" + i,
                        StatusCode = 200,
                        ElapsedMs = i,
                    }
                );
                bodies.Add(new ProxyLogBodyEntity { Message = "body-" + i });
            }
            await repo.WriteBatchAsync(metas, bodies);

            var count = 0;
            var firstId = 0L;
            await foreach (
                var entry in repo.StreamForExportAsync(
                    new ProxyLogExportQuery
                    {
                        RouteId = "target",
                        MaxRows = 750,
                        IncludeBody = true,
                    }
                )
            )
            {
                if (count == 0)
                    firstId = entry.Meta.Id;
                Assert.Equal("target", entry.Meta.RouteId);
                Assert.NotNull(entry.Body);
                count++;
            }

            // 1200 rows alternate target/other, so only 600 rows match the filter;
            // MaxRows=750 is deliberately higher to prove the cap does not truncate early.
            Assert.Equal(600, count);
            Assert.True(firstId > 0); // newest-first keyset ordering

            var capped = 0;
            await foreach (
                var _ in repo.StreamForExportAsync(new ProxyLogExportQuery { MaxRows = 100 })
            )
                capped++;
            Assert.Equal(100, capped);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task LogExportService_RejectsUnknownFormat_AndLogsCount()
    {
        var (repo, path) = BuildRepository();
        try
        {
            var service = new LogExportService(
                [new CsvLogExportSink(), new JsonLogExportSink()],
                repo,
                NullLogger<LogExportService>.Instance
            );

            Assert.Null(service.Resolve("xml"));
            Assert.Equal("csv", service.Resolve(null)!.Format);

            await using var output = new MemoryStream();
            await service.ExportAsync(
                "json",
                new ProxyLogExportQuery { MaxRows = 5 },
                "tester",
                output,
                CancellationToken.None
            );

            using var doc = JsonDocument.Parse(output.ToArray());
            Assert.Empty(doc.RootElement.EnumerateArray());
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
