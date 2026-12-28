namespace Aneiang.Yarp.Plugin.ProxyLog.Models;

/// <summary>
/// Search/filter parameters for querying historical proxy logs from SQLite.
/// Used by the /api/logs/history endpoint for paginated log retrieval.
/// </summary>
public class ProxyLogSearchRequest
{
    /// <summary>Page number (1-based). Default: 1.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Number of items per page. Default: 50, max: 200.</summary>
    public int PageSize { get; set; } = 50;

    /// <summary>Filter by route ID (exact match).</summary>
    public string? RouteId { get; set; }

    /// <summary>Filter by cluster ID (exact match).</summary>
    public string? ClusterId { get; set; }

    /// <summary>Filter by log level: Debug, Information, Warning, Error, Critical.</summary>
    public string? Level { get; set; }

    /// <summary>Exact HTTP status code filter (dropdown).</summary>
    public int? StatusCode { get; set; }

    /// <summary>
    /// Time window (hours) applied when <see cref="StartTime"/> is not given.
    /// The history query defaults to the last 24 hours; the UI may ask for 7 days etc.
    /// </summary>
    public int WindowHours { get; set; } = 24;

    /// <summary>Minimum status code filter (e.g. 400 for errors). Legacy range filter.</summary>
    public int? StatusCodeMin { get; set; }

    /// <summary>Maximum status code filter.</summary>
    public int? StatusCodeMax { get; set; }

    /// <summary>Start time for time range filter (ISO 8601). Overrides WindowHours.</summary>
    public DateTime? StartTime { get; set; }

    /// <summary>End time for time range filter (ISO 8601).</summary>
    public DateTime? EndTime { get; set; }

    /// <summary>Keyword search in upstream path and message (LIKE pattern).</summary>
    public string? Keyword { get; set; }

    /// <summary>Filter by event type: ProxyRequest or ProxyResponse.</summary>
    public string? EventType { get; set; }

    /// <summary>Filter by exact upstream path (query string excluded).</summary>
    public string? UpstreamPath { get; set; }

    /// <summary>Filter by exact trace identifier - one-click request correlation.</summary>
    public string? TraceId { get; set; }

    /// <summary>
    /// Error taxonomy filter: gateway (502/504 or GatewayError present), downstream
    /// (non-gateway 4xx/5xx) or error (any error). Shared by monitor deep links.
    /// </summary>
    public string? ErrorType { get; set; }

    /// <summary>
    /// Skip the 10-second count cache. Used by archive snapshots, which must reflect the
    /// table as of capture time instead of a slightly stale cached total.
    /// </summary>
    public bool FreshCount { get; set; }
}
