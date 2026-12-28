using System.Text.Json.Serialization;
using Aneiang.Yarp.Plugin.ProxyLog.Models;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;

/// <summary>Request body for creating or updating a troubleshooting archive.</summary>
public class DiagnosticArchiveRequest
{
    public string? Title { get; set; }
    public string? Severity { get; set; }
    public string? Status { get; set; }
    public string? RootCause { get; set; }
    public string? Notes { get; set; }
    public string? ClusterId { get; set; }
    public string? RouteId { get; set; }
    public string? Method { get; set; }
    public string? Path { get; set; }

    /// <summary>History filter captured when the archive was created.</summary>
    public ProxyLogSearchRequest? Filter { get; set; }
}

/// <summary>One representative request kept inside the snapshot.</summary>
public class ArchiveSample
{
    [JsonPropertyName("traceId")]
    public string? TraceId { get; set; }

    [JsonPropertyName("logId")]
    public long LogId { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("clusterId")]
    public string? ClusterId { get; set; }

    [JsonPropertyName("routeId")]
    public string? RouteId { get; set; }

    [JsonPropertyName("statusCode")]
    public int? StatusCode { get; set; }

    [JsonPropertyName("elapsedMs")]
    public double? ElapsedMs { get; set; }

    [JsonPropertyName("gatewayError")]
    public string? GatewayError { get; set; }

    [JsonPropertyName("destination")]
    public string? Destination { get; set; }
}

public class ArchiveEndpointSample
{
    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }
}

/// <summary>
/// Server-computed snapshot stored with the archive. It is independent from log retention:
/// even when the raw rows expire, these counts and sample trace ids remain reviewable.
/// </summary>
public class ArchiveSnapshot
{
    [JsonPropertyName("capturedAt")]
    public DateTime CapturedAt { get; set; }

    [JsonPropertyName("totalCount")]
    public int TotalCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("gatewayErrorCount")]
    public int GatewayErrorCount { get; set; }

    [JsonPropertyName("downstreamErrorCount")]
    public int DownstreamErrorCount { get; set; }

    [JsonPropertyName("sampleCount")]
    public int SampleCount { get; set; }

    [JsonPropertyName("samples")]
    public List<ArchiveSample> Samples { get; set; } = new();

    [JsonPropertyName("topEndpoints")]
    public List<ArchiveEndpointSample> TopEndpoints { get; set; } = new();

    [JsonPropertyName("statusCodes")]
    public Dictionary<string, int> StatusCodes { get; set; } = new();
}
