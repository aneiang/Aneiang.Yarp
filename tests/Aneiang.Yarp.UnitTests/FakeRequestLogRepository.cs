using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// In-memory <see cref="IProxyLogRepository"/> for local deterministic tests: honors paging
/// and returns <see cref="Rows.Count"/> as TotalCount so truncation logic can be exercised.
/// </summary>
internal sealed class FakeRequestLogRepository : IProxyLogRepository
{
    public List<ProxyLogRequestEntity> Rows { get; set; } = new();

    public Task<(List<ProxyLogRequestEntity> Items, int TotalCount)> SearchRequestsAsync(
        ProxyLogRequestQuery query,
        CancellationToken ct = default
    )
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        var items = Rows.Skip((page - 1) * size).Take(size).ToList();
        return Task.FromResult<(List<ProxyLogRequestEntity>, int)>((items, Rows.Count));
    }

    public Task<List<ProxyLogEndpointStat>> GetEndpointStatsAsync(
        DateTime startTime,
        string? clusterId = null,
        CancellationToken ct = default
    ) => Task.FromResult<List<ProxyLogEndpointStat>>([]);

    public Task WriteBatchAsync(
        IReadOnlyList<ProxyLogMetaEntity> metaEntries,
        IReadOnlyList<ProxyLogBodyEntity?> bodyEntries,
        CancellationToken ct = default
    ) => Task.CompletedTask;

    public Task RecordRequestStartedAsync(
        ProxyLogRequestStart start,
        CancellationToken ct = default
    ) => Task.CompletedTask;

    public Task DiscardRequestStartedAsync(string traceId, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<ProxyLogFilterOptions> GetRequestFilterOptionsAsync(
        CancellationToken ct = default
    ) => Task.FromResult(new ProxyLogFilterOptions());

    public Task<ProxyLogBodyEntity?> GetBodyByMetaIdAsync(
        long metaId,
        CancellationToken ct = default
    ) => Task.FromResult<ProxyLogBodyEntity?>(null);

    public Task<ProxyLogMetaEntity?> GetMetaByIdAsync(
        long metaId,
        CancellationToken ct = default
    ) => Task.FromResult<ProxyLogMetaEntity?>(null);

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
    ) => Task.FromResult<(List<ProxyLogMetaEntity>, int)>(([], 0));

    public Task CleanupAsync(
        int metaRetentionDays,
        int bodyRetentionDays,
        CancellationToken ct = default
    ) => Task.CompletedTask;

    public Task CheckpointAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<ProxyLogStatsResult> GetStatsAsync(
        int recentMinutes,
        CancellationToken ct = default
    ) => Task.FromResult(new ProxyLogStatsResult());

    public Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(
        DateTime startTime,
        CancellationToken ct = default
    ) => Task.FromResult<List<ProxyLogTrafficBucket>>([]);

    public Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(
        DateTime startTime,
        int count,
        CancellationToken ct = default
    ) => Task.FromResult<List<ProxyLogRouteIssue>>([]);

    public Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct = default) =>
        Task.FromResult(0);

    public Task<List<ProxyLogStatusBucket>> GetStatusBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        string? clusterId = null,
        CancellationToken ct = default
    ) => Task.FromResult<List<ProxyLogStatusBucket>>([]);

    public Task<List<ProxyLogSlowEndpointBucket>> GetSlowEndpointBucketsAsync(
        DateTime startTime,
        int bucketMinutes,
        double thresholdMs,
        string? clusterId = null,
        CancellationToken ct = default
    ) => Task.FromResult<List<ProxyLogSlowEndpointBucket>>([]);

    public IAsyncEnumerable<ProxyLogExportEntry> StreamForExportAsync(
        ProxyLogExportQuery query,
        CancellationToken ct = default
    ) => EmptyAsync();

    private static async IAsyncEnumerable<ProxyLogExportEntry> EmptyAsync()
    {
        await Task.CompletedTask;
        yield break;
    }
}
