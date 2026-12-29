using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Pure, local decision logic for auto-mitigation. No clock, no IO, no external service:
/// the same rules run identically online and in disconnected deployments.
/// </summary>
public static class AutoMitigationEvaluator
{
    /// <summary>Whether a measurement crosses the policy's threshold with enough evidence.</summary>
    public static bool IsBreaching(AutoMitigationPolicy policy, MitigationMeasurement measurement)
    {
        if (measurement.Samples < policy.MinSamples)
            return false;
        if (measurement.ObservedSeconds < policy.WindowSeconds * 0.8)
            return false;

        return policy.Trigger switch
        {
            MitigationTrigger.ErrorRate or MitigationTrigger.GatewayErrorRate => measurement.Value
                > policy.Threshold,
            MitigationTrigger.LatencyP99 or MitigationTrigger.ConsecutiveTimeouts =>
                measurement.Value >= policy.Threshold,
            _ => false,
        };
    }

    /// <summary>Whether the breach has persisted long enough and the policy is out of cooldown.</summary>
    public static bool IsReadyToAct(
        AutoMitigationPolicy policy,
        DateTimeOffset breachStart,
        DateTimeOffset now,
        DateTimeOffset? lastExecutedAt
    )
    {
        if (now - breachStart < TimeSpan.FromSeconds(policy.ForSeconds))
            return false;
        if (
            lastExecutedAt.HasValue
            && now - lastExecutedAt.Value < TimeSpan.FromSeconds(policy.CooldownSeconds)
        )
            return false;
        return true;
    }

    /// <summary>
    /// Chooses the smallest safe action for a breaching measurement. Capacity and step limits
    /// are enforced here so a misconfigured policy cannot drain a whole cluster.
    /// </summary>
    public static AutoMitigationDecision PickDecision(
        AutoMitigationPolicy policy,
        MitigationMeasurement measurement,
        IReadOnlyList<RouteConfig> routes,
        IReadOnlyList<ClusterConfig> clusters
    )
    {
        var cluster = ResolveCluster(policy, measurement, routes, clusters);
        var route = ResolveRoute(policy, routes);

        if (policy.Action == MitigationActionKind.ApplyRateLimit)
        {
            return new AutoMitigationDecision(
                policy.Id,
                policy.Action,
                route?.RouteId ?? policy.Scope,
                cluster?.ClusterId,
                measurement.Value,
                measurement.Samples,
                policy.DryRun,
                false,
                "ApplyRateLimit requires a manually configured rate-limit plugin binding; refusing to guess"
            );
        }

        if (policy.Action == MitigationActionKind.SwitchTimeout)
        {
            if (
                route is null
                || !double.TryParse(policy.ActionValue, out var seconds)
                || seconds <= 0
            )
            {
                return new AutoMitigationDecision(
                    policy.Id,
                    policy.Action,
                    route?.RouteId ?? policy.Scope,
                    cluster?.ClusterId,
                    measurement.Value,
                    measurement.Samples,
                    policy.DryRun,
                    false,
                    "SwitchTimeout requires a target route and a positive ActionValue in seconds",
                    policy.ActionValue
                );
            }

            var targetMs = seconds * 1000;
            var alreadyLarge =
                route.Timeout is { } current && current.TotalMilliseconds >= targetMs;
            return new AutoMitigationDecision(
                policy.Id,
                policy.Action,
                route.RouteId,
                cluster?.ClusterId,
                measurement.Value,
                measurement.Samples,
                policy.DryRun,
                !alreadyLarge,
                alreadyLarge
                    ? $"Route '{route.RouteId}' timeout already >= {targetMs:F0}ms"
                    : $"Increase route '{route.RouteId}' timeout to {targetMs:F0}ms",
                policy.ActionValue
            );
        }

        // Drain / Restore act on one destination inside one cluster.
        if (cluster is null)
        {
            return new AutoMitigationDecision(
                policy.Id,
                policy.Action,
                null,
                null,
                measurement.Value,
                measurement.Samples,
                policy.DryRun,
                false,
                "No cluster resolved for destination mitigation"
            );
        }

        var requested =
            policy.Action == MitigationActionKind.RestoreDestination
                ? policy.Scope
                : measurement.TopDestination;
        var target = ResolveDestinationName(cluster, requested);

        if (string.IsNullOrWhiteSpace(target))
        {
            return new AutoMitigationDecision(
                policy.Id,
                policy.Action,
                null,
                cluster.ClusterId,
                measurement.Value,
                measurement.Samples,
                policy.DryRun,
                false,
                "No failing destination identified (errors are dispersed or target not in cluster); escalate to operator"
            );
        }

        if (policy.Action == MitigationActionKind.DrainDestination)
        {
            if (measurement.TopDestinationShare < 0.4)
            {
                return new AutoMitigationDecision(
                    policy.Id,
                    policy.Action,
                    target,
                    cluster.ClusterId,
                    measurement.Value,
                    measurement.Samples,
                    policy.DryRun,
                    false,
                    $"Errors dispersed (top destination {measurement.TopDestinationShare:P0} < 40%); not isolating a single node"
                );
            }

            if (!CanDrain(cluster, target!, policy.MaxStepPercent))
            {
                return new AutoMitigationDecision(
                    policy.Id,
                    policy.Action,
                    target,
                    cluster.ClusterId,
                    measurement.Value,
                    measurement.Samples,
                    policy.DryRun,
                    false,
                    "Drain refused: remaining capacity would fall below 50% or step limit exceeded"
                );
            }
        }

        return new AutoMitigationDecision(
            policy.Id,
            policy.Action,
            target,
            cluster.ClusterId,
            measurement.Value,
            measurement.Samples,
            policy.DryRun,
            true,
            $"{policy.Action} '{target}' on cluster '{cluster.ClusterId}'"
        );
    }

