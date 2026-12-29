using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Covers the local incident view: context columns captured at request start, deterministic
/// root-cause rules, baseline aggregation and correlation grouping. No external AI or network.
/// </summary>
public class IncidentTimelineServiceTests
{
    private static (
        IncidentTimelineService Service,
        SqliteProxyLogRepository Repo,
        FakeConfigPersistence Config,
        string Path
    ) BuildService()
    {
        var path = Path.Combine(Path.GetTempPath(), $"incident-{Guid.NewGuid():N}.db");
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
        var plans = new GatewayPluginExecutionPlanProvider(
            new FakePublisher(),
            NullLogger<GatewayPluginExecutionPlanProvider>.Instance
        );
        var config = new FakeConfigPersistence();
        var service = new IncidentTimelineService(repo, new FakeLogQuery(), config, plans);
        return (service, repo, config, path);
    }

    private static ProxyLogRequestStart Start(
        string traceId,
        DateTime at,
        string destinationHost = "http://back-a",
        long? configVersion = 7
    ) =>
        new()
        {
            StartedAt = at,
            TraceId = traceId,
            Method = "GET",
            Path = "/api/orders",
            RouteId = "route-a",
            ClusterId = "cluster-a",
            ConfigVersion = configVersion,
            InstanceId = "node-a",
            PluginChain = "waf,proxy-log",
        };

    private static ProxyLogMetaEntity Completion(
        string traceId,
        DateTime at,
        int statusCode,
        string? gatewayError,
        string destinationHost = "http://back-a"
    ) =>
        new()
        {
            Timestamp = at.ToString("O"),
            EventType = "ProxyResponse",
            Level = statusCode >= 400 ? "Error" : "Information",
            RouteId = "route-a",
            ClusterId = "cluster-a",
            Method = "GET",
            UpstreamPath = "/api/orders",
            StatusCode = statusCode,
            ElapsedMs = statusCode == 504 ? 31000 : 12.5,
            TraceId = traceId,
            GatewayError = gatewayError,
            Destination = destinationHost + "/api/orders",
        };

