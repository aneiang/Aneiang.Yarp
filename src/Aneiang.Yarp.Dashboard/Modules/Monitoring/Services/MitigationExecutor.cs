using System.Globalization;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure.Notifications;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Applies auto-mitigation decisions through the official versioned configuration publication
/// path, and records every decision/action in the local ledger plus notification dispatcher.
/// </summary>
public sealed class MitigationExecutor
{
    private readonly IDynamicYarpConfigService _config;
    private readonly GatewayPluginExecutionPlanProvider _executionPlans;
    private readonly IAutoMitigationRepository _repository;
    private readonly NotificationDispatcher? _notifications;
    private readonly ILogger<MitigationExecutor> _logger;

    public MitigationExecutor(
        IDynamicYarpConfigService config,
        GatewayPluginExecutionPlanProvider executionPlans,
        IAutoMitigationRepository repository,
        ILogger<MitigationExecutor> logger,
        NotificationDispatcher? notifications = null
    )
    {
        _config = config;
        _executionPlans = executionPlans;
        _repository = repository;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<AutoMitigationActionResult> ExecuteAsync(
        AutoMitigationPolicy policy,
        AutoMitigationDecision decision,
        CancellationToken ct = default
    )
    {
        var beforeVersion = _executionPlans.Current.SnapshotVersion;
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        if (!decision.CanExecute)
        {
            await RecordAsync(
                new AutoMitigationActionEntity
                {
                    PolicyId = policy.Id,
                    ScopeKind = policy.ScopeKind.ToString(),
                    Scope = decision.ClusterId ?? policy.Scope,
                    Action = decision.Action.ToString(),
                    Target = decision.Target,
                    Mode = "refused",
                    Success = false,
                    Message = decision.Reason,
                    MetricValue = decision.Value,
                    BeforeVersion = beforeVersion,
                    ExecutedAt = now,
                },
                ct
            );
            return new AutoMitigationActionResult(
                false,
                policy.DryRun,
                decision.Reason,
                beforeVersion,
                beforeVersion,
                decision.Target
            );
        }

        if (policy.DryRun)
        {
            var dryMessage =
                $"[DRY-RUN] {decision.Reason} (metric={decision.Value:G4}, samples={decision.Samples})";
            await RecordAsync(
                new AutoMitigationActionEntity
                {
                    PolicyId = policy.Id,
                    ScopeKind = policy.ScopeKind.ToString(),
                    Scope = decision.ClusterId ?? policy.Scope,
                    Action = decision.Action.ToString(),
                    Target = decision.Target,
                    Mode = "dry-run",
                    Success = true,
                    Message = dryMessage,
                    MetricValue = decision.Value,
                    BeforeVersion = beforeVersion,
                    ExecutedAt = now,
                },
                ct
            );
            Notify(policy, decision, dryMessage);
            return new AutoMitigationActionResult(
                true,
                true,
                dryMessage,
                beforeVersion,
                beforeVersion,
                decision.Target
            );
        }

        try
        {
            // Work on copies: ReplaceAllConfig owns the resulting lists, and the live config
            // must not be mutated before publication succeeds.
            var routes = _config.GetRoutes().ToList();
            var clusters = _config.GetClusters().ToList();

            var mutated = ApplyDecision(routes, clusters, decision);
            if (!mutated)
            {
                var reason = "Target route/cluster/destination no longer exists; action skipped";
                await RecordAsync(
                    new AutoMitigationActionEntity
                    {
                        PolicyId = policy.Id,
                        ScopeKind = policy.ScopeKind.ToString(),
                        Scope = decision.ClusterId ?? policy.Scope,
                        Action = decision.Action.ToString(),
                        Target = decision.Target,
                        Mode = "execute",
                        Success = false,
                        Message = reason,
                        MetricValue = decision.Value,
                        BeforeVersion = beforeVersion,
                        ExecutedAt = now,
                    },
                    ct
                );
                return new AutoMitigationActionResult(
                    false,
                    false,
                    reason,
                    beforeVersion,
                    beforeVersion,
                    decision.Target
                );
            }

            await _config.ReplaceAllConfig(routes, clusters, "auto-mitigation", "auto-mitigation");
            var afterVersion = _executionPlans.Current.SnapshotVersion;

            var message =
                $"{decision.Reason} (metric={decision.Value:G4}, samples={decision.Samples})";
            await RecordAsync(
                new AutoMitigationActionEntity
                {
                    PolicyId = policy.Id,
                    ScopeKind = policy.ScopeKind.ToString(),
                    Scope = decision.ClusterId ?? policy.Scope,
                    Action = decision.Action.ToString(),
                    Target = decision.Target,
                    Mode = "execute",
                    Success = true,
                    Message = message,
                    MetricValue = decision.Value,
                    BeforeVersion = beforeVersion,
                    AfterVersion = afterVersion,
                    ExecutedAt = now,
                },
                ct
            );
            Notify(policy, decision, message);
            _logger.LogInformation(
                "Auto-mitigation executed: policy={Policy}, action={Action}, target={Target}, v{Before}->v{After}",
                policy.Id,
                decision.Action,
                decision.Target,
                beforeVersion,
                afterVersion
            );
            return new AutoMitigationActionResult(
                true,
                false,
                message,
                beforeVersion,
                afterVersion,
                decision.Target
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-mitigation failed for policy {Policy}", policy.Id);
            var msg = "Execution failed: " + ex.Message;
            await RecordAsync(
                new AutoMitigationActionEntity
                {
                    PolicyId = policy.Id,
                    ScopeKind = policy.ScopeKind.ToString(),
                    Scope = decision.ClusterId ?? policy.Scope,
                    Action = decision.Action.ToString(),
                    Target = decision.Target,
                    Mode = "execute",
                    Success = false,
                    Message = msg,
                    MetricValue = decision.Value,
                    BeforeVersion = beforeVersion,
                    ExecutedAt = now,
                },
                ct
            );
            return new AutoMitigationActionResult(
                false,
                false,
                msg,
                beforeVersion,
                beforeVersion,
                decision.Target
            );
        }
    }

    /// <summary>Restores the most recently drained destination for a policy.</summary>
    public async Task<AutoMitigationActionResult> RestoreAsync(
        AutoMitigationPolicy policy,
        string? target = null,
        CancellationToken ct = default
    )
    {
        var actions = await _repository.ListActionsAsync(policy.Id, 50, ct);
        var drain = actions.FirstOrDefault(a =>
            a.Success
            && !a.DryRunMode()
            && a.Action == nameof(MitigationActionKind.DrainDestination)
            && (
                target is null
                || string.Equals(a.Target, target, StringComparison.OrdinalIgnoreCase)
            )
        );
        if (drain?.Target is null)
            return new AutoMitigationActionResult(
                false,
                policy.DryRun,
                "No drained destination to restore",
                null,
                null,
                null
            );

        var decision = new AutoMitigationDecision(
            policy.Id,
            MitigationActionKind.RestoreDestination,
            drain.Target,
            drain.Scope,
            0,
            0,
            policy.DryRun,
            true,
            $"Restore destination '{drain.Target}' on cluster '{drain.Scope}'"
        );
        return await ExecuteAsync(policy, decision, ct);
    }

    /// <summary>Records a verification/escalation note without changing live configuration.</summary>
    public Task RecordVerificationAsync(
        AutoMitigationPolicy policy,
        AutoMitigationDecision decision,
        bool improved,
        string message,
        CancellationToken ct = default
    ) =>
        RecordAsync(
            new AutoMitigationActionEntity
            {
                PolicyId = policy.Id,
                ScopeKind = policy.ScopeKind.ToString(),
                Scope = policy.Scope,
                Action = decision.Action.ToString(),
                Target = decision.Target,
                Mode = improved ? "verified" : "escalate",
                Success = true,
                Message = message,
                MetricValue = decision.Value,
                BeforeVersion = _executionPlans.Current.SnapshotVersion,
                ExecutedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            },
            ct
        );

    private async Task RecordAsync(AutoMitigationActionEntity action, CancellationToken ct)
    {
        await _repository.AppendActionAsync(action, ct);
        if (action.Mode is "execute" or "dry-run" or "escalate")
        {
            var existing = await _repository.GetPolicyAsync(action.PolicyId, ct);
            if (existing is not null)
            {
                existing.LastExecutedAt = action.ExecutedAt;
                existing.LastAction = action.Mode == "escalate" ? "escalate" : action.Action;
                await _repository.SavePolicyAsync(existing, ct);
            }
        }
    }

    private void Notify(
        AutoMitigationPolicy policy,
        AutoMitigationDecision decision,
        string message
    )
    {
        try
        {
            _notifications?.EnqueueAlert(
                "AutoMitigation",
                decision.ClusterId ?? policy.Scope ?? "global",
                $"[{policy.Name}] {message}",
                decision.DryRun ? "Info" : "Warning"
            );
        }
        catch
        {
            // Notification failure never rolls back a mitigation action.
        }
    }

    /// <summary>Mutates cloned configuration objects, never the live YARP instances.</summary>
    private static bool ApplyDecision(
        List<RouteConfig> routes,
        List<ClusterConfig> clusters,
        AutoMitigationDecision decision
    )
    {
        var changed = false;

        for (var i = 0; i < clusters.Count; i++)
        {
            var cluster = clusters[i];
            if (
                decision.Action
                    is MitigationActionKind.DrainDestination
                        or MitigationActionKind.RestoreDestination
                && string.Equals(
                    cluster.ClusterId,
                    decision.ClusterId,
                    StringComparison.OrdinalIgnoreCase
                )
                && cluster.Destinations is not null
                && decision.Target is not null
                && cluster.Destinations.TryGetValue(decision.Target, out var destination)
            )
            {
                var metadata = destination.Metadata is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(
                        destination.Metadata,
                        StringComparer.OrdinalIgnoreCase
                    );
                metadata["weight"] =
                    decision.Action == MitigationActionKind.DrainDestination ? "0" : "1";
                var updated = destination with { Metadata = metadata };
                var dests = new Dictionary<string, DestinationConfig>(
                    cluster.Destinations,
                    StringComparer.OrdinalIgnoreCase
                )
                {
                    [decision.Target] = updated,
                };
                clusters[i] = cluster with { Destinations = dests };
                changed = true;
            }
        }

        if (decision.Action == MitigationActionKind.SwitchTimeout)
        {
            for (var i = 0; i < routes.Count; i++)
            {
                if (
                    string.Equals(
                        routes[i].RouteId,
                        decision.Target,
                        StringComparison.OrdinalIgnoreCase
                    ) && double.TryParse(decision.ActionValue, out var seconds)
                )
                {
                    routes[i] = routes[i] with { Timeout = TimeSpan.FromSeconds(seconds) };
                    changed = true;
                }
            }
        }

        return changed;
    }
}

internal static class AutoMitigationActionExtensions
{
    public static bool DryRunMode(this AutoMitigationActionEntity action) =>
        string.Equals(action.Mode, "dry-run", StringComparison.OrdinalIgnoreCase);
}
