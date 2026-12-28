using System.Text.Json;

namespace Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;

/// <summary>
/// Candidate configuration submitted for a dry-run plan. Nothing is published until
/// <see cref="ConfigPlanReport.PlanId"/> is explicitly applied.
/// </summary>
public sealed class ConfigPlanRequest
{
    /// <summary>full (whole ReverseProxy document), route, or cluster.</summary>
    public string Kind { get; set; } = "full";

    /// <summary>
    /// For kind=full: the standard YARP document containing ReverseProxy.Routes/Clusters.
    /// For kind=route / cluster: the single entity configuration object.
    /// </summary>
    public JsonElement Config { get; set; }

    /// <summary>Optional explicit ID for kind=route / cluster; overrides the ID inside Config.</summary>
    public string? Id { get; set; }

    /// <summary>Operator-supplied optimistic version; when set, must equal the live version.</summary>
    public long? ExpectedVersion { get; set; }
}

/// <summary>One finding in a config change plan.</summary>
public sealed record ConfigPlanFinding(
    string Severity,
    string Field,
    string Message,
    string? Hint = null
);

/// <summary>Structural diff between the live configuration and the candidate.</summary>
public sealed class ConfigPlanImpact
{
    public List<string> AddedRoutes { get; set; } = new();
    public List<string> RemovedRoutes { get; set; } = new();
    public List<string> ChangedRoutes { get; set; } = new();
    public List<string> AddedClusters { get; set; } = new();
    public List<string> RemovedClusters { get; set; } = new();
    public List<string> ChangedClusters { get; set; } = new();
    public List<ConfigPlanDestinationDelta> DestinationDeltas { get; set; } = new();

    public bool HasChanges =>
        AddedRoutes.Count > 0
        || RemovedRoutes.Count > 0
        || ChangedRoutes.Count > 0
        || AddedClusters.Count > 0
        || RemovedClusters.Count > 0
        || ChangedClusters.Count > 0;
}

/// <summary>Per-cluster destination additions and removals.</summary>
public sealed class ConfigPlanDestinationDelta
{
    public string ClusterId { get; set; } = string.Empty;
    public List<string> Added { get; set; } = new();
    public List<string> Removed { get; set; } = new();
    public List<string> Changed { get; set; } = new();
}

/// <summary>Estimated traffic share of affected routes over the last 24 hours.</summary>
public sealed class ConfigPlanTrafficEstimate
{
    public int WindowHours { get; set; } = 24;
    public long TotalRequests { get; set; }
    public long AffectedRequests { get; set; }
    public double AffectedPercent { get; set; }
    public List<string> AffectedRouteIds { get; set; } = new();
}

/// <summary>What rollback would restore if the plan is applied.</summary>
public sealed class ConfigPlanRollback
{
    public long TargetVersion { get; set; }
    public string? TargetVersionId { get; set; }
    public string Description { get; set; } = string.Empty;
}

/// <summary>Full dry-run report, cached briefly under PlanId for apply.</summary>
public sealed class ConfigPlanReport
{
    public string PlanId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public long ExpectedVersion { get; set; }
    public long CandidateVersion { get; set; }
    public bool CanApply { get; set; }
    public bool HasErrors { get; set; }
    public ConfigPlanImpact Impact { get; set; } = new();
    public ConfigPlanTrafficEstimate AffectedTraffic { get; set; } = new();
    public List<ConfigPlanFinding> Findings { get; set; } = new();
    public ConfigPlanRollback RollbackPlan { get; set; } = new();

    /// <summary>True when the candidate snapshot compiled without publishing.</summary>
    public bool Compiled { get; set; }
}

/// <summary>Result of applying a previously generated plan.</summary>
public sealed class ConfigPlanApplyResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public long AppliedVersion { get; set; }
}
