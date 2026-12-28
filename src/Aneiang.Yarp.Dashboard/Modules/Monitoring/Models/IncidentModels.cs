using Aneiang.Yarp.Plugin.ProxyLog.Models;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;

/// <summary>
/// One-screen incident view assembled locally from the request-summary row, its detail body,
/// nearby baseline traffic and config history. No external service is required.
/// </summary>
public sealed class IncidentTraceResponse
{
    public string TraceId { get; set; } = string.Empty;
    public DateTime? StartedAt { get; set; }
    public string? Method { get; set; }
    public string? Path { get; set; }
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }
    public int? StatusCode { get; set; }
    public double? ElapsedMs { get; set; }
    public string? GatewayError { get; set; }
    public string? Destination { get; set; }
    public string? ErrorType { get; set; }

    /// <summary>Config version captured when the request started; null on legacy rows.</summary>
    public long? ConfigVersion { get; set; }

    public long? CurrentConfigVersion { get; set; }
    public string? InstanceId { get; set; }
    public string? PluginChain { get; set; }

    public ProxyLogDetailResult? Detail { get; set; }
    public IncidentRootCause RootCause { get; set; } = new();
    public IncidentBaseline? Baseline { get; set; }
    public List<IncidentConfigChange> ConfigChanges { get; set; } = new();
    public List<IncidentSample> RelatedSamples { get; set; } = new();
}

/// <summary>Deterministic, rule-based root-cause hint with supporting evidence.</summary>
public sealed class IncidentRootCause
{
    public string Code { get; set; } = "unknown";
    public string Category { get; set; } = "unknown";
    public string Summary { get; set; } = string.Empty;
    public List<string> Evidence { get; set; } = new();
}

/// <summary>Nearby traffic baseline for the same route, used to tell spikes from normal noise.</summary>
public sealed class IncidentBaseline
{
    public string? RouteId { get; set; }
    public int WindowMinutes { get; set; } = 10;
    public int TotalCount { get; set; }
    public int ErrorCount { get; set; }
    public int GatewayErrorCount { get; set; }
    public int DownstreamErrorCount { get; set; }
    public double ErrorRate { get; set; }
    public double P95Ms { get; set; }
    public List<IncidentBucket> Destinations { get; set; } = new();
}

public sealed class IncidentBucket
{
    public string Name { get; set; } = string.Empty;
    public int Count { get; set; }
    public int ErrorCount { get; set; }
    public double ErrorRate => Count == 0 ? 0 : (double)ErrorCount / Count;
}

/// <summary>Config snapshot saved near the incident, for version correlation.</summary>
public sealed class IncidentConfigChange
{
    public string VersionId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class IncidentSample
{
    public string TraceId { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public string? Method { get; set; }
    public string? Path { get; set; }
    public int? StatusCode { get; set; }
    public double? ElapsedMs { get; set; }
    public string? GatewayError { get; set; }
    public string? Destination { get; set; }
}

/// <summary>Grouped view of simultaneous failures sharing one cause dimension.</summary>
public sealed class IncidentCorrelationResponse
{
    public string? ClusterId { get; set; }
    public string? GatewayError { get; set; }
    public int WindowMinutes { get; set; }
    public int SampleCount { get; set; }
    public List<IncidentBucket> Groups { get; set; } = new();
    public List<IncidentSample> Samples { get; set; } = new();
}
