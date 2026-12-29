using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Controllers;

/// <summary>
/// Troubleshooting archives: filter + server snapshot + notes, independent from log
/// retention. Supports recheck on the same filter and Markdown/JSON export.
/// </summary>
public class ArchiveController : Controller
{
    private const int SampleSize = 20;
    private const int SnapshotPageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IDiagnosticArchiveRepository _archives;
    private readonly IDashboardLogQueryService _logs;
    private readonly DashboardOptions _options;

    public ArchiveController(
        IDiagnosticArchiveRepository archives,
        IDashboardLogQueryService logs,
        IOptions<DashboardOptions> options
    )
    {
        _archives = archives;
        _logs = logs;
        _options = options.Value;
    }

    [HttpGet("api/archives")]
    public async Task<IActionResult> List(
        [FromQuery] string? keyword,
        [FromQuery] string? status,
        [FromQuery] int limit = 100,
        CancellationToken ct = default
    )
    {
        var rows = await _archives.ListAsync(keyword, status, limit, ct);
        return Json(new { code = 200, data = rows.Select(ToDto).ToList() });
    }

    [HttpGet("api/archives/{id:long}")]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
    {
        var row = await _archives.GetAsync(id, ct);
        if (row == null)
            return Json(new { code = 404, message = "Archive not found" });
        return Json(new { code = 200, data = ToDto(row) });
    }

    [HttpPost("api/archives")]
    public async Task<IActionResult> Create(
        [FromBody] DiagnosticArchiveRequest request,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(request.Title))
            return Json(new { code = 400, message = "Title is required" });
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return Json(new { code = 400, message = "Log persistence is not enabled" });

