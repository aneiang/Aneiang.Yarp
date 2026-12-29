using System.Globalization;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// CRUD for auto-mitigation policies plus window measurement from the local request log.
/// Measurements are read-only and never depend on an external metrics backend.
/// </summary>
public sealed class AutoMitigationService
{
    private const int MaxRowsPerWindow = 5000;
    private const int PageSize = 200;

    private readonly IAutoMitigationRepository _repository;
    private readonly IProxyLogRepository _logs;

    public AutoMitigationService(IAutoMitigationRepository repository, IProxyLogRepository logs)
    {
        _repository = repository;
        _logs = logs;
    }

    public Task<List<AutoMitigationPolicyEntity>> ListPoliciesAsync(
        CancellationToken ct = default
    ) => _repository.ListPoliciesAsync(ct);

    public Task<List<AutoMitigationActionEntity>> ListActionsAsync(
        string? policyId = null,
        int limit = 100,
        CancellationToken ct = default
    ) => _repository.ListActionsAsync(policyId, limit, ct);

    public async Task<AutoMitigationPolicy> SavePolicyAsync(
        AutoMitigationPolicy policy,
        string createdBy = "dashboard-user",
        CancellationToken ct = default
    )
    {
        var errors = policy.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("; ", errors), nameof(policy));

        var id = string.IsNullOrWhiteSpace(policy.Id) ? Guid.NewGuid().ToString("N") : policy.Id;
        var existing = await _repository.GetPolicyAsync(id, ct);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var entity = new AutoMitigationPolicyEntity
        {
            Id = id,
            Name = policy.Name.Trim(),
            Enabled = policy.Enabled,
            ScopeKind = policy.ScopeKind.ToString(),
            Scope = policy.Scope,
            ClusterId = policy.ClusterId,
            Trigger = policy.Trigger.ToString(),
            Threshold = policy.Threshold,
            WindowSeconds = policy.WindowSeconds,
            ForSeconds = policy.ForSeconds,
            MinSamples = policy.MinSamples,
            Action = policy.Action.ToString(),
            ActionValue = policy.ActionValue,
            MaxStepPercent = policy.MaxStepPercent,
            CooldownSeconds = policy.CooldownSeconds,
            DryRun = policy.DryRun,
            CreatedBy = existing?.CreatedBy ?? createdBy,
            CreatedAt = existing?.CreatedAt ?? now,
            LastExecutedAt = existing?.LastExecutedAt,
            LastAction = existing?.LastAction,
        };
        await _repository.SavePolicyAsync(entity, ct);
        return ToModel(entity);
    }

    public Task<bool> DeletePolicyAsync(string id, CancellationToken ct = default) =>
        _repository.DeletePolicyAsync(id, ct);

    /// <summary>Computes the configured window measurement from proxy_logs_requests.</summary>
    public async Task<MitigationMeasurement> MeasureAsync(
        AutoMitigationPolicy policy,
        DateTimeOffset now,
        CancellationToken ct = default
    )
    {
        var start = now.AddSeconds(-policy.WindowSeconds).UtcDateTime;
        var end = now.UtcDateTime;
        try
        {
            // The request store caps a single page at 200 rows, so walk pages up to
            // MaxRowsPerWindow. If the window still exceeds that cap, mark the measurement
            // truncated so the evaluator refuses to act on an unrepresentative sample.
            var rows = new List<ProxyLogRequestEntity>();
            var page = 1;
            int totalCount;
            do
            {
                var (batch, pageTotal) = await _logs.SearchRequestsAsync(
                    new ProxyLogRequestQuery
                    {
                        RouteId =
                            policy.ScopeKind == MitigationScopeKind.Route ? policy.Scope : null,
                        ClusterId =
                            policy.ScopeKind == MitigationScopeKind.Cluster ? policy.Scope : null,
                        StartTime = start,
                        EndTime = end,
                        Page = page,
                        PageSize = PageSize,
                        BypassCountCache = true,
                        DefaultWindowHours = 1,
                    },
                    ct
                );
                totalCount = pageTotal;
                rows.AddRange(batch);
                if (batch.Count < PageSize)
                    break;
                page++;
            } while (rows.Count < MaxRowsPerWindow && rows.Count < totalCount);

            var truncated = totalCount > rows.Count;
            var completed = rows.Where(r => r.StatusCode.HasValue).ToList();
            var total = completed.Count;
            if (total == 0)
                return new MitigationMeasurement(
                    0,
                    0,
                    (int)(end - start).TotalSeconds,
                    Truncated: truncated
                );

            var value = policy.Trigger switch
            {
                MitigationTrigger.GatewayErrorRate => completed.Count(r =>
                    !string.IsNullOrWhiteSpace(r.GatewayError)
                ) / (double)total,
                MitigationTrigger.ErrorRate => completed.Count(r => r.StatusCode >= 500)
                    / (double)total,
                MitigationTrigger.LatencyP99 => Percentile(
                    completed.Select(r => r.ElapsedMs ?? 0).ToList(),
                    0.99
                ) / 1000.0,
                MitigationTrigger.ConsecutiveTimeouts => MaxConsecutiveTimeouts(completed),
                _ => 0,
            };

            var failures = completed
                .Where(r => !string.IsNullOrWhiteSpace(r.GatewayError) || r.StatusCode >= 500)
                .ToList();
            string? topDestination = null;
            var topShare = 0.0;
            if (failures.Count > 0)
            {
                // Log Destination is the full downstream URL; group by origin so it can be
                // matched against the cluster's destination Address (scheme://host[:port]).
                var group = failures
                    .Select(r => OriginOf(r.Destination))
                    .Where(o => !string.IsNullOrWhiteSpace(o))
                    .GroupBy(o => o!, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .FirstOrDefault();
                if (group is not null)
                {
                    topDestination = group.Key;
                    topShare = group.Count() / (double)failures.Count;
                }
            }

            return new MitigationMeasurement(
                value,
                total,
                (int)(end - start).TotalSeconds,
                topDestination,
                topShare,
                truncated
            );
        }
        catch
        {
            // A log read failure must never crash the mitigation loop.
            return new MitigationMeasurement(0, 0, (int)(end - start).TotalSeconds);
        }
    }

    public static AutoMitigationPolicy ToModel(AutoMitigationPolicyEntity e) =>
        new()
        {
            Id = e.Id,
            Name = e.Name,
            Enabled = e.Enabled,
            ScopeKind = Enum.TryParse<MitigationScopeKind>(e.ScopeKind, true, out var sk)
                ? sk
                : MitigationScopeKind.Global,
            Scope = e.Scope,
            ClusterId = e.ClusterId,
            Trigger = Enum.TryParse<MitigationTrigger>(e.Trigger, true, out var tr)
                ? tr
                : MitigationTrigger.GatewayErrorRate,
            Threshold = e.Threshold,
            WindowSeconds = e.WindowSeconds,
            ForSeconds = e.ForSeconds,
            MinSamples = e.MinSamples,
            Action = Enum.TryParse<MitigationActionKind>(e.Action, true, out var ac)
                ? ac
                : MitigationActionKind.DrainDestination,
            ActionValue = e.ActionValue,
            MaxStepPercent = e.MaxStepPercent,
            CooldownSeconds = e.CooldownSeconds,
            DryRun = e.DryRun,
            CreatedBy = e.CreatedBy,
            CreatedAt = ParseDate(e.CreatedAt),
            LastExecutedAt = e.LastExecutedAt is null ? null : ParseDate(e.LastExecutedAt),
            LastAction = e.LastAction,
        };

    public static object ToActionDto(AutoMitigationActionEntity e) =>
        new
        {
            e.Id,
            e.PolicyId,
            e.ScopeKind,
            e.Scope,
            e.Action,
            e.Target,
            e.Mode,
            e.Success,
            e.Message,
            e.MetricValue,
            e.BeforeVersion,
            e.AfterVersion,
            e.DetailsJson,
            e.ExecutedAt,
        };

    /// <summary>Normalizes a downstream URL to its authority (scheme://host[:port]).</summary>
    public static string? OriginOf(string? url) => MitigationDestinationHelper.OriginOf(url);

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
            return 0;
        values.Sort();
        var index = (int)Math.Ceiling(values.Count * p) - 1;
        return values[Math.Clamp(index, 0, values.Count - 1)];
    }

    private static double MaxConsecutiveTimeouts(List<ProxyLogRequestEntity> rows)
    {
        var max = 0;
        var run = 0;
        foreach (var row in rows.OrderBy(r => r.StartedAt, StringComparer.Ordinal))
        {
            var isTimeout =
                row.StatusCode == 504
                || (
                    row.GatewayError is not null
                    && row.GatewayError.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                );
            run = isTimeout ? run + 1 : 0;
            if (run > max)
                max = run;
        }
        return max;
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed
        )
            ? parsed
            : DateTimeOffset.UtcNow;
}