    [Fact]
    public async Task Trace_ReturnsCapturedContext_AndGatewayRootCause()
    {
        var (service, repo, _, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("trace-1", now));
            await repo.WriteBatchAsync(
                new[] { Completion("trace-1", now, 504, "RequestCanceled") },
                new ProxyLogBodyEntity?[] { null }
            );

            var result = await service.GetTraceAsync("trace-1");
            Assert.NotNull(result);
            Assert.Equal(7, result!.ConfigVersion);
            Assert.Equal("node-a", result.InstanceId);
            Assert.Equal("waf,proxy-log", result.PluginChain);
            Assert.Equal("gateway", result.ErrorType);
            Assert.Equal("gateway", result.RootCause.Category);
            Assert.Equal("gateway_cluster", result.RootCause.Code);
            Assert.NotEmpty(result.RootCause.Evidence);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task SingleDestinationFailure_IsIdentified_FromBaseline()
    {
        var (service, repo, _, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            for (var i = 0; i < 3; i++)
            {
                var tid = "bad-" + i;
                await repo.RecordRequestStartedAsync(
                    Start(tid, now.AddSeconds(-i), "http://back-bad")
                );
                await repo.WriteBatchAsync(
                    new[]
                    {
                        Completion(
                            tid,
                            now.AddSeconds(-i),
                            504,
                            "ConnectFailure",
                            "http://back-bad"
                        ),
                    },
                    new ProxyLogBodyEntity?[] { null }
                );
            }
            for (var i = 0; i < 3; i++)
            {
                var tid = "good-" + i;
                await repo.RecordRequestStartedAsync(
                    Start(tid, now.AddSeconds(-i), "http://back-good")
                );
                await repo.WriteBatchAsync(
                    new[] { Completion(tid, now.AddSeconds(-i), 200, null, "http://back-good") },
                    new ProxyLogBodyEntity?[] { null }
                );
            }

            var result = await service.GetTraceAsync("bad-0");
            Assert.NotNull(result);
            Assert.Equal("gateway_single_destination", result!.RootCause.Code);
            Assert.Contains("http://back-bad/api/orders", result.RootCause.Summary);
            Assert.Equal(6, result.Baseline?.TotalCount);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task DownstreamError_IsClassified_WithoutGatewayError()
    {
        var (service, repo, _, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("trace-down", now));
            await repo.WriteBatchAsync(
                new[] { Completion("trace-down", now, 500, null) },
                new ProxyLogBodyEntity?[] { null }
            );

            var result = await service.GetTraceAsync("trace-down");
            Assert.NotNull(result);
            Assert.Equal("downstream", result!.ErrorType);
            Assert.Equal("downstream_error", result.RootCause.Code);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Correlation_GroupsFailuresByGatewayError()
    {
        var (service, repo, _, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("c-1", now));
            await repo.WriteBatchAsync(
                new[] { Completion("c-1", now, 504, "RequestCanceled") },
                new ProxyLogBodyEntity?[] { null }
            );
            await repo.RecordRequestStartedAsync(Start("c-2", now));
            await repo.WriteBatchAsync(
                new[] { Completion("c-2", now, 500, null) },
                new ProxyLogBodyEntity?[] { null }
            );

            var result = await service.GetCorrelationAsync("cluster-a", null, 10);
            Assert.Equal(2, result.SampleCount);
            Assert.Contains(result.Groups, g => g.Name == "RequestCanceled");
            Assert.Contains(result.Groups, g => g.Name == "http://back-a/api/orders");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task LegacyRow_WithoutIncidentContext_DegradesGracefully()
    {
        var (service, repo, _, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            var legacy = Start("trace-legacy", now);
            legacy.ConfigVersion = null;
            legacy.InstanceId = null;
            legacy.PluginChain = null;
            await repo.RecordRequestStartedAsync(legacy);
            await repo.WriteBatchAsync(
                new[] { Completion("trace-legacy", now, 200, null) },
                new ProxyLogBodyEntity?[] { null }
            );

            var result = await service.GetTraceAsync("trace-legacy");
            Assert.NotNull(result);
            Assert.Null(result!.ConfigVersion);
            Assert.Null(result.PluginChain);
            Assert.Equal("healthy", result.RootCause.Code);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Trace_ConfigChanges_ExcludePostIncidentRollback()
    {
        var (service, repo, config, path) = BuildService();
        try
        {
            var now = DateTime.Now;
            await repo.RecordRequestStartedAsync(Start("trace-changes", now));
            await repo.WriteBatchAsync(
                new[] { Completion("trace-changes", now, 504, "RequestCanceled") },
                new ProxyLogBodyEntity?[] { null }
            );
            config.History.Add(
                new ConfigSnapshot
                {
                    VersionId = "v-before",
                    Timestamp = now.AddMinutes(-2),
                    Description = "deploy-before",
                }
            );
            config.History.Add(
                new ConfigSnapshot
                {
                    VersionId = "v-after",
                    Timestamp = now.AddSeconds(2),
                    Description = "rollback-after",
                }
            );

            var result = await service.GetTraceAsync("trace-changes");
            Assert.NotNull(result);
            Assert.Single(result!.ConfigChanges);
            Assert.Equal("v-before", result.ConfigChanges[0].VersionId);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private sealed class FakePublisher : IGatewaySnapshotPublisher
    {
        public GatewaySnapshot Current => GatewaySnapshot.Empty;

        public GatewaySnapshot Publish(GatewaySnapshot snapshot) => snapshot;
    }

    private sealed class FakeLogQuery : IDashboardLogQueryService
    {
        public ProxyLogStoreSnapshot GetLogs(int count = 100) => new();

        public ProxyLogStoreSnapshot GetLogsPage(int page = 1, int pageSize = 100) => new();

        public void ClearLogs() { }

        public Task<ProxyLogSearchResult> GetHistoryLogsAsync(
            ProxyLogSearchRequest request,
            CancellationToken ct = default
        ) => Task.FromResult(new ProxyLogSearchResult());

        public Task<ProxyLogDetailResult?> GetLogDetailAsync(
            long metaId,
            CancellationToken ct = default
        ) => Task.FromResult<ProxyLogDetailResult?>(null);

        public Task<ProxyLogFilterOptions> GetHistoryFilterOptionsAsync(
            CancellationToken ct = default
        ) => Task.FromResult(new ProxyLogFilterOptions());
    }

    private sealed class FakeConfigPersistence : IConfigPersistenceService
    {
        public List<ConfigSnapshot> History { get; } = new();

        public Task<JsonElement> ExportFullConfigAsync() =>
            Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());

        public Task<ImportResult> ImportFullConfigAsync(
            JsonElement config,
            string? clientIp = null
        ) => Task.FromResult(new ImportResult());

        public Task<ConfigSnapshot> SaveSnapshotAsync(
            string? description = null,
            string? clientIp = null
        ) => Task.FromResult(new ConfigSnapshot());

        public Task<IReadOnlyList<ConfigSnapshot>> GetHistoryAsync() =>
            Task.FromResult<IReadOnlyList<ConfigSnapshot>>(History);

        public IReadOnlyList<ConfigSnapshot> GetHistory() => History;

        public Task<bool> RollbackAsync(string versionId, string? clientIp = null) =>
            Task.FromResult(false);

        public Task ClearHistoryAsync() => Task.CompletedTask;

        public ValidationResult ValidateConfig(JsonElement config) => new();
    }
}