        var filter = request.Filter ?? new ProxyLogSearchRequest();
        var snapshot = await BuildSnapshotAsync(filter, ct);
        var now = DateTime.Now;
        var entity = new DiagnosticArchiveEntity
        {
            Title = request.Title.Trim(),
            Severity = NormalizeSeverity(request.Severity),
            Status = NormalizeStatus(request.Status),
            RootCause = request.RootCause,
            Notes = request.Notes,
            ClusterId = request.ClusterId ?? filter.ClusterId,
            RouteId = request.RouteId ?? filter.RouteId,
            Method = request.Method,
            Path = request.Path ?? filter.UpstreamPath,
            FilterJson = JsonSerializer.Serialize(filter, JsonOptions),
            SummaryJson = JsonSerializer.Serialize(snapshot, JsonOptions),
            CreatedBy = User?.Identity?.Name ?? "anonymous",
            CreatedAt = now,
            UpdatedAt = now,
        };
        await _archives.SaveAsync(entity, ct);
        return Json(new { code = 200, data = ToDto(entity) });
    }

    [HttpPut("api/archives/{id:long}")]
    public async Task<IActionResult> Update(
        long id,
        [FromBody] DiagnosticArchiveRequest request,
        CancellationToken ct
    )
    {
        var existing = await _archives.GetAsync(id, ct);
        if (existing == null)
            return Json(new { code = 404, message = "Archive not found" });

        if (!string.IsNullOrWhiteSpace(request.Title))
            existing.Title = request.Title.Trim();
        if (!string.IsNullOrWhiteSpace(request.Severity))
            existing.Severity = NormalizeSeverity(request.Severity);
        if (!string.IsNullOrWhiteSpace(request.Status))
            existing.Status = NormalizeStatus(request.Status);
        if (request.RootCause != null)
            existing.RootCause = request.RootCause;
        if (request.Notes != null)
            existing.Notes = request.Notes;
        if (request.Method != null)
            existing.Method = request.Method;
        if (request.Path != null)
            existing.Path = request.Path;

        // Filter changes re-compute the snapshot so the stored evidence matches the filter.
        if (request.Filter != null && _options.ProxyLog.LogPersistenceEnabled)
        {
            existing.FilterJson = JsonSerializer.Serialize(request.Filter, JsonOptions);
            existing.ClusterId = request.Filter.ClusterId ?? existing.ClusterId;
            existing.RouteId = request.Filter.RouteId ?? existing.RouteId;
            existing.SummaryJson = JsonSerializer.Serialize(
                await BuildSnapshotAsync(request.Filter, ct),
                JsonOptions
            );
            existing.RecheckSummaryJson = null;
            existing.RecheckedAt = null;
        }

        await _archives.SaveAsync(existing, ct);
        return Json(new { code = 200, data = ToDto(existing) });
    }

    [HttpDelete("api/archives/{id:long}")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var deleted = await _archives.DeleteAsync(id, ct);
        return Json(
            deleted
                ? new { code = 200, message = "Deleted" }
                : new { code = 404, message = "Archive not found" }
        );
    }

    /// <summary>Re-run the stored filter now and keep the fresh snapshot next to the original.</summary>
    [HttpPost("api/archives/{id:long}/recheck")]
    public async Task<IActionResult> Recheck(long id, CancellationToken ct)
    {
        var existing = await _archives.GetAsync(id, ct);
        if (existing == null)
            return Json(new { code = 404, message = "Archive not found" });
        if (!_options.ProxyLog.LogPersistenceEnabled)
            return Json(new { code = 400, message = "Log persistence is not enabled" });

        var filter = DeserializeFilter(existing.FilterJson);
        var snapshot = await BuildSnapshotAsync(filter, ct);
        existing.RecheckSummaryJson = JsonSerializer.Serialize(snapshot, JsonOptions);
        existing.RecheckedAt = DateTime.Now;
        await _archives.SaveAsync(existing, ct);
        return Json(new { code = 200, data = ToDto(existing) });
    }

    [HttpGet("api/archives/{id:long}/export")]
    public async Task<IActionResult> Export(
        long id,
        [FromQuery] string format = "markdown",
        CancellationToken ct = default
    )
    {
        var row = await _archives.GetAsync(id, ct);
        if (row == null)
            return Json(new { code = 404, message = "Archive not found" });

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    row.Id,
                    row.Title,
                    row.Severity,
                    row.Status,
                    row.RootCause,
                    row.Notes,
                    row.ClusterId,
                    row.RouteId,
                    row.Method,
                    row.Path,
                    Filter = DeserializeElement(row.FilterJson),
                    Snapshot = DeserializeElement(row.SummaryJson),
                    Recheck = row.RecheckSummaryJson == null
                        ? (JsonElement?)null
                        : DeserializeElement(row.RecheckSummaryJson),
                    row.RecheckedAt,
                    row.CreatedBy,
                    row.CreatedAt,
                    row.UpdatedAt,
                },
                new JsonSerializerOptions(JsonOptions) { WriteIndented = true }
            );
            return File(
                Encoding.UTF8.GetBytes(payload),
                "application/json",
                $"archive-{row.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.json"
            );
        }

        var markdown = BuildMarkdown(row);
        return File(
            Encoding.UTF8.GetBytes(markdown),
            "text/markdown; charset=utf-8",
            $"archive-{row.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.md"
        );
    }

    private async Task<ArchiveSnapshot> BuildSnapshotAsync(
        ProxyLogSearchRequest filter,
        CancellationToken ct
    )
    {
        var probe = CloneFilter(filter);
        probe.Page = 1;
        probe.PageSize = SnapshotPageSize;
        probe.FreshCount = true;
        var page = await _logs.GetHistoryLogsAsync(probe, ct);

        async Task<int> CountAsync(string? errorType)
        {
            var q = CloneFilter(filter);
            q.Page = 1;
            q.PageSize = 1;
            q.ErrorType = errorType;
            q.FreshCount = true;
            var r = await _logs.GetHistoryLogsAsync(q, ct);
            return r.TotalCount;
        }

        var snapshot = new ArchiveSnapshot
        {
            CapturedAt = DateTime.Now,
            TotalCount = page.TotalCount,
            ErrorCount = await CountAsync(ProxyLogErrorClassifier.Error),
            GatewayErrorCount = await CountAsync(ProxyLogErrorClassifier.Gateway),
            DownstreamErrorCount = await CountAsync(ProxyLogErrorClassifier.Downstream),
        };

        var items = page.Items;
        snapshot.SampleCount = items.Count;
        snapshot.Samples = items
            .OrderByDescending(i =>
                ProxyLogErrorClassifier.IsGatewayError(i.StatusCode, i.GatewayError)
            )
            .ThenByDescending(i => i.StatusCode >= 400)
            .ThenByDescending(i => i.Timestamp)
            .Take(SampleSize)
            .Select(i => new ArchiveSample
            {
                TraceId = i.TraceId,
                LogId = i.Id,
                Timestamp = i.Timestamp,
                Method = i.Method,
                Path = i.UpstreamPath,
                ClusterId = i.ClusterId,
                RouteId = i.RouteId,
                StatusCode = i.StatusCode,
                ElapsedMs = i.ElapsedMs,
                GatewayError = i.GatewayError,
                Destination = i.Destination,
            })
            .ToList();

        snapshot.TopEndpoints = items
            .GroupBy(i => (Method: i.Method ?? string.Empty, Path: StripQuery(i.UpstreamPath)))
            .OrderByDescending(g => g.Count(x => x.StatusCode >= 400))
            .ThenByDescending(g => g.Count())
            .Take(10)
            .Select(g => new ArchiveEndpointSample
            {
                Method = g.Key.Method,
                Path = g.Key.Path,
                Count = g.Count(),
                ErrorCount = g.Count(x => x.StatusCode >= 400),
            })
            .ToList();

        snapshot.StatusCodes = items
            .Where(i => i.StatusCode.HasValue)
            .GroupBy(i => i.StatusCode!.Value.ToString())
            .OrderByDescending(g => g.Count())
            .ToDictionary(g => g.Key, g => g.Count());

        return snapshot;
    }

    private static ProxyLogSearchRequest CloneFilter(ProxyLogSearchRequest source) =>
        new()
        {
            RouteId = source.RouteId,
            ClusterId = source.ClusterId,
            Level = source.Level,
            StatusCode = source.StatusCode,
            WindowHours = source.WindowHours,
            StatusCodeMin = source.StatusCodeMin,
            StatusCodeMax = source.StatusCodeMax,
            StartTime = source.StartTime,
            EndTime = source.EndTime,
            Keyword = source.Keyword,
            EventType = source.EventType,
            UpstreamPath = source.UpstreamPath,
            TraceId = source.TraceId,
            ErrorType = source.ErrorType,
        };

    private static ProxyLogSearchRequest DeserializeFilter(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ProxyLogSearchRequest>(json, JsonOptions)
                ?? new ProxyLogSearchRequest();
        }
        catch
        {
            return new ProxyLogSearchRequest();
        }
    }

    private static JsonElement DeserializeElement(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return doc.RootElement.Clone();
    }

    private object ToDto(DiagnosticArchiveEntity row) =>
        new
        {
            row.Id,
            row.Title,
            row.Severity,
            row.Status,
            row.RootCause,
            row.Notes,
            row.ClusterId,
            row.RouteId,
            row.Method,
            row.Path,
            Filter = DeserializeElement(row.FilterJson),
            Snapshot = DeserializeElement(row.SummaryJson),
            Recheck = row.RecheckSummaryJson == null
                ? (JsonElement?)null
                : DeserializeElement(row.RecheckSummaryJson),
            row.RecheckedAt,
            row.CreatedBy,
            row.CreatedAt,
            row.UpdatedAt,
        };

    private static string NormalizeSeverity(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "high" or "critical" => "high",
            "low" => "low",
            _ => "medium",
        };

    private static string NormalizeStatus(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "investigating" => "investigating",
            "resolved" => "resolved",
            _ => "open",
        };

    private static string StripQuery(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;
        var idx = path.IndexOf('?');
        return idx > 0 ? path[..idx] : path;
    }

    private static string BuildMarkdown(DiagnosticArchiveEntity row)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 排障归档 #{row.Id}：{row.Title}");
        sb.AppendLine();
        sb.AppendLine($"- 级别：{row.Severity}");
        sb.AppendLine($"- 状态：{row.Status}");
        sb.AppendLine($"- 创建人：{row.CreatedBy}");
        sb.AppendLine($"- 创建时间：{row.CreatedAt:yyyy-MM-dd HH:mm:ss}");
        if (row.RecheckedAt.HasValue)
            sb.AppendLine($"- 最近复查：{row.RecheckedAt:yyyy-MM-dd HH:mm:ss}");
        if (!string.IsNullOrWhiteSpace(row.ClusterId))
            sb.AppendLine($"- 集群：{row.ClusterId}");
        if (!string.IsNullOrWhiteSpace(row.RouteId))
            sb.AppendLine($"- 路由：{row.RouteId}");
        if (!string.IsNullOrWhiteSpace(row.Method) || !string.IsNullOrWhiteSpace(row.Path))
            sb.AppendLine($"- 接口：{row.Method} {row.Path}".Trim());
        if (!string.IsNullOrWhiteSpace(row.RootCause))
        {
            sb.AppendLine();
            sb.AppendLine("## 根因判断");
            sb.AppendLine();
            sb.AppendLine(row.RootCause);
        }
        if (!string.IsNullOrWhiteSpace(row.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("## 备注");
            sb.AppendLine();
            sb.AppendLine(row.Notes);
        }
        sb.AppendLine();
        sb.AppendLine("## 归档时快照");
        sb.AppendLine();
        AppendSnapshotMarkdown(sb, row.SummaryJson);
        if (!string.IsNullOrWhiteSpace(row.FilterJson))
        {
            sb.AppendLine();
            sb.AppendLine("## 筛选条件");
            sb.AppendLine();
            sb.AppendLine("```json");
            sb.AppendLine(row.FilterJson);
            sb.AppendLine("```");
        }
        if (!string.IsNullOrWhiteSpace(row.RecheckSummaryJson))
        {
            sb.AppendLine();
            sb.AppendLine("## 复查快照");
            sb.AppendLine();
            AppendSnapshotMarkdown(sb, row.RecheckSummaryJson);
        }
        return sb.ToString();
    }

    private static void AppendSnapshotMarkdown(StringBuilder sb, string summaryJson)
    {
        ArchiveSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<ArchiveSnapshot>(summaryJson, JsonOptions);
        }
        catch
        {
            snapshot = null;
        }
        if (snapshot == null)
        {
            sb.AppendLine("（快照不可解析）");
            return;
        }
        sb.AppendLine($"- 采样时间：{snapshot.CapturedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 命中请求：{snapshot.TotalCount}");
        sb.AppendLine(
            $"- 错误请求：{snapshot.ErrorCount}（网关错误 {snapshot.GatewayErrorCount}，下游错误 {snapshot.DownstreamErrorCount}）"
        );
        if (snapshot.StatusCodes.Count > 0)
        {
            sb.AppendLine(
                "- 状态码分布："
                    + string.Join(
                        "，",
                        snapshot
                            .StatusCodes.OrderByDescending(p => p.Value)
                            .Select(p => $"{p.Key}×{p.Value}")
                    )
            );
        }
        if (snapshot.TopEndpoints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 高频接口");
            sb.AppendLine();
            sb.AppendLine("| 方法 | 路径 | 调用 | 错误 |");
            sb.AppendLine("| --- | --- | ---: | ---: |");
            foreach (var e in snapshot.TopEndpoints)
                sb.AppendLine($"| {e.Method} | {e.Path} | {e.Count} | {e.ErrorCount} |");
        }
        if (snapshot.Samples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 代表请求");
            sb.AppendLine();
            sb.AppendLine("| 时间 | 方法 | 路径 | 状态 | 耗时ms | 网关错误 | TraceId |");
            sb.AppendLine("| --- | --- | --- | ---: | ---: | --- | --- |");
            foreach (var s in snapshot.Samples)
                sb.AppendLine(
                    $"| {s.Timestamp:HH:mm:ss} | {s.Method} | {s.Path} | {s.StatusCode} | {s.ElapsedMs:F0} | {s.GatewayError} | `{s.TraceId}` |"
                );
        }
    }
}
