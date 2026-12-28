using System.Globalization;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Models;
using Aneiang.Yarp.Plugin.ProxyLog.Services;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Builds a one-screen incident view entirely from local SQLite state and the in-process config
/// version. All root-cause hints are deterministic rules so the view works with no external AI.
/// </summary>
public sealed class IncidentTimelineService
{
    private const int BaselineWindowMinutes = 10;
    private const int SampleLimit = 200;
    private const double SlowRequestMs = 1000;

    private readonly IProxyLogRepository _repository;
    private readonly IDashboardLogQueryService _logs;
    private readonly IConfigPersistenceService _configPersistence;
    private readonly GatewayPluginExecutionPlanProvider _executionPlans;

    public IncidentTimelineService(
        IProxyLogRepository repository,
        IDashboardLogQueryService logs,
        IConfigPersistenceService configPersistence,
        GatewayPluginExecutionPlanProvider executionPlans
    )
    {
        _repository = repository;
        _logs = logs;
        _configPersistence = configPersistence;
        _executionPlans = executionPlans;
    }

    public async Task<IncidentTraceResponse?> GetTraceAsync(
        string traceId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return null;

        var (rows, _) = await _repository.SearchRequestsAsync(
            new ProxyLogRequestQuery
            {
                TraceId = traceId.Trim(),
                Page = 1,
                PageSize = 10,
                BypassCountCache = true,
                DefaultWindowHours = 24 * 365,
            },
            ct
        );
        var row = rows.FirstOrDefault();
        if (row == null)
            return null;

        var at = TryParseStartedAt(row.StartedAt) ?? DateTime.Now;
        var detailId = row.ResponseMetaId ?? row.RequestMetaId;
        var detail = detailId.HasValue ? await _logs.GetLogDetailAsync(detailId.Value, ct) : null;
        var baseline = await BuildBaselineAsync(row.RouteId, at, BaselineWindowMinutes, ct);
        var configChanges = await GetConfigChangesAsync(at, BaselineWindowMinutes, ct);
        var related = await GetRelatedSamplesAsync(row, at, ct);
        var currentVersion = _executionPlans.Current.SnapshotVersion;

        return new IncidentTraceResponse
        {
            TraceId = row.TraceId,
            StartedAt = at,
            Method = row.Method,
            Path = row.Path,
            RouteId = row.RouteId,
            ClusterId = row.ClusterId,
            StatusCode = row.StatusCode,
            ElapsedMs = row.ElapsedMs,
            GatewayError = row.GatewayError,
            Destination = row.Destination,
            ErrorType = ClassifyError(row),
            ConfigVersion = row.ConfigVersion,
            CurrentConfigVersion = currentVersion,
            InstanceId = row.InstanceId,
            PluginChain = row.PluginChain,
            Detail = detail,
            Baseline = baseline,
            ConfigChanges = configChanges,
            RelatedSamples = related,
            RootCause = Analyze(row, baseline, configChanges, currentVersion),
        };
    }

    public async Task<IncidentBaseline> GetRouteContextAsync(
        string routeId,
        DateTime? at = null,
        int windowMinutes = BaselineWindowMinutes,
        CancellationToken ct = default
    )
    {
        var center = at ?? DateTime.Now;
        return await BuildBaselineAsync(routeId, center, Math.Clamp(windowMinutes, 1, 120), ct);
    }