    /// <summary>
    /// Capacity guard: at least one node remains, at least half the original usable nodes stay
    /// available, and no more than <paramref name="maxStepPercent"/>% of nodes are drained at once.
    /// </summary>
    public static bool CanDrain(ClusterConfig cluster, string destinationName, int maxStepPercent)
    {
        var dests = cluster.Destinations;
        if (dests is null || dests.Count < 2 || !dests.ContainsKey(destinationName))
            return false;

        var alreadyDrained = CountDrained(dests);
        var usable = dests.Count - alreadyDrained;
        if (usable <= 1)
            return false;
        if (usable - 1 < usable * 0.5)
            return false;
        if (usable - 1 < dests.Count * 0.5)
            return false;

        var maxStep = Math.Max(
            1,
            (int)Math.Ceiling(dests.Count * Math.Clamp(maxStepPercent, 1, 50) / 100.0)
        );
        return 1 <= maxStep;
    }

    /// <summary>Counts destinations whose weight metadata is explicitly 0.</summary>
    public static int CountDrained(IReadOnlyDictionary<string, DestinationConfig> dests) =>
        dests.Count(d => IsZeroWeight(d.Value?.Metadata));

    public static bool IsZeroWeight(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return false;
        foreach (var (key, value) in metadata)
        {
            if (
                key.Equals("weight", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, out var weight)
            )
                return weight == 0;
        }
        return false;
    }

    /// <summary>
    /// Maps a log destination origin (or an exact destination key) to the cluster's destination key.
    /// </summary>
    public static string? ResolveDestinationName(ClusterConfig cluster, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested) || cluster.Destinations is null)
            return null;
        if (cluster.Destinations.ContainsKey(requested!))
            return requested;

        var normalized = NormalizeOrigin(requested!);
        foreach (var (name, destination) in cluster.Destinations)
        {
            if (
                string.Equals(
                    NormalizeOrigin(destination?.Address),
                    normalized,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return name;
        }
        return null;
    }

    private static string? NormalizeOrigin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : url.TrimEnd('/');
    }

    private static ClusterConfig? ResolveCluster(
        AutoMitigationPolicy policy,
        MitigationMeasurement measurement,
        IReadOnlyList<RouteConfig> routes,
        IReadOnlyList<ClusterConfig> clusters
    )
    {
        if (policy.ScopeKind == MitigationScopeKind.Cluster)
            return clusters.FirstOrDefault(c =>
                string.Equals(c.ClusterId, policy.Scope, StringComparison.OrdinalIgnoreCase)
            );
        if (policy.ScopeKind == MitigationScopeKind.Destination)
        {
            if (!string.IsNullOrWhiteSpace(policy.ClusterId))
                return clusters.FirstOrDefault(c =>
                    string.Equals(c.ClusterId, policy.ClusterId, StringComparison.OrdinalIgnoreCase)
                );
            return clusters.FirstOrDefault(c =>
                ResolveDestinationName(c, policy.Scope) is not null
            );
        }
        if (policy.ScopeKind == MitigationScopeKind.Route)
        {
            var route = routes.FirstOrDefault(r =>
                string.Equals(r.RouteId, policy.Scope, StringComparison.OrdinalIgnoreCase)
            );
            return string.IsNullOrWhiteSpace(route?.ClusterId)
                ? null
                : clusters.FirstOrDefault(c =>
                    string.Equals(c.ClusterId, route!.ClusterId, StringComparison.OrdinalIgnoreCase)
                );
        }

        // Global: pick the cluster owning the most failing destination, else the only cluster.
        if (!string.IsNullOrWhiteSpace(measurement.TopDestination))
        {
            var owner = clusters.FirstOrDefault(c =>
                ResolveDestinationName(c, measurement.TopDestination) is not null
            );
            if (owner is not null)
                return owner;
        }
        return clusters.Count == 1 ? clusters[0] : null;
    }

    private static RouteConfig? ResolveRoute(
        AutoMitigationPolicy policy,
        IReadOnlyList<RouteConfig> routes
    ) =>
        policy.ScopeKind == MitigationScopeKind.Route
            ? routes.FirstOrDefault(r =>
                string.Equals(r.RouteId, policy.Scope, StringComparison.OrdinalIgnoreCase)
            )
            : null;
}
