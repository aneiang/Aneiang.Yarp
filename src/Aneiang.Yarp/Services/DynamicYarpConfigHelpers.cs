using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Services;

/// <summary>
/// Static helpers extracted from <see cref="DynamicYarpConfigService"/>
/// to keep transformation and health-check mapping pure and testable.
/// </summary>
internal static class DynamicYarpConfigHelpers
{
    private static readonly HashSet<string> SupportedXForwardedValues = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "Set",
        "Append",
        "Remove",
        "Random",
    };

    /// <summary>
    /// Normalizes X-Forwarded transform values: any non-standard value is corrected to "Set".
    /// </summary>
    public static RouteConfig NormalizeTransforms(RouteConfig route)
    {
        if (route.Transforms == null || route.Transforms.Count == 0)
            return route;

        var normalized = new List<IReadOnlyDictionary<string, string>>(route.Transforms.Count);
        var changed = false;
        foreach (var transform in route.Transforms)
        {
            if (
                transform.TryGetValue("X-Forwarded", out var xForwarded)
                && !string.IsNullOrWhiteSpace(xForwarded)
                && !SupportedXForwardedValues.Contains(xForwarded)
            )
            {
                normalized.Add(new Dictionary<string, string> { ["X-Forwarded"] = "Set" });
                changed = true;
            }
            else
            {
                normalized.Add(transform);
            }
        }

        return changed ? route with { Transforms = normalized } : route;
    }

    /// <summary>
    /// Converts the domain-model <see cref="Models.HealthCheckConfig"/> to a native YARP health check config.
    /// </summary>
    public static HealthCheckConfig? BuildClusterHealthCheck(Models.HealthCheckConfig? config)
    {
        if (config == null)
            return null;

        return new HealthCheckConfig
        {
            Active = config.Active
                ? new ActiveHealthCheckConfig
                {
                    Enabled = true,
                    Interval = config.Interval,
                    Timeout = config.Timeout,
                    Path = config.Endpoint ?? "/health",
                }
                : null,
            Passive = config.Passive
                ? new PassiveHealthCheckConfig
                {
                    Enabled = true,
                    Policy = config.PassivePolicy ?? "ConsecutiveFailures",
                    ReactivationPeriod = config.PassiveReactivationPeriod,
                }
                : null,
        };
    }
}
