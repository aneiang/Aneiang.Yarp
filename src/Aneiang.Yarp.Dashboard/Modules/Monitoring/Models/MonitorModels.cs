using System.Text.Json.Serialization;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;

/// <summary>
/// One page of a monitoring list. The server keeps the full data set; only the
/// requested slice is sent to the browser.
/// </summary>
public class PagedResult<T>
{
    [JsonPropertyName("items")]
    public List<T> Items { get; set; } = new();

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    [JsonPropertyName("totalPages")]
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(Total / (double)PageSize);
}

/// <summary>Counts shown above the endpoint monitor tables.</summary>
public class EndpointMonitorSummary
{
    [JsonPropertyName("slowCount")]
    public int SlowCount { get; set; }

    [JsonPropertyName("persistentCount")]
    public int PersistentCount { get; set; }

    [JsonPropertyName("occasionalCount")]
    public int OccasionalCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("gatewayErrorCount")]
    public int GatewayErrorCount { get; set; }
}

public class EndpointMonitorPagedResult : PagedResult<EndpointMonitorItem>
{
    [JsonPropertyName("summary")]
    public EndpointMonitorSummary Summary { get; set; } = new();
}

/// <summary>Counts shown above the service monitor table.</summary>
public class ServiceMonitorSummary
{
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("online")]
    public int Online { get; set; }

    [JsonPropertyName("offline")]
    public int Offline { get; set; }

    [JsonPropertyName("unknown")]
    public int Unknown { get; set; }

    [JsonPropertyName("offlineSegments")]
    public int OfflineSegments { get; set; }
}

public class ServiceMonitorPagedResult : PagedResult<ServiceMonitorItem>
{
    [JsonPropertyName("summary")]
    public ServiceMonitorSummary Summary { get; set; } = new();
}

/// <summary>
/// One endpoint (method + normalized path template) in the endpoint monitor list.
/// An endpoint may be served by more than one route, hence RouteIds is a list.
/// </summary>
public class EndpointMonitorItem
{
    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("clusterId")]
    public string ClusterId { get; set; } = string.Empty;

    [JsonPropertyName("clusterName")]
    public string ClusterName { get; set; } = string.Empty;

    [JsonPropertyName("routeIds")]
    public List<string> RouteIds { get; set; } = new();

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("gatewayErrorCount")]
    public int GatewayErrorCount { get; set; }

    /// <summary>Downstream 4xx/5xx responses that were not gateway failures.</summary>
    [JsonPropertyName("downstreamErrorCount")]
    public int DownstreamErrorCount { get; set; }

    /// <summary>Requests whose latency reaches the slow threshold.</summary>
    [JsonPropertyName("slowCount")]
    public int SlowCount { get; set; }

    /// <summary>Slow-request share as a percentage of all calls.</summary>
    [JsonPropertyName("slowRatio")]
    public double SlowRatio { get; set; }

    /// <summary>persistent = slow in most time buckets; occasional = isolated spikes.</summary>
    [JsonPropertyName("slowPattern")]
    public string SlowPattern { get; set; } = "occasional";

    /// <summary>Time buckets that contain at least one slow request.</summary>
    [JsonPropertyName("slowBuckets")]
    public int SlowBuckets { get; set; }

    /// <summary>Time buckets that contain traffic.</summary>
    [JsonPropertyName("activeBuckets")]
    public int ActiveBuckets { get; set; }

    [JsonPropertyName("avgLatencyMs")]
    public double AvgLatencyMs { get; set; }

    [JsonPropertyName("p50LatencyMs")]
    public double P50LatencyMs { get; set; }

    [JsonPropertyName("p95LatencyMs")]
    public double P95LatencyMs { get; set; }

    [JsonPropertyName("p99LatencyMs")]
    public double P99LatencyMs { get; set; }
}

/// <summary>
/// One point on a service availability timeline. Status: 0 = no traffic, 1 = online, 2 = offline.
/// </summary>
public class ServiceTimelinePoint
{
    [JsonPropertyName("time")]
    public DateTime Time { get; set; }

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("requests")]
    public int Requests { get; set; }

    [JsonPropertyName("gatewayErrors")]
    public int GatewayErrors { get; set; }
}

/// <summary>
/// A contiguous period where 502 count reached the offline threshold.
/// </summary>
public class ServiceOfflineSegment
{
    [JsonPropertyName("start")]
    public DateTime Start { get; set; }

    [JsonPropertyName("end")]
    public DateTime End { get; set; }

    [JsonPropertyName("max502")]
    public int Max502 { get; set; }
}

/// <summary>
/// A cluster (service) with its availability timeline for the requested window.
/// </summary>
public class ServiceMonitorItem
{
    [JsonPropertyName("clusterId")]
    public string ClusterId { get; set; } = string.Empty;

    [JsonPropertyName("clusterName")]
    public string ClusterName { get; set; } = string.Empty;

    [JsonPropertyName("endpointCount")]
    public int EndpointCount { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "unknown";

    [JsonPropertyName("lastSeen")]
    public DateTime? LastSeen { get; set; }

    [JsonPropertyName("lastOfflineStart")]
    public DateTime? LastOfflineStart { get; set; }

    [JsonPropertyName("offlineSegments")]
    public List<ServiceOfflineSegment> OfflineSegments { get; set; } = new();

    /// <summary>Total number of offline periods in the window; the list above is capped.</summary>
    [JsonPropertyName("offlineSegmentTotal")]
    public int OfflineSegmentTotal { get; set; }

    [JsonPropertyName("timeline")]
    public List<ServiceTimelinePoint> Timeline { get; set; } = new();
}
