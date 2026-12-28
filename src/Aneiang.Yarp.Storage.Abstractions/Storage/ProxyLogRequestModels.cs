namespace Aneiang.Yarp.Storage;

/// <summary>Minimal data recorded when a proxied request starts (before the response exists).</summary>
public sealed class ProxyLogRequestStart
{
    public DateTime StartedAt { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public string? Method { get; set; }
    public string? Path { get; set; }
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }

    /// <summary>Config version that served this request.</summary>
    public long? ConfigVersion { get; set; }

    /// <summary>Gateway instance identifier for audit correlation.</summary>
    public string? InstanceId { get; set; }

    /// <summary>Comma-separated plugin IDs bound to the matched route.</summary>
    public string? PluginChain { get; set; }
}

/// <summary>
/// Filter parameters for the history log list over proxy_logs_requests.
/// When no time range is supplied the reader applies a default 24-hour window.
/// </summary>
public sealed class ProxyLogRequestQuery
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }

    /// <summary>Exact HTTP status code filter.</summary>
    public int? StatusCode { get; set; }

    /// <summary>Derived log level filter: Information / Warning / Error.</summary>
    public string? Level { get; set; }

    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }

    /// <summary>Full-text / substring keyword over SearchText.</summary>
    public string? Keyword { get; set; }

    /// <summary>Exact request path filter (query string tolerated).</summary>
    public string? UpstreamPath { get; set; }

    /// <summary>Exact trace identifier filter.</summary>
    public string? TraceId { get; set; }

    /// <summary>Error taxonomy filter: gateway / downstream / error.</summary>
    public string? ErrorType { get; set; }

    /// <summary>Skip the cached count and query the table directly (snapshots).</summary>
    public bool BypassCountCache { get; set; }

    /// <summary>Default time window applied when StartTime is null. Default 24 hours.</summary>
    public int DefaultWindowHours { get; set; } = 24;
}

/// <summary>Distinct filter values present in the request log table, for dropdowns.</summary>
public sealed class ProxyLogFilterOptions
{
    public IReadOnlyList<string> ClusterIds { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> RouteIds { get; set; } = Array.Empty<string>();
    public IReadOnlyList<int> StatusCodes { get; set; } = Array.Empty<int>();
}
