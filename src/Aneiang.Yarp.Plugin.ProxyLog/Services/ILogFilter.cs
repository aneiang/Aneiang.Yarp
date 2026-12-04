using Microsoft.AspNetCore.Http;

namespace Aneiang.Yarp.Plugin.ProxyLog.Services;

/// <summary>
/// Determines whether a request should be skipped from logging entirely
/// (Dashboard, gRPC, static files) and whether a route passes filtering rules
/// (min log level, errors-only, sampling).
/// </summary>
public interface ILogFilter
{
    /// <summary>
    /// Returns <c>true</c> if the request should be completely skipped from logging
    /// (Dashboard paths, gRPC, static files).
    /// </summary>
    bool IsSkippedRequest(HttpContext context);

    /// <summary>
    /// Returns <c>true</c> if the response passes all filtering rules
    /// (min log level, errors-only, sampling). Server errors (5xx) and requests slower
    /// than the slow-request threshold override the sampling decision so that the
    /// evidence operators need during an incident is never discarded by random sampling.
    /// </summary>
    /// <param name="context">The request, whose response status is now final.</param>
    /// <param name="routeId">Resolved route, used for per-route settings.</param>
    /// <param name="elapsedMs">Total proxy duration, used for the slow-request override.</param>
    bool ShouldLog(HttpContext context, string? routeId, double elapsedMs = 0);
}
