using System.Collections.Concurrent;
using Aneiang.Yarp.Dashboard.Modules.Alerting.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Local 15-second loop: detect sustained breaches, choose the smallest safe action, execute
/// under capacity/cooldown guards, verify after 60s and restore after 10 minutes of health.
/// </summary>
public sealed class AutoMitigationSupervisor : BackgroundService
{
    private const int VerificationDelaySeconds = 60;
    private const int RestoreAfterHealthySeconds = 600;

    private readonly AutoMitigationService _service;
    private readonly MitigationExecutor _executor;
    private readonly IDynamicYarpConfigService _config;
    private readonly MetricAlertOptions _options;
    private readonly ILogger<AutoMitigationSupervisor> _logger;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _breachSince = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastExecuted = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pendingVerification = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, DateTimeOffset> _drainedAt = new(
        StringComparer.Ordinal
    );

    public AutoMitigationSupervisor(
        AutoMitigationService service,
        MitigationExecutor executor,
        IDynamicYarpConfigService config,
        IOptions<MetricAlertOptions> options,
        ILogger<AutoMitigationSupervisor> logger
    )
    {
        _service = service;
        _executor = executor;
        _config = config;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tick = TimeSpan.FromSeconds(Math.Max(5, _options.TickSeconds));
        try
        {
            await Task.Delay(tick, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(tick);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EvaluateOnceAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-mitigation evaluation pass failed");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One evaluation pass over all enabled policies (also callable for dry-run tests).</summary>
    public async Task EvaluateOnceAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var policies = await _service.ListPoliciesAsync(ct);
        var activeIds = new HashSet<string>(policies.Select(p => p.Id), StringComparer.Ordinal);
        Trim(_breachSince, activeIds);
        Trim(_lastExecuted, activeIds);
        Trim(_pendingVerification, activeIds);
        Trim(_drainedAt, activeIds);

        var routes = _config.GetRoutes();
        var clusters = _config.GetClusters();

        foreach (var entity in policies)
        {
            ct.ThrowIfCancellationRequested();
            if (!entity.Enabled)
            {
                _breachSince.TryRemove(entity.Id, out _);
                continue;
            }

            var policy = AutoMitigationService.ToModel(entity);
            var measurement = await _service.MeasureAsync(policy, now, ct);
            var breaching = AutoMitigationEvaluator.IsBreaching(policy, measurement);

            if (breaching)
                _breachSince.TryAdd(policy.Id, now);
            else
                _breachSince.TryRemove(policy.Id, out _);

            // Post-action verification: did the metric actually improve?
            if (_pendingVerification.TryGetValue(policy.Id, out var verifyAt) && now >= verifyAt)
            {
                _pendingVerification.TryRemove(policy.Id, out _);
                var decision = AutoMitigationEvaluator.PickDecision(
                    policy,
                    measurement,
                    routes,
                    clusters
                );
                if (breaching)
                {
                    await _executor.RecordVerificationAsync(
                        policy,
                        decision,
                        false,
                        $"Post-action verification failed: metric still {measurement.Value:G4} after {VerificationDelaySeconds}s; escalate to operator",
                        ct
                    );
                    _logger.LogWarning(
                        "Auto-mitigation escalation: policy={Policy} still breaching after action",
                        policy.Id
                    );
                }
                else
                {
                    await _executor.RecordVerificationAsync(
                        policy,
                        decision,
                        true,
                        $"Post-action verification passed: metric recovered to {measurement.Value:G4}",
                        ct
                    );
                }
                continue;
            }

            // Automatic restoration after sustained health.
            if (
                !breaching
                && _drainedAt.TryGetValue(policy.Id, out var drainedAt)
                && now - drainedAt >= TimeSpan.FromSeconds(RestoreAfterHealthySeconds)
            )
            {
                _drainedAt.TryRemove(policy.Id, out _);
                var restored = await _executor.RestoreAsync(policy, null, ct);
                _logger.LogInformation(
                    "Auto-mitigation auto-restore: policy={Policy}, success={Success}",
                    policy.Id,
                    restored.Success
                );
                continue;
            }

            if (!breaching || !_breachSince.TryGetValue(policy.Id, out var start))
                continue;

            var last =
                _lastExecuted.TryGetValue(policy.Id, out var prev) ? prev
                : entity.LastExecutedAt is null ? (DateTimeOffset?)null
                : DateTimeOffset.TryParse(entity.LastExecutedAt, out var parsed) ? parsed
                : null;

            if (!AutoMitigationEvaluator.IsReadyToAct(policy, start, now, last))
                continue;

            var chosen = AutoMitigationEvaluator.PickDecision(
                policy,
                measurement,
                routes,
                clusters
            );
            var result = await _executor.ExecuteAsync(policy, chosen, ct);
            _lastExecuted[policy.Id] = now;
            _breachSince.TryRemove(policy.Id, out _);

            if (
                result.Success
                && !result.DryRun
                && chosen.Action == MitigationActionKind.DrainDestination
            )
            {
                // Record the drain time immediately: even if verification later fails and
                // escalates to the operator, the node must still be eligible for auto-restore
                // once the metric stays healthy for RestoreAfterHealthySeconds.
                _drainedAt[policy.Id] = now;
                _pendingVerification[policy.Id] = now.AddSeconds(VerificationDelaySeconds);
            }
        }
    }

    private static void Trim(
        ConcurrentDictionary<string, DateTimeOffset> map,
        HashSet<string> activeIds
    )
    {
        foreach (var key in map.Keys)
            if (!activeIds.Contains(key))
                map.TryRemove(key, out _);
    }
}
