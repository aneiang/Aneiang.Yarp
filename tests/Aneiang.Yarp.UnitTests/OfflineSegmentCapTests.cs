using Aneiang.Yarp.Dashboard.Modules.Dashboard.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Guards the offline-detail cap: a long window with fine buckets can create
/// thousands of alternating offline periods. The API must keep the true count
/// for the KPI while capping the list sent to the browser.
/// </summary>
public class OfflineSegmentCapTests
{
    private sealed class FakeLogs : IProxyLogRepository
    {
        public List<ProxyLogStatusBucket> Buckets { get; } = new();

        public Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
            DateTime startTime,
            int bucketMinutes,
            string? clusterId = null,
            CancellationToken ct = default
        ) => Task.FromResult(Buckets);

        public Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
            DateTime startTime,
            string? clusterId = null,
            CancellationToken ct = default
        ) => Task.FromResult(new List<ProxyLogEndpointStat>());

        // Unused members: the service monitor only touches the two above.
        public Task WriteBatchAsync(
            IReadOnlyList<ProxyLogMetaEntity> m,
            IReadOnlyList<ProxyLogBodyEntity?> b,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(
            long id,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<ProxyLogMetaEntity?> GetMetaByIdAsync(
            long id,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<(List<ProxyLogMetaEntity> Items, int TotalCount)> SearchAsync(
            int page,
            int pageSize,
            string? routeId = null,
            string? clusterId = null,
            string? level = null,
            int? statusCodeMin = null,
            int? statusCodeMax = null,
            DateTime? startTime = null,
            DateTime? endTime = null,
            string? keyword = null,
            string? eventType = null,
            string? upstreamPath = null,
            string? traceId = null,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task CleanupAsync(
            int metaRetentionDays,
            int bodyRetentionDays,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task CheckpointAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<ProxyLogStatsResult> GetStatsAsync(
            int recentMinutes,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
            DateTime startTime,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
            DateTime startTime,
            int count,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
            DateTime startTime,
            int bucketMinutes,
            double thresholdMs,
            string? clusterId = null,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task RecordRequestStartedAsync(
            ProxyLogRequestStart start,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task DiscardRequestStartedAsync(string traceId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchRequestsAsync(
            ProxyLogRequestQuery query,
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public Task<ProxyLogFilterOptions> GetRequestFilterOptionsAsync(
            CancellationToken ct = default
        ) => throw new NotImplementedException();

        public IAsyncEnumerable<ProxyLogExportEntry> StreamForExportAsync(
            ProxyLogExportQuery query,
            CancellationToken ct = default
        ) => throw new NotImplementedException();
    }

    private sealed class FakeClusters : IDashboardClusterQueryService
    {
        public IReadOnlyList<DashboardClusterResponse> GetClusters() =>
            new List<DashboardClusterResponse>
            {
                new()
                {
                    ClusterId = "cluster-payments",
                    ClusterKey = "cluster-payments",
                    DisplayName = "payments",
                },
            };

        public void Invalidate() { }
    }

    private sealed class FakeRoutes : IDashboardRouteQueryService
    {
        public IReadOnlyList<DashboardRouteResponse> GetRoutes() =>
            new List<DashboardRouteResponse>();

        public void Invalidate() { }
    }

    [Fact]
    public async Task GetServices_CapsSegments_ButKeepsTrueTotal()
    {
        var logs = new FakeLogs();
        // 120 alternating offline periods: 240 buckets at 1-minute granularity.
        var now = DateTime.Now;
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(
            -240
        );
        for (var i = 0; i < 240; i++)
        {
            logs.Buckets.Add(
                new ProxyLogStatusBucket
                {
                    TimeBucket = start.AddMinutes(i),
                    ClusterId = "cluster-payments",
                    RequestCount = 10,
                    GatewayErrorCount = i % 2 == 0 ? 10 : 0,
                }
            );
        }

        var service = new MonitoringService(logs, new FakeRoutes(), new FakeClusters());
        var result = await service.GetServicesAsync(
            new MonitorSettings
            {
                TimelineHours = 4,
                BucketMinutes = 1,
                Offline502Threshold = 3,
            },
            page: 1,
            pageSize: 10,
            CancellationToken.None
        );

        var item = Assert.Single(result.Items);
        Assert.Equal(120, item.OfflineSegmentTotal);
        Assert.Equal(50, item.OfflineSegments.Count);
        Assert.Equal(120, result.Summary.OfflineSegments);
        Assert.Equal(item.OfflineSegments[^1].Start, item.LastOfflineStart);
    }

    [Fact]
    public async Task GetServices_SmallWindow_KeepsAllSegments()
    {
        var logs = new FakeLogs();
        var now = DateTime.Now;
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(
            -10
        );
        for (var i = 0; i < 10; i++)
        {
            logs.Buckets.Add(
                new ProxyLogStatusBucket
                {
                    TimeBucket = start.AddMinutes(i),
                    ClusterId = "cluster-payments",
                    RequestCount = 5,
                    GatewayErrorCount = i % 2 == 0 ? 5 : 0,
                }
            );
        }

        var service = new MonitoringService(logs, new FakeRoutes(), new FakeClusters());
        var result = await service.GetServicesAsync(
            new MonitorSettings
            {
                TimelineHours = 1,
                BucketMinutes = 1,
                Offline502Threshold = 3,
            },
            page: 1,
            pageSize: 10,
            CancellationToken.None
        );

        var item = Assert.Single(result.Items);
        Assert.Equal(5, item.OfflineSegmentTotal);
        Assert.Equal(5, item.OfflineSegments.Count);
    }
}
