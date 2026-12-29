using System.Diagnostics;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Aneiang.Yarp.Plugin.ProxyLog.Services;

/// <summary>
/// Builds and stores proxy log entries. Extracted from YarpRequestCaptureMiddleware
/// to separate log entry construction from HTTP pipeline orchestration.
/// </summary>
public interface IProxyLogCapture
{
    /// <summary>
    /// Builds and stores one ProxyResponse log entry containing the whole transaction.
    /// </summary>
    void CaptureLogEntry(
        HttpContext context,
        IReverseProxyFeature? proxyFeature,
        string upstreamPath,
        string? routeId,
        string? clusterId,
        DateTime timestamp,
        TimeSpan elapsed,
        HeaderList? requestHeaders,
        string requestBody,
        bool requestBodyTruncated,
        string? responseBodyText,
        bool responseTruncated,
        HeaderList? responseHeaders,
        string? downstreamText,
        bool downstreamTruncated
    );
}

/// <summary>
/// Default implementation that creates <see cref="LogEntry"/> records and adds them to <see cref="IProxyLogStore"/>.
/// </summary>
public sealed class ProxyLogCapture : IProxyLogCapture
{
    private readonly IProxyLogStore _store;

    public ProxyLogCapture(IProxyLogStore store)
    {
        _store = store;
    }

    public void CaptureLogEntry(
        HttpContext context,
        IReverseProxyFeature? proxyFeature,
        string upstreamPath,
        string? routeId,
        string? clusterId,
        DateTime timestamp,
        TimeSpan elapsed,
        HeaderList? requestHeaders,
        string requestBody,
        bool requestBodyTruncated,
        string? responseBodyText,
        bool responseTruncated,
        HeaderList? responseHeaders,
        string? downstreamText,
        bool downstreamTruncated
    )
    {
        var requestContext = context.Items.TryGetValue(
            ProxyLogSampleKeys.RequestContext,
            out var storedContext
        )
            ? storedContext as ProxyLogRequestContext
            : null;
        var traceId = requestContext?.TraceId
            ?? Activity.Current?.TraceId.ToString()
            ?? Guid.NewGuid().ToString("N");

        // Gateway-side failure classification: a forwarder error means the gateway could not
        // complete the call to a destination, as opposed to a response from downstream.
        var forwarderError = context.Features.Get<IForwarderErrorFeature>();
        var gatewayError = forwarderError?.Error.ToString();
        var timedOut =
            context.Features.Get<IHttpRequestTimeoutFeature>() is
            { RequestTimeoutToken.IsCancellationRequested: true };
        if (timedOut)
            gatewayError ??= "RequestTimedOut";

        var statusCode = context.Response.StatusCode;
        // The outer timeout middleware rewrites YARP's 400-on-cancel into a 504; log the
        // status the caller actually receives.
        if (timedOut && statusCode == StatusCodes.Status400BadRequest)
            statusCode = StatusCodes.Status504GatewayTimeout;

        // One entry per proxied request: it carries the request-side fields as well as
        // the response so the live panel, history list and detail view all describe the
        // same single transaction (TraceId ties the in-flight summary row to it).
        var downstreamUrl = ProxyLogBodyReader.GetDownstreamUrl(context)
            ?? BuildDownstreamUrl(proxyFeature, context.Request);
        var downstreamMethod = ProxyLogBodyReader.GetDownstreamMethod(context);

        double? captureMs = null;
        double? proxyMs = null;
        if (requestContext is { CaptureEndTimestamp: > 0 } ctx)
        {
            captureMs = Stopwatch
                .GetElapsedTime(ctx.StartTimestamp, ctx.CaptureEndTimestamp)
                .TotalMilliseconds;
            if (ctx.ProxyEndTimestamp > 0)
                proxyMs = Stopwatch
                    .GetElapsedTime(ctx.CaptureEndTimestamp, ctx.ProxyEndTimestamp)
                    .TotalMilliseconds;
        }

        _store.Add(
            new LogEntry
            {
                Timestamp = DateTime.Now,
                EventType = LogEventType.ProxyResponse,
                Level = ProxyLogBodyReader.GetLogLevel(statusCode),
                Message = null,
                TraceId = traceId,
                RouteId = routeId,
                ClusterId = clusterId,
                Method = context.Request.Method,
                UpstreamPath = upstreamPath,
                DownstreamUrl = downstreamUrl,
                Destination = downstreamUrl,
                DownstreamMethod = downstreamMethod,
                DownstreamBody = downstreamText,
                DownstreamBodyTruncated = downstreamTruncated,
                RequestBody = requestBody,
                RequestBodyTruncated = requestBodyTruncated,
                RequestHeaders = requestHeaders,
                StatusCode = statusCode,
                ElapsedMs = elapsed.TotalMilliseconds,
                ResponseHeaders = responseHeaders,
                ResponseBody = responseBodyText,
                ResponseBodyTruncated = responseTruncated,
                GatewayError = gatewayError,
                ConfigVersion = requestContext?.ConfigVersion,
                InstanceId = requestContext?.InstanceId,
                PluginChain = requestContext?.PluginChain,
                StartedAt = requestContext?.StartedAt.ToString("O"),
                CaptureMs = captureMs,
                ProxyMs = proxyMs,
            }
        );
    }

    private static string? BuildDownstreamUrl(IReverseProxyFeature? proxy, HttpRequest request)
    {
        if (proxy?.ProxiedDestination?.Model?.Config?.Address is not { } baseUrl)
            return null;

        baseUrl = baseUrl.TrimEnd('/');
        var originalPath = request.Path.Value ?? "/";
        var downstreamPath = originalPath;
        var matchPath = proxy.Route?.Config?.Match?.Path;

        var catchAllValue = ExtractCatchAllValue(originalPath, matchPath);

        var transforms = proxy.Route?.Config?.Transforms;
        if (transforms != null)
        {
            foreach (var tf in transforms)
            {
                if (
                    tf.TryGetValue("PathRemovePrefix", out var prefix)
                    && !string.IsNullOrEmpty(prefix)
                )
                {
                    if (downstreamPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        downstreamPath = downstreamPath[prefix.Length..];
                        if (downstreamPath.Length == 0)
                            downstreamPath = "/";
                    }
                }
                else if (
                    tf.TryGetValue("PathPrefix", out var pathPrefix)
                    && !string.IsNullOrEmpty(pathPrefix)
                )
                {
                    downstreamPath = pathPrefix + downstreamPath;
                }

                string? pathPattern;
                if (tf.TryGetValue("PathSet", out var set) && !string.IsNullOrEmpty(set))
                    pathPattern = set;
                else if (tf.TryGetValue("PathPattern", out var pp) && !string.IsNullOrEmpty(pp))
                    pathPattern = pp;
                else
                    pathPattern = null;

                if (pathPattern != null)
                {
                    if (catchAllValue != null && pathPattern.Contains("{**catch-all}"))
                        downstreamPath = pathPattern.Replace("{**catch-all}", catchAllValue);
                    else
                        downstreamPath = pathPattern;
                }
            }
        }

        return baseUrl + downstreamPath + request.QueryString;
    }

    private static string? ExtractCatchAllValue(string requestPath, string? matchPath)
    {
        if (string.IsNullOrEmpty(matchPath))
            return null;

        var idx = matchPath.IndexOf("{**", StringComparison.Ordinal);
        if (idx < 0)
            return null;

        var prefix = matchPath[..idx];
        if (requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return requestPath[prefix.Length..].TrimStart('/');

        return null;
    }
}
