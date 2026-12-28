namespace Aneiang.Yarp.Storage.Entities;

/// <summary>
/// One row per proxied request in proxy_logs_requests. The row is inserted when the request
/// starts (StatusCode NULL = in-flight) and updated by TraceId when the response completes.
/// This is the single indexed source for the history log list.
/// </summary>
public class ProxyLogRequestEntity
{
    public long Id { get; set; }
    public string StartedAt { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string? Method { get; set; }
    public string? Path { get; set; }
    public string? RouteId { get; set; }
    public string? ClusterId { get; set; }

    /// <summary>Null while the request is still in-flight.</summary>
    public int? StatusCode { get; set; }

    public double? ElapsedMs { get; set; }

    /// <summary>Non-null when the gateway failed to complete the forward (connect error,
    /// timeout, downstream unavailable). Null when the response came from the downstream.</summary>
    public string? GatewayError { get; set; }

    /// <summary>Resolved downstream destination URL/path for the request.</summary>
    public string? Destination { get; set; }

    public long? RequestMetaId { get; set; }
    public long? ResponseMetaId { get; set; }
    public string? SearchText { get; set; }

    /// <summary>Config version that served this request, captured at request start.</summary>
    public long? ConfigVersion { get; set; }

    /// <summary>Gateway instance identifier, for audit correlation (single-instance by default).</summary>
    public string? InstanceId { get; set; }

    /// <summary>Comma-separated plugin IDs bound to the matched route at request start.</summary>
    public string? PluginChain { get; set; }
}
