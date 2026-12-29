using System.Collections.Concurrent;
using System.Diagnostics;
using Aneiang.Yarp.Infrastructure.Performance;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Plugins;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
using Yarp.ReverseProxy.Model;

namespace Aneiang.Yarp.Plugin.ProxyLog;

/// <summary>
/// Captures incoming proxy request/response details before YARP processes the request.
/// Thin orchestrator that delegates to:
/// - <see cref="ILogFilter"/> for skip/filter/sampling decisions
/// - <see cref="ProxyLogBodyReader"/> for body buffering and content-type checks
/// - <see cref="IProxyLogCapture"/> for log entry construction and storage
/// - <see cref="LockFreeStatistics"/> for real-time statistics
/// </summary>
public sealed class YarpRequestCaptureMiddleware
{
    private static readonly string InstanceId = Environment.MachineName;

    private readonly RequestDelegate _next;
    private readonly ILogFilter _filter;
    private readonly IProxyLogCapture _capture;
    private readonly ILogSanitizer _sanitizer;
    private readonly RecyclableMemoryStreamManager _memoryStreamManager;
    private readonly LockFreeStatistics _statistics;
    private readonly ProxyLogRuntimeSettings _runtimeSettings;
    private readonly GatewayPluginExecutionPlanProvider _executionPlans;

    // Per-route plugin chain strings are immutable for a given config snapshot version.
    // Caching them avoids allocating a List<string> and joining names on every proxied request.
    private readonly ConcurrentDictionary<string, string?> _pluginChains = new(
        StringComparer.Ordinal
    );
    private long _pluginChainSnapshotVersion = -1;

    public YarpRequestCaptureMiddleware(
        RequestDelegate next,
        ILogFilter filter,
        IProxyLogCapture capture,
        ILogSanitizer sanitizer,
        RecyclableMemoryStreamManager memoryStreamManager,
        LockFreeStatistics statistics,
        ProxyLogRuntimeSettings runtimeSettings,
        GatewayPluginExecutionPlanProvider executionPlans
    )
    {
        _next = next;
        _filter = filter;
        _capture = capture;
        _sanitizer = sanitizer;
        _memoryStreamManager = memoryStreamManager;
        _statistics = statistics;
        _runtimeSettings = runtimeSettings;
        _executionPlans = executionPlans;
    }

    /// <summary>
    /// Captures request/response info. Skips Dashboard paths, gRPC, static files.
    /// Log entries are added only after ShouldLog passes (P0 fix: sampling/filtering effective).
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // RouteModel endpoint metadata is populated by endpoint routing before the YARP proxy pipeline runs.
        var routeModel = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>();
        var routeId = routeModel?.Config.RouteId;
        var defaults = _runtimeSettings.Current;
        if (
            !RouteProxyLogSettingsResolver.TryResolve(
                _executionPlans.Current,
                routeId,
                defaults,
                out var settings
            ) || _filter.IsSkippedRequest(context)
        )
        {
            await _next(context);
            return;
        }

        // Decide sampling once, up front. An unsampled request skips the expensive body
        // buffering and sanitization now; the same decision is reused after the response.
        // 5xx and slow requests are forced back in by ILogFilter.ShouldLog at that point.
        var sampled =
            !settings.SamplingEnabled || Random.Shared.NextDouble() <= settings.SamplingRate;
        context.Items[ProxyLogSampleKeys.Sampled] = sampled;

        // ── Phase 1: Capture request data (before _next) ──
        var timestamp = DateTime.Now;
        var startTimestamp = Stopwatch.GetTimestamp();
        var upstreamPath = context.Request.Path + context.Request.QueryString.Value;

        // Decide the trace id once and carry incident-correlation fields in HttpContext.Items.
        // No SQLite write happens on the proxy hot path: the completed log entry carries these
        // fields and the async persistence batch writes the summary row in one transaction.
        var traceId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
        var plan = _executionPlans.Current;
        var requestContext = new ProxyLogRequestContext(
            traceId,
            timestamp,
            plan.SnapshotVersion,
            InstanceId,
            GetPluginChain(plan, routeId),
            startTimestamp
        );
        context.Items[ProxyLogSampleKeys.RequestContext] = requestContext;

        var captureRequestBody =
            sampled
            && settings.RequestBodyCaptureEnabled
            && ProxyLogBodyReader.IsRequestBodyCaptureSafe(context.Request);
        var requestBody = captureRequestBody
            ? await ProxyLogBodyReader.ReadRequestBodyAsync(
                context.Request,
                settings.MaxBodyBufferBytes
            )
            : string.Empty;

        string? requestText = null;
        var requestTruncated = false;
        if (sampled)
        {
            // Unsampled requests skip sanitization and truncation completely.
            var sanitizedRequestBody = _sanitizer.SanitizeBody(
                requestBody,
                context.Request.ContentType
            );
            requestText = TruncateText(
                sanitizedRequestBody,
                settings.MaxBodyLength,
                out requestTruncated
            );
        }

        // ── Phase 2: Set up response body capture ──
        TeeResponseCaptureStream? responseBodyStream = null;
        Stream? originalBody = null;
        Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature? originalBodyFeature = null;

