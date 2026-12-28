using System.Text.Json;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Plugin.ProxyLog.Services;

/// <summary>
/// Implementation of dashboard log query service.
/// Supports both in-memory real-time queries and SQLite historical queries.
/// Real-time: reads from ProxyLogStore ring buffer (max 64 entries).
/// Historical: reads the indexed proxy_logs_requests summary table (single scan per page,
/// FTS5 keyword lookup, cached count, bounded time window).
/// Detail: reads legacy proxy_logs_meta + proxy_logs_body (single row, large fields).
/// </summary>
public sealed class DashboardLogQueryService : IDashboardLogQueryService
{
    private readonly ProxyLogStore _logStore;
    private readonly IProxyLogRepository _logRepository;
    private readonly ProxyLogPluginOptions _options;

    public DashboardLogQueryService(
        ProxyLogStore logStore,
        IProxyLogRepository logRepository,
        IOptions<ProxyLogPluginOptions> options
    )
    {
        _logStore = logStore;
        _logRepository = logRepository;
        _options = options.Value;
    }

    /// <inheritdoc />
    public ProxyLogStoreSnapshot GetLogs(int count = 100)
    {
        return _logStore.GetRecent(count);
    }

    /// <inheritdoc />
    public ProxyLogStoreSnapshot GetLogsPage(int page = 1, int pageSize = 100)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, Math.Max(1, _options.LogBufferCapacity));

        var snapshot = _logStore.GetRecent(_options.LogBufferCapacity);
        var total = snapshot.BufferSize;
        snapshot.Entries = snapshot.Entries.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        snapshot.Page = page;
        snapshot.PageSize = pageSize;
        snapshot.Total = total;
        snapshot.TotalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize);
        return snapshot;
    }

    /// <inheritdoc />
    public void ClearLogs()
    {
        _logStore.Clear();
    }

    /// <inheritdoc />
    public async Task<ProxyLogSearchResult> GetHistoryLogsAsync(
        ProxyLogSearchRequest request,
        CancellationToken ct = default
    )
    {
        if (!_options.LogPersistenceEnabled)
            return new ProxyLogSearchResult
            {
                Items = new(),
                TotalCount = 0,
                Page = request.Page,
                PageSize = request.PageSize,
                HasMore = false,
            };

        // The history list reads the single request-summary table: one indexed scan per
        // page, FTS5 keyword lookup, cached count and a bounded time window. Legacy
        // meta/body stay only for detail retrieval and aggregation queries.
        int? statusCode = request.StatusCode;
        if (
            !statusCode.HasValue
            && request.StatusCodeMin.HasValue
            && request.StatusCodeMin == request.StatusCodeMax
        )
            statusCode = request.StatusCodeMin;

        var query = new ProxyLogRequestQuery
        {
            Page = request.Page,
            PageSize = request.PageSize,
            RouteId = request.RouteId,
            ClusterId = request.ClusterId,
            StatusCode = statusCode,
            Level = request.Level,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            Keyword = request.Keyword,
            UpstreamPath = request.UpstreamPath,
            TraceId = request.TraceId,
            ErrorType = ProxyLogErrorClassifier.NormalizeFilter(request.ErrorType),
            BypassCountCache = request.FreshCount,
            DefaultWindowHours = request.WindowHours > 0 ? request.WindowHours : 24,
        };

        var (items, totalCount) = await _logRepository.SearchRequestsAsync(query, ct);

        var metaItems = items.Select(MapToMetaItem).ToList();
        var totalPages =
            totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)request.PageSize);

        return new ProxyLogSearchResult
        {
            Items = metaItems,
            TotalCount = totalCount,
            Page = request.Page,
            PageSize = request.PageSize,
            HasMore = request.Page < totalPages,
        };
    }

    /// <inheritdoc />
    public async Task<ProxyLogFilterOptions> GetHistoryFilterOptionsAsync(
        CancellationToken ct = default
    )
    {
        if (!_options.LogPersistenceEnabled)
            return new ProxyLogFilterOptions();
        return await _logRepository.GetRequestFilterOptionsAsync(ct);
    }

    /// <inheritdoc />
    public async Task<ProxyLogDetailResult?> GetLogDetailAsync(
        long metaId,
        CancellationToken ct = default
    )
    {
        if (!_options.LogPersistenceEnabled)
            return null;

        var meta = await _logRepository.GetMetaByIdAsync(metaId, ct);
        if (meta == null)
            return null;

        var body = await _logRepository.GetBodyByMetaIdAsync(metaId, ct);

        return new ProxyLogDetailResult
        {
            Id = meta.Id,
            Timestamp = DateTime.Parse(meta.Timestamp),
            EventType = meta.EventType,
            Level = meta.Level,
            RouteId = meta.RouteId,
            ClusterId = meta.ClusterId,
            Method = meta.Method,
            UpstreamPath = meta.UpstreamPath,
            StatusCode = meta.StatusCode,
            ElapsedMs = meta.ElapsedMs,
            TraceId = meta.TraceId,
            HasRequestBody = meta.HasRequestBody != 0,
            HasResponseBody = meta.HasResponseBody != 0,
            DownstreamUrl = meta.DownstreamUrl,
            GatewayError = meta.GatewayError,
            Destination = meta.Destination,
            // Body fields
            Message = body?.Message,
            RequestBody = body?.RequestBody,
            ResponseBody = body?.ResponseBody,
            RequestHeaders = DeserializeHeaders(body?.RequestHeaders),
            ResponseHeaders = DeserializeHeaders(body?.ResponseHeaders),
            DownstreamBody = body?.DownstreamBody,
            Exception = body?.Exception,
        };
    }

    private static ProxyLogMetaItem MapToMetaItem(ProxyLogMetaEntity meta) =>
        new()
        {
            Id = meta.Id,
            Timestamp = DateTime.Parse(meta.Timestamp),
            EventType = meta.EventType,
            Level = meta.Level,
            RouteId = meta.RouteId,
            ClusterId = meta.ClusterId,
            Method = meta.Method,
            UpstreamPath = meta.UpstreamPath,
            StatusCode = meta.StatusCode,
            ElapsedMs = meta.ElapsedMs,
            TraceId = meta.TraceId,
            HasRequestBody = meta.HasRequestBody != 0,
            HasResponseBody = meta.HasResponseBody != 0,
            DownstreamUrl = meta.DownstreamUrl,
            GatewayError = meta.GatewayError,
            Destination = meta.Destination,
        };

    /// <summary>
    /// Map a request-summary row to the list item shape. The detail endpoint resolves
    /// proxy_logs_meta by id, so the response meta id is used as the item id when present.
    /// </summary>
    private static ProxyLogMetaItem MapToMetaItem(ProxyLogRequestEntity row)
    {
        var level =
            row.StatusCode is null ? "Information"
            : row.StatusCode >= 500 ? "Error"
            : row.StatusCode >= 400 ? "Warning"
            : "Information";

        return new ProxyLogMetaItem
        {
            Id = row.ResponseMetaId ?? 0,
            Timestamp = DateTime.TryParse(row.StartedAt, out var startedAt)
                ? startedAt
                : DateTime.MinValue,
            // One row represents the whole request/response pair, not a response-only log.
            EventType = "ProxyTransaction",
            Level = level,
            RouteId = row.RouteId,
            ClusterId = row.ClusterId,
            Method = row.Method,
            UpstreamPath = row.Path,
            StatusCode = row.StatusCode,
            ElapsedMs = row.ElapsedMs,
            TraceId = row.TraceId,
            HasRequestBody = row.RequestMetaId.HasValue,
            HasResponseBody = row.ResponseMetaId.HasValue,
            GatewayError = row.GatewayError,
            Destination = row.Destination,
        };
    }

    private static HeaderList? DeserializeHeaders(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<HeaderList>(json);
        }
        catch
        {
            return null;
        }
    }
}