    public async Task<IncidentCorrelationResponse> GetCorrelationAsync(
        string? clusterId,
        string? gatewayError,
        int windowMinutes,
        CancellationToken ct = default
    )
    {
        var minutes = Math.Clamp(windowMinutes, 1, 120);
        var now = DateTime.Now;
        var (rows, _) = await _repository.SearchRequestsAsync(
            new ProxyLogRequestQuery
            {
                ClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim(),
                ErrorType = ProxyLogErrorClassifier.Error,
                StartTime = now.AddMinutes(-minutes),
                EndTime = now,
                Page = 1,
                PageSize = SampleLimit,
                BypassCountCache = true,
            },
            ct
        );

        var filtered = string.IsNullOrWhiteSpace(gatewayError)
            ? rows
            : rows
                .Where(r =>
                    string.Equals(r.GatewayError, gatewayError, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
        var groupByDestination = !string.IsNullOrWhiteSpace(gatewayError);
        var groups = filtered
            .GroupBy(r =>
                string.IsNullOrWhiteSpace(gatewayError)
                    ? r.GatewayError ?? r.Destination ?? "unknown"
                    : r.Destination ?? "unknown"
            )
            .Select(g => new IncidentBucket
            {
                Name = g.Key,
                Count = g.Count(),
                ErrorCount = g.Count(x =>
                    ProxyLogErrorClassifier.IsGatewayError(x.StatusCode, x.GatewayError)
                ),
            })
            .OrderByDescending(g => g.ErrorCount)
            .ThenByDescending(g => g.Count)
            .Take(20)
            .ToList();

        return new IncidentCorrelationResponse
        {
            ClusterId = clusterId,
            GatewayError = gatewayError,
            WindowMinutes = minutes,
            SampleCount = filtered.Count,
            Groups = groups,
            Samples = filtered
                .OrderByDescending(r => r.StartedAt)
                .Take(20)
                .Select(ToSample)
                .ToList(),
        };
    }

    private async Task<IncidentBaseline> BuildBaselineAsync(
        string? routeId,
        DateTime center,
        int windowMinutes,
        CancellationToken ct
    )
    {
        var baseline = new IncidentBaseline
        {
            RouteId = routeId,
            WindowMinutes = windowMinutes,
        };
        if (string.IsNullOrWhiteSpace(routeId))
            return baseline;

        var (rows, _) = await _repository.SearchRequestsAsync(
            new ProxyLogRequestQuery
            {
                RouteId = routeId,
                StartTime = center.AddMinutes(-windowMinutes / 2.0),
                EndTime = center.AddMinutes(windowMinutes / 2.0),
                Page = 1,
                PageSize = SampleLimit,
                BypassCountCache = true,
            },
            ct
        );

        baseline.TotalCount = rows.Count;
        baseline.GatewayErrorCount = rows.Count(r =>
            ProxyLogErrorClassifier.IsGatewayError(r.StatusCode, r.GatewayError)
        );
        baseline.DownstreamErrorCount = rows.Count(r =>
            !ProxyLogErrorClassifier.IsGatewayError(r.StatusCode, r.GatewayError)
            && (r.StatusCode ?? 0) >= 400
        );
        baseline.ErrorCount = baseline.GatewayErrorCount + baseline.DownstreamErrorCount;
        baseline.ErrorRate =
            baseline.TotalCount == 0 ? 0 : (double)baseline.ErrorCount / baseline.TotalCount;

        var elapsed = rows
            .Where(r => r.ElapsedMs.HasValue)
            .Select(r => r.ElapsedMs!.Value)
            .OrderBy(v => v)
            .ToList();
        if (elapsed.Count > 0)
        {
            var index = (int)Math.Ceiling(elapsed.Count * 0.95) - 1;
            baseline.P95Ms = elapsed[Math.Clamp(index, 0, elapsed.Count - 1)];
        }

        baseline.Destinations = rows
            .GroupBy(r => r.Destination ?? "(unknown)")
            .Select(g => new IncidentBucket
            {
                Name = g.Key,
                Count = g.Count(),
                ErrorCount = g.Count(x =>
                    ProxyLogErrorClassifier.IsGatewayError(x.StatusCode, x.GatewayError)
                    || (x.StatusCode ?? 0) >= 400
                ),
            })
            .OrderByDescending(g => g.ErrorCount)
            .ThenByDescending(g => g.Count)
            .Take(10)
            .ToList();

        return baseline;
    }

    private async Task<List<IncidentConfigChange>> GetConfigChangesAsync(
        DateTime center,
        int windowMinutes,
        CancellationToken ct
    )
    {
        try
        {
            var history = await _configPersistence.GetHistoryAsync();
            var from = center.AddMinutes(-windowMinutes);
            var to = center.AddMinutes(windowMinutes);
            return history
                .Where(s => s.Timestamp >= from && s.Timestamp <= to)
                .OrderByDescending(s => s.Timestamp)
                .Take(10)
                .Select(s => new IncidentConfigChange
                {
                    VersionId = s.VersionId,
                    Timestamp = s.Timestamp,
                    Description = s.Description,
                    CreatedBy = s.ClientIp,
                })
                .ToList();
        }
        catch
        {
            // Config history is supplementary evidence; never fail the incident view on it.
            return new List<IncidentConfigChange>();
        }
    }

    private async Task<List<IncidentSample>> GetRelatedSamplesAsync(
        ProxyLogRequestEntity row,
        DateTime center,
        CancellationToken ct
    )
    {
        if (string.IsNullOrWhiteSpace(row.RouteId))
            return new List<IncidentSample>();

        var (rows, _) = await _repository.SearchRequestsAsync(
            new ProxyLogRequestQuery
            {
                RouteId = row.RouteId,
                ErrorType = ProxyLogErrorClassifier.Error,
                StartTime = center.AddMinutes(-BaselineWindowMinutes),
                EndTime = center.AddMinutes(BaselineWindowMinutes),
                Page = 1,
                PageSize = 10,
                BypassCountCache = true,
            },
            ct
        );
        return rows
            .Where(r => !string.Equals(r.TraceId, row.TraceId, StringComparison.Ordinal))
            .OrderByDescending(r => r.StartedAt)
            .Take(10)
            .Select(ToSample)
            .ToList();
    }

    private static IncidentRootCause Analyze(
        ProxyLogRequestEntity row,
        IncidentBaseline? baseline,
        IReadOnlyList<IncidentConfigChange> configChanges,
        long currentVersion
    )
    {
        var evidence = new List<string>();
        var isGateway = ProxyLogErrorClassifier.IsGatewayError(row.StatusCode, row.GatewayError);
        var code = "unknown";
        var category = "unknown";
        var summary = string.Empty;

        if (isGateway)
        {
            evidence.Add(
                $"网关错误：{row.GatewayError ?? (row.StatusCode == 504 ? "RequestTimeout" : row.StatusCode?.ToString() ?? "unknown")}"
            );
            var dest = baseline?.Destinations.FirstOrDefault(d =>
                !string.IsNullOrEmpty(row.Destination)
                && string.Equals(d.Name, row.Destination, StringComparison.OrdinalIgnoreCase)
            );
            if (dest != null && dest.Count >= 3 && dest.ErrorRate >= 0.5)
            {
                var others = baseline!
                    .Destinations.Where(d =>
                        !string.Equals(d.Name, dest.Name, StringComparison.OrdinalIgnoreCase)
                        && d.Count > 0
                    )
                    .ToList();
                if (others.Count == 0 || others.Average(d => d.ErrorRate) < 0.2)
                {
                    code = "gateway_single_destination";
                    category = "gateway";
                    summary =
                        $"网关错误集中在目标节点 {dest.Name}（错误率 {dest.ErrorRate:P0}），其他节点正常，建议摘除该节点";
                }
            }
            if (code == "unknown")
            {
                code = "gateway_cluster";
                category = "gateway";
                summary = "网关错误未集中在单一节点，优先检查集群连通性、超时设置与上游整体可用性";
            }
        }
        else if ((row.StatusCode ?? 0) >= 400)
        {
            code = "downstream_error";
            category = "downstream";
            summary =
                $"下游返回 {row.StatusCode}，近 {baseline?.WindowMinutes ?? 0} 分钟同路由错误率 {baseline?.ErrorRate:P0}";
        }
        else if ((row.ElapsedMs ?? 0) >= SlowRequestMs)
        {
            code = "slow_request";
            category = "latency";
            summary = $"请求耗时 {row.ElapsedMs:F0}ms 但状态正常，疑似下游慢响应或超时阈值偏紧";
        }
        else
        {
            code = "healthy";
            category = "healthy";
            summary = "该请求未表现出网关或下游异常";
        }

        if (configChanges.Count > 0)
        {
            evidence.Add(
                $"事故窗口内有 {configChanges.Count} 次配置变更，最近一次：{configChanges[0].Description ?? configChanges[0].VersionId}"
            );
            if (row.ConfigVersion.HasValue && currentVersion > row.ConfigVersion.Value)
                evidence.Add(
                    $"请求使用配置版本 v{row.ConfigVersion}，当前为 v{currentVersion}"
                );
        }
        if (baseline != null && baseline.TotalCount > 0)
            evidence.Add(
                $"同路由近 {baseline.WindowMinutes} 分钟 {baseline.TotalCount} 次请求，错误率 {baseline.ErrorRate:P0}，p95 {baseline.P95Ms:F0}ms"
            );
        if (!string.IsNullOrEmpty(row.PluginChain))
            evidence.Add($"命中插件：{row.PluginChain}");

        return new IncidentRootCause
        {
            Code = code,
            Category = category,
            Summary = summary,
            Evidence = evidence,
        };
    }

    private static string? ClassifyError(ProxyLogRequestEntity row)
    {
        if (ProxyLogErrorClassifier.IsGatewayError(row.StatusCode, row.GatewayError))
            return ProxyLogErrorClassifier.Gateway;
        if ((row.StatusCode ?? 0) >= 400)
            return ProxyLogErrorClassifier.Downstream;
        return null;
    }

    private static DateTime? TryParseStartedAt(string value) =>
        DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed
        )
            ? parsed
            : null;

    private static IncidentSample ToSample(ProxyLogRequestEntity r) =>
        new()
        {
            TraceId = r.TraceId,
            StartedAt = TryParseStartedAt(r.StartedAt) ?? DateTime.MinValue,
            Method = r.Method,
            Path = r.Path,
            StatusCode = r.StatusCode,
            ElapsedMs = r.ElapsedMs,
            GatewayError = r.GatewayError,
            Destination = r.Destination,
        };
}
