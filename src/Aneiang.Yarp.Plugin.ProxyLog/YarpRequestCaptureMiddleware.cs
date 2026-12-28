using System.Diagnostics;
using Aneiang.Yarp.Infrastructure.Performance;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Plugins;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    private readonly IProxyLogRepository _repository;
    private readonly ILogger<YarpRequestCaptureMiddleware> _logger;

    public YarpRequestCaptureMiddleware(
        RequestDelegate next,
        ILogFilter filter,
        IProxyLogCapture capture,
        ILogSanitizer sanitizer,
        RecyclableMemoryStreamManager memoryStreamManager,
        LockFreeStatistics statistics,
        ProxyLogRuntimeSettings runtimeSettings,
        GatewayPluginExecutionPlanProvider executionPlans,
        IProxyLogRepository repository,
        ILogger<YarpRequestCaptureMiddleware> logger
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
        _repository = repository;
        _logger = logger;
    }

    /// <summary>
    /// Captures request/response info. Skips Dashboard paths, gRPC, static files.
    /// Log entries are added only after ShouldLog passes (P0 fix: sampling/filtering effective).
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        // RouteModel endpoint metadata is populated by endpoint routing before the YARP proxy pipeline runs.
        var routeId = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config.RouteId;
        var defaults = _runtimeSettings.Current;
        if (
            !RouteProxyLogSettingsResolver.TryResolve(
                _executionPlans.Current,
                routeId,
                defaults,
                out var settings
            )
            || _filter.IsSkippedRequest(context)
        )
        {
            await _next(context);
            return;
        }

        // Decide sampling once, up front. An unsampled request skips the expensive body
        // buffering and sanitization now; the same decision is reused after the response.
        // 5xx and slow requests are forced back in by ILogFilter.ShouldLog at that point.
        var sampled = !settings.SamplingEnabled || Random.Shared.NextDouble() <= settings.SamplingRate;
        context.Items[ProxyLogSampleKeys.Sampled] = sampled;

        // ── Phase 1: Capture request data (before _next) ──
        var timestamp = DateTime.Now;
        var startTimestamp = Stopwatch.GetTimestamp();
        var upstreamPath = context.Request.Path + context.Request.QueryString.Value;

        // Decide the trace id once so the in-flight summary row and the completed log
        // entry (written after YARP has run) refer to the same request.
        var traceId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
        context.Items[ProxyLogSampleKeys.TraceId] = traceId;
        var tracked = defaults.PersistenceEnabled;
        if (tracked)
        {
            var plan = _executionPlans.Current;
            await TryRecordRequestStartedAsync(
                new ProxyLogRequestStart
                {
                    StartedAt = timestamp,
                    TraceId = traceId,
                    Method = context.Request.Method,
                    Path = upstreamPath,
                    RouteId = routeId,
                    ClusterId = context.GetEndpoint()
                        ?.Metadata.GetMetadata<RouteModel>()
                        ?.Config
                        ?.ClusterId,
                    ConfigVersion = plan.SnapshotVersion,
                    InstanceId = InstanceId,
                    PluginChain = BuildPluginChain(plan, routeId),
                }
            );
        }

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

        var sanitizedRequestBody = _sanitizer.SanitizeBody(
            requestBody,
            context.Request.ContentType
        );
        var requestText = TruncateText(
            sanitizedRequestBody,
            settings.MaxBodyLength,
            out var requestTruncated
        );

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

        try
        {
            // ── Phase 3: Process request through YARP pipeline ──
            await _next(context);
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
            {
                // Sampling decided not to keep this request: drop the in-flight summary row
                // so it cannot linger forever as "request in progress".
                if (tracked)
                    await TryDiscardRequestStartedAsync(traceId);
                return;
            }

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

    private async Task TryRecordRequestStartedAsync(ProxyLogRequestStart start)
    {
        try
        {
            await _repository.RecordRequestStartedAsync(start, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Logging must never break proxying; the completion write still inserts the
            // summary row when no in-flight row exists.
            _logger.LogDebug(
                ex,
                "Failed to record in-flight request row for trace {TraceId}",
                start.TraceId
            );
        }
    }

    private async Task TryDiscardRequestStartedAsync(string traceId)
    {
        try
        {
            await _repository.DiscardRequestStartedAsync(traceId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Failed to discard in-flight request row for trace {TraceId}",
                traceId
            );
        }
    }

    private static string? BuildPluginChain(GatewayPluginExecutionPlan plan, string? routeId)
    {
        if (string.IsNullOrEmpty(routeId))
            return null;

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
