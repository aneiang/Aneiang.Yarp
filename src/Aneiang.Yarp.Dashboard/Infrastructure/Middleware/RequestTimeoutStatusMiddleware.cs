using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Middleware;

/// <summary>
/// Rewrites YARP's 400 response for a route timeout into 504 Gateway Timeout.
/// </summary>
/// <remarks>
/// Route <c>Timeout</c> / <c>TimeoutPolicy</c> are enforced by the ASP.NET Core request
/// timeouts middleware, which cancels <see cref="HttpContext.RequestAborted"/>. YARP reports
/// that cancellation as <c>ForwarderError.RequestCanceled</c> and maps it to
/// <c>400 Bad Request</c> because it cannot tell it apart from a client disconnect
/// (dotnet/yarp#2662). The timeout feature token tells us which one it was, so a request that
/// timed out and has not started its response is surfaced as a proper gateway timeout.
/// Must be mounted inside (after) <c>UseRequestTimeouts()</c>.
/// </remarks>
public sealed class RequestTimeoutStatusMiddleware
{
    private readonly RequestDelegate _next;

    public RequestTimeoutStatusMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context);

        if (
            !context.Response.HasStarted
            && context.Response.StatusCode == StatusCodes.Status400BadRequest
            && context.Features.Get<IHttpRequestTimeoutFeature>() is { } timeoutFeature
            && timeoutFeature.RequestTimeoutToken.IsCancellationRequested
        )
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
        }
    }
}
