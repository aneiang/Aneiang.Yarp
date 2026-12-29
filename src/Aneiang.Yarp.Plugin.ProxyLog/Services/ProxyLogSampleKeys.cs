namespace Aneiang.Yarp.Plugin.ProxyLog.Services;

/// <summary>
/// Keys used to carry per-request sampling decisions between the capture phases.
/// The decision is made once at request start (so body capture can be skipped cheaply)
/// and reused after the response, where server errors may override it.
/// </summary>
internal static class ProxyLogSampleKeys
{
    internal const string Sampled = "__aneiang_proxy_log_sampled";

    /// <summary>
    /// Per-request capture context decided at request start. Kept in HttpContext.Items so the
    /// proxy hot path performs no database I/O; the context is attached to the completed log
    /// entry and persisted with the normal async batch.
    /// </summary>
    internal const string RequestContext = "__aneiang_proxy_log_request_context";

    /// <summary>
    /// A request slower than this is retained regardless of the sampling decision —
    /// slow calls are exactly what operators need to diagnose and are rare enough
    /// that keeping them cannot skew storage volume.
    /// </summary>
    internal const double SlowRequestForceCaptureMs = 1000d;
}

/// <summary>
/// Per-request context captured at proxy entry, attached to the completed
/// <see cref="Models.LogEntry"/> so incident correlation fields survive without a
/// synchronous in-flight SQLite insert. Stage timestamps are filled in as the request
/// progresses to separate gateway-side capture overhead from downstream latency.
/// </summary>
internal sealed class ProxyLogRequestContext
{
    public ProxyLogRequestContext(
        string traceId,
        DateTime startedAt,
        long? configVersion,
        string? instanceId,
        string? pluginChain,
        long startTimestamp
    )
    {
        TraceId = traceId;
        StartedAt = startedAt;
        ConfigVersion = configVersion;
        InstanceId = instanceId;
        PluginChain = pluginChain;
        StartTimestamp = startTimestamp;
    }

    public string TraceId { get; }
    public DateTime StartedAt { get; }
    public long? ConfigVersion { get; }
    public string? InstanceId { get; }
    public string? PluginChain { get; }
    public long StartTimestamp { get; }
    public long CaptureEndTimestamp { get; set; }
    public long ProxyEndTimestamp { get; set; }
}
