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
    /// A request slower than this is retained regardless of the sampling decision —
    /// slow calls are exactly what operators need to diagnose and are rare enough
    /// that keeping them cannot skew storage volume.
    /// </summary>
    internal const double SlowRequestForceCaptureMs = 1000d;
}
