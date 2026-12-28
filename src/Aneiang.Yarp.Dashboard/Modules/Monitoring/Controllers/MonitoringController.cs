using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Mvc;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Controllers;

/// <summary>
/// Read APIs for endpoint and service monitoring.
/// </summary>
public class MonitoringController : Controller
{
    private readonly MonitoringService _service;
    private readonly IMonitorSettingsRepository _settings;

    public MonitoringController(MonitoringService service, IMonitorSettingsRepository settings)
    {
        _service = service;
        _settings = settings;
    }

    /// <summary>Slow endpoints ranked by slow-request count and persistence.</summary>
    [HttpGet("api/monitor/endpoints/slow")]
    public async Task<IActionResult> GetSlowEndpoints(
        [FromQuery] int minutes = 60,
        [FromQuery] int thresholdMs = 0,
        [FromQuery] string? clusterId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken ct = default
    )
    {
        var settings = await _settings.GetAsync(ct);
        var threshold = thresholdMs > 0 ? thresholdMs : settings.SlowThresholdMs;
        var items = await _service.GetSlowEndpointsAsync(
            minutes,
            threshold,
            settings.BucketMinutes,
            clusterId,
            page,
            pageSize,
            ct
        );
        return Json(
            new
            {
                code = 200,
                data = items,
                thresholdMs = threshold,
            }
        );
    }

    /// <summary>Endpoints with error responses.</summary>
    [HttpGet("api/monitor/endpoints/errors")]
    public async Task<IActionResult> GetErrorEndpoints(
        [FromQuery] int minutes = 60,
        [FromQuery] string? clusterId = null,
        [FromQuery] string? errorType = null,
        [FromQuery] string? q = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken ct = default
    )
    {
        var settings = await _settings.GetAsync(ct);
        var items = await _service.GetErrorEndpointsAsync(
            minutes,
            settings.SlowThresholdMs,
            settings.BucketMinutes,
            clusterId,
            page,
            pageSize,
            ct,
            errorType,
            q
        );
        return Json(new { code = 200, data = items });
    }

    /// <summary>Services with availability timelines.</summary>
    [HttpGet("api/monitor/services")]
    public async Task<IActionResult> GetServices(
        [FromQuery] int hours = 0,
        [FromQuery] int bucketMinutes = 0,
        [FromQuery] int offline502Threshold = 0,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken ct = default
    )
    {
        var stored = await _settings.GetAsync(ct);
        var settings = new MonitorSettings
        {
            SlowThresholdMs = stored.SlowThresholdMs,
            TimelineHours = hours > 0 ? hours : stored.TimelineHours,
            BucketMinutes = bucketMinutes > 0 ? bucketMinutes : stored.BucketMinutes,
            Offline502Threshold =
                offline502Threshold > 0 ? offline502Threshold : stored.Offline502Threshold,
        };
        var items = await _service.GetServicesAsync(settings, page, pageSize, ct);
        return Json(
            new
            {
                code = 200,
                data = items,
                hours = settings.TimelineHours,
                bucketMinutes = settings.BucketMinutes,
                offline502Threshold = settings.Offline502Threshold,
            }
        );
    }

    /// <summary>Current monitor thresholds.</summary>
    [HttpGet("api/monitor/settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct) =>
        Json(new { code = 200, data = await _settings.GetAsync(ct) });

    /// <summary>Update monitor thresholds.</summary>
    [HttpPut("api/monitor/settings")]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] MonitorSettings request,
        CancellationToken ct
    )
    {
        if (request.SlowThresholdMs is < 100 or > 600000)
            return Json(new { code = 400, message = "slowThresholdMs out of range (100-600000)" });
        if (request.Offline502Threshold is < 1 or > 10000)
            return Json(new { code = 400, message = "offline502Threshold out of range (1-10000)" });
        if (request.BucketMinutes is < 1 or > 60)
            return Json(new { code = 400, message = "bucketMinutes out of range (1-60)" });
        if (request.TimelineHours is < 1 or > 72)
            return Json(new { code = 400, message = "timelineHours out of range (1-72)" });

        await _settings.SaveAsync(request, ct);
        return Json(new { code = 200, data = request });
    }
}
