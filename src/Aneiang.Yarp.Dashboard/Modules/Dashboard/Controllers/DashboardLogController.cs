using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Export;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Models;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;

/// <summary>
/// Proxy log query, history, detail, and settings endpoints.
/// </summary>
public class DashboardLogController : Controller
{
    private readonly IDashboardLogQueryService _logQuery;
    private readonly IProxyLogPersistenceService _persistenceService;
    private readonly LogSettingsService _logSettings;
    private readonly ILogExportService _exportService;
    private readonly DashboardOptions _options;

    public DashboardLogController(
        IDashboardLogQueryService logQuery,
        IProxyLogPersistenceService persistenceService,
        LogSettingsService logSettings,
        ILogExportService exportService,
        IOptions<DashboardOptions> dashboardOptions
    )
    {
        _logQuery = logQuery;
        _persistenceService = persistenceService;
        _logSettings = logSettings;
        _exportService = exportService;
        _options = dashboardOptions.Value;
    }

    /// <summary>Recent YARP proxy logs.</summary>
    [HttpGet("api/logs")]
    public IActionResult GetLogs(
        [FromQuery] int count = 100,
        [FromQuery] int? page = null,
        [FromQuery] int? pageSize = null
    )
    {
        var snapshot =
            page.HasValue || pageSize.HasValue
                ? _logQuery.GetLogsPage(page ?? 1, pageSize ?? count)
                : _logQuery.GetLogs(count);
        return Json(new { code = 200, data = snapshot });
    }

    /// <summary>Clear all logs.</summary>
    [HttpDelete("api/logs")]
    public IActionResult ClearLogs()
    {
        _logQuery.ClearLogs();
        return Json(new { code = 200, message = "Logs cleared" });
    }

    /// <summary>Historical log metadata from SQLite (paginated, filtered).</summary>
    [HttpGet("api/logs/history")]
    public async Task<IActionResult> GetLogHistory(
        [FromQuery] ProxyLogSearchRequest request,
        CancellationToken ct
    )
    {
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return Json(
                new
                {
                    code = 200,
                    data = new ProxyLogSearchResult
                    {
                        Items = new List<ProxyLogMetaItem>(),
                        TotalCount = 0,
                    },
                }
            );

        request.PageSize = Math.Clamp(request.PageSize, 1, 200);
        request.Page = Math.Max(1, request.Page);
        var result = await _logQuery.GetHistoryLogsAsync(request, ct);
        return Json(new { code = 200, data = result });
    }

    /// <summary>Distinct cluster / route / status-code values for the history filter dropdowns.</summary>
    [HttpGet("api/logs/filter-options")]
    public async Task<IActionResult> GetLogFilterOptions(CancellationToken ct)
    {
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return Json(new { code = 200, data = new ProxyLogFilterOptions() });

        var data = await _logQuery.GetHistoryFilterOptionsAsync(ct);
        return Json(new { code = 200, data });
    }

    /// <summary>
    /// Stream filtered historical logs to a CSV or JSON file. Uses the same filters as
    /// /api/logs/history so what the operator sees on screen is what gets exported.
    /// </summary>
    [HttpGet("api/logs/export")]
    public async Task<IActionResult> ExportLogs(
        [FromQuery] ProxyLogExportQuery query,
        [FromQuery] string? format = "csv",
        CancellationToken ct = default
    )
    {
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return BadRequest(new { code = 400, message = "Log persistence is not enabled" });

        var sink = _exportService.Resolve(format);
        if (sink == null)
            return BadRequest(
                new
                {
                    code = 400,
                    message = $"Unsupported export format: {format}. Use csv or json.",
                }
            );

        query.MaxRows = Math.Clamp(query.MaxRows, 1, 100_000);
        Response.ContentType = sink.ContentType;
        Response.Headers.ContentDisposition =
            $"attachment; filename=\"proxy-logs-{DateTime.Now:yyyyMMdd-HHmmss}.{sink.FileExtension}\"";

        await _exportService.ExportAsync(
            sink.Format,
            query,
            User?.Identity?.Name ?? "anonymous",
            Response.Body,
            ct
        );
        return new EmptyResult();
    }

    /// <summary>Single log detail (full body/headers) from SQLite.</summary>
    [HttpGet("api/logs/detail/{id}")]
    public async Task<IActionResult> GetLogDetail(long id, CancellationToken ct)
    {
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return Json(new { code = 404, message = "Log persistence is not enabled" });

        var detail = await _logQuery.GetLogDetailAsync(id, ct);
        if (detail == null)
            return Json(new { code = 404, message = "Log entry not found" });

        return Json(new { code = 200, data = detail });
    }

    /// <summary>Log persistence stats (dropped/written counts).</summary>
    [HttpGet("api/logs/stats")]
    public IActionResult GetLogStats()
    {
        return Json(
            new
            {
                code = 200,
                data = new
                {
                    droppedCount = _persistenceService.DroppedCount,
                    writtenCount = _persistenceService.WrittenCount,
                    persistenceEnabled = _options.ProxyLog.LogPersistenceEnabled,
                    bufferCapacity = _options.ProxyLog.LogBufferCapacity,
                },
            }
        );
    }

    /// <summary>Current hot-reloadable proxy-log settings.</summary>
    [HttpGet("api/logs/settings")]
    public async Task<IActionResult> GetLogSettings(CancellationToken ct)
    {
        var data = await _logSettings.GetSettingsAsync(ct);
        return Json(new { code = 200, data });
    }

    /// <summary>Read-only proxy-log options that require a restart to take effect.</summary>
    [HttpGet("api/logs/settings/restart-required")]
    public IActionResult GetRestartRequiredSettings()
    {
        var p = _options.ProxyLog;
        var data = new LogRestartRequiredOptions
        {
            BufferCapacity = p.LogBufferCapacity,
            EnableAsyncLogging = p.EnableAsyncLogging,
            HeaderBlacklist = p.LogHeaderBlacklist,
            QueryBlacklist = p.LogQueryBlacklist,
            JsonFieldSanitizeList = p.LogJsonFieldSanitizeList,
        };
        return Json(new { code = 200, data });
    }

    /// <summary>Update proxy-log settings (hot-reloads and persists).</summary>
    [HttpPut("api/logs/settings")]
    public async Task<IActionResult> UpdateLogSettings(
        [FromBody] LogSettingsUpdateRequest request,
        CancellationToken ct
    )
    {
        var data = await _logSettings.UpdateSettingsAsync(request, ct);
        return Json(new { code = 200, data });
    }

    /// <summary>Reset proxy-log settings to appsettings defaults.</summary>
    [HttpPut("api/logs/settings/reset")]
    public async Task<IActionResult> ResetLogSettings(CancellationToken ct)
    {
        var data = await _logSettings.ResetSettingsAsync(ct);
        return Json(new { code = 200, data });
    }
}
