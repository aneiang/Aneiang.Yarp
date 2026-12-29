using System.Globalization;
using Aneiang.Yarp.Dashboard.Infrastructure.Notifications;
using Aneiang.Yarp.Dashboard.Modules.Alerting.Models;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Modules.Alerting.Services;

/// <summary>
/// Six-hour duty digest: one screen with active incidents, recent mitigation actions,
/// alert compression ratio and links to the local dashboard. Relative links only, so it
/// works identically online and in disconnected deployments.
/// </summary>
public sealed class AlertDigestSupervisor : BackgroundService
{
    private static readonly TimeSpan DigestInterval = TimeSpan.FromHours(6);

    private readonly IMetricAlertService _alerts;
    private readonly AlertNoiseReductionService _noise;
    private readonly IAutoMitigationRepository _mitigation;
    private readonly NotificationDispatcher _dispatcher;
    private readonly ILogger<AlertDigestSupervisor> _logger;

    public AlertDigestSupervisor(
        IMetricAlertService alerts,
        AlertNoiseReductionService noise,
        IAutoMitigationRepository mitigation,
        NotificationDispatcher dispatcher,
        ILogger<AlertDigestSupervisor> logger
    )
    {
        _alerts = alerts;
        _noise = noise;
        _mitigation = mitigation;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(DigestInterval, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(DigestInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SendDigestAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Duty digest failed");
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

    public async Task<string> SendDigestAsync(CancellationToken ct = default)
    {
        var active = _alerts.GetIncidents().Where(i => i.IsActive).ToList();
        var stats = _noise.GetStats();
        var actions = await _mitigation.ListActionsAsync(null, 100, ct);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-6);
        var recentActions = actions
            .Where(a => DateTimeOffset.TryParse(a.ExecutedAt, out var t) && t >= cutoff)
            .ToList();

        var lines = new List<string>
        {
            $"[Duty digest] {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC",
            $"Active incidents: {active.Count}; alert compression: {stats.CompressionRatio:F1}:1 (delivered {stats.Delivered}, suppressed {stats.SuppressedByDependency + stats.SuppressedByMaintenance + stats.Batched})",
            $"Mitigation actions (6h): {recentActions.Count} (executed {recentActions.Count(a => a.Mode == "execute")}, dry-run {recentActions.Count(a => a.Mode == "dry-run")})",
        };
        if (active.Count > 0)
        {
            lines.Add(
                "Top active: "
                    + string.Join(
                        "; ",
                        active
                            .Take(5)
                            .Select(i =>
                                $"{i.ScopeKind}:{i.Scope ?? "global"} {i.RuleName}={i.LastValue:G4}"
                            )
                    )
            );
        }
        var prefix = DashboardPagesController.RoutePrefix;
        lines.Add($"Dashboard: /{prefix}/overview | /{prefix}/auto-mitigation");

        var message = string.Join("\n", lines);
        _dispatcher.EnqueueAlert(
            "AlertDigest",
            "global",
            message,
            active.Count > 0 ? "Warning" : "Info"
        );
        return message;
    }
}