        if (sampled && settings.ResponseBodyCaptureEnabled)
        {
            responseBodyStream = ProxyLogBodyReader.SetupResponseCapture(
                context,
                settings.MaxBodyBufferBytes,
                _memoryStreamManager,
                out originalBody,
                out originalBodyFeature
            );
        }

        requestContext.CaptureEndTimestamp = Stopwatch.GetTimestamp();
        try
        {
            // ── Phase 3: Process request through YARP pipeline ──
            await _next(context);
            requestContext.ProxyEndTimestamp = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp);

            // ── Phase 4: ShouldLog check ──
            var proxyFeature = context.Features.Get<IReverseProxyFeature>();
            routeId ??= proxyFeature?.Route?.Config?.RouteId;
            var clusterId = proxyFeature?.Route?.Config?.ClusterId;

            // Real-time statistics cover every proxied request, not just sampled ones —
            // they feed the capacity panel and must not follow the logging sample rate.
            _statistics.RecordRequest(
                context.Response.StatusCode,
                (long)(elapsed.TotalMilliseconds * 1000),
                routeId != null ? routeId.GetHashCode() : 0,
                clusterId != null ? clusterId.GetHashCode() : 0
            );

            var elapsedMs = elapsed.TotalMilliseconds;
            if (!_filter.ShouldLog(context, routeId, elapsedMs))
                return;

            // ── Phase 5: Process response data ──
            var responseBodyText =
                responseBodyStream != null
                && ProxyLogBodyReader.IsResponseBodyCaptureSafe(context.Response)
                    ? await ProxyLogBodyReader.ReadStreamAsync(
                        responseBodyStream.CapturedBody,
                        settings.MaxBodyBufferBytes,
                        context.Response.ContentType,
                        context.Response.Headers["Content-Encoding"].ToString()
                    )
                    : string.Empty;

            // The current pipeline does not mutate request bodies after this middleware.
            // Reuse the captured body instead of buffering the YARP HttpContent a second time.
            var downstreamText = requestText;
            var downstreamTruncated = requestTruncated;

            var sanitizedResponseBody = _sanitizer.SanitizeBody(
                responseBodyText,
                context.Response.ContentType
            );
            var responseText = TruncateText(
                sanitizedResponseBody,
                settings.MaxBodyLength,
                out var responseTruncated
            );
            var requestHeaders = settings.CaptureRequestHeaders
                ? _sanitizer.SanitizeHeaders(context.Request.Headers)
                : new HeaderList();
            var responseHeaders = settings.CaptureResponseHeaders
                ? _sanitizer.SanitizeHeaders(context.Response.Headers)
                : new HeaderList();

            // ── Phase 6: Build and store log entries ──
            _capture.CaptureLogEntry(
                context,
                proxyFeature,
                upstreamPath,
                routeId,
                clusterId,
                timestamp,
                elapsed,
                requestHeaders,
                requestText ?? string.Empty,
                requestTruncated,
                responseText,
                responseTruncated,
                responseHeaders,
                downstreamText,
                downstreamTruncated
            );
        }
        finally
        {
            if (responseBodyStream != null)
            {
                ProxyLogBodyReader.RestoreResponseStream(
                    originalBody!,
                    originalBodyFeature!,
                    context
                );
                await responseBodyStream.DisposeAsync();
            }
        }
    }

    private string? GetPluginChain(GatewayPluginExecutionPlan plan, string? routeId)
    {
        if (string.IsNullOrEmpty(routeId))
            return null;

        if (Volatile.Read(ref _pluginChainSnapshotVersion) != plan.SnapshotVersion)
        {
            _pluginChains.Clear();
            Volatile.Write(ref _pluginChainSnapshotVersion, plan.SnapshotVersion);
        }

        return _pluginChains.GetOrAdd(routeId, static (id, p) => BuildPluginChain(p, id), plan);
    }

    private static string? BuildPluginChain(GatewayPluginExecutionPlan plan, string routeId)
    {
        var names = new List<string>(8);
        void Add(bool present, string name)
        {
            if (present)
                names.Add(name);
        }
        Add(plan.WafByRoute.ContainsKey(routeId), "waf");
        Add(plan.RetryByRoute.ContainsKey(routeId), "retry");
        Add(plan.RateLimitByRoute.ContainsKey(routeId), "rate-limit");
        Add(plan.ProxyLogByRoute.ContainsKey(routeId), "proxy-log");
        Add(plan.ResponseCacheByRoute.ContainsKey(routeId), "cache");
        Add(plan.TrafficMetricsByRoute.ContainsKey(routeId), "metrics");
        Add(plan.CompressionByRoute.ContainsKey(routeId), "compression");
        Add(plan.FaultInjectionByRoute.ContainsKey(routeId), "fault-injection");
        return names.Count == 0 ? null : string.Join(',', names);
    }

    private static string? TruncateText(string? text, int maxLength, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text;

        truncated = true;
        return text[..maxLength] + "\n... [TRUNCATED]";
    }
}
