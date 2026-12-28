using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Microsoft.AspNetCore.Mvc;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Controllers;

/// <summary>
/// One-screen incident view endpoints. All analysis is local and deterministic, so the view
/// works identically with or without an external AI endpoint.
/// </summary>
public class IncidentController : Controller
{
    private readonly IncidentTimelineService _incidents;

    public IncidentController(IncidentTimelineService incidents) => _incidents = incidents;

    [HttpGet("api/incidents/trace/{traceId}")]
    public async Task<IActionResult> Trace(string traceId, CancellationToken ct)
    {
        var data = await _incidents.GetTraceAsync(traceId, ct);
        return Json(
            data == null
                ? new { code = 404, message = "Trace not found" }
                : (object)new { code = 200, data }
        );
    }

    [HttpGet("api/incidents/{routeId}/context")]
    public async Task<IActionResult> Context(
        string routeId,
        [FromQuery] DateTime? at,
        [FromQuery] int windowMinutes = 10,
        CancellationToken ct = default
    )
    {
        var data = await _incidents.GetRouteContextAsync(routeId, at, windowMinutes, ct);
        return Json(new { code = 200, data });
    }

    [HttpGet("api/incidents/correlation")]
    public async Task<IActionResult> Correlation(
        [FromQuery] string? clusterId,
        [FromQuery] string? gatewayError,
        [FromQuery] int windowMinutes = 10,
        CancellationToken ct = default
    )
    {
        var data = await _incidents.GetCorrelationAsync(clusterId, gatewayError, windowMinutes, ct);
        return Json(new { code = 200, data });
    }
}
