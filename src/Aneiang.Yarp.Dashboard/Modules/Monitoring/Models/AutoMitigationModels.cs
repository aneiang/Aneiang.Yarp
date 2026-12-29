using System.Text.Json.Serialization;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MitigationScopeKind
{
    Global = 0,
    Cluster = 1,
    Route = 2,
    Destination = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MitigationTrigger
{
    GatewayErrorRate = 0,
    ErrorRate = 1,
    LatencyP99 = 2,
    ConsecutiveTimeouts = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MitigationActionKind
{
    DrainDestination = 0,
    RestoreDestination = 1,
    SwitchTimeout = 2,
    ApplyRateLimit = 3,
}

/// <summary>One auto-mitigation rule (API representation).</summary>
public sealed record AutoMitigationPolicy
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public MitigationScopeKind ScopeKind { get; init; } = MitigationScopeKind.Global;
    public string? Scope { get; init; }
    public string? ClusterId { get; init; }
    public MitigationTrigger Trigger { get; init; } = MitigationTrigger.GatewayErrorRate;
    public double Threshold { get; init; } = 0.1;
    public int WindowSeconds { get; init; } = 60;
    public int ForSeconds { get; init; } = 60;
    public int MinSamples { get; init; } = 20;
    public MitigationActionKind Action { get; init; } = MitigationActionKind.DrainDestination;
    public string? ActionValue { get; init; }
    public int MaxStepPercent { get; init; } = 50;
    public int CooldownSeconds { get; init; } = 300;
    public bool DryRun { get; init; } = true;
    public string CreatedBy { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastExecutedAt { get; init; }
    public string? LastAction { get; init; }

    /// <summary>Validates the rule before it is persisted; returns human-readable errors.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name))
            errors.Add("Name is required");
        if (Threshold <= 0)
            errors.Add("Threshold must be positive");
        if (Trigger == MitigationTrigger.ErrorRate || Trigger == MitigationTrigger.GatewayErrorRate)
        {
            if (Threshold > 1)
                errors.Add("Error rate threshold must be <= 1 (ratio)");
        }
        if (WindowSeconds < 10 || WindowSeconds > 3600)
            errors.Add("WindowSeconds must be between 10 and 3600");
        if (ForSeconds < 0 || ForSeconds > 600)
            errors.Add("ForSeconds must be between 0 and 600");
        if (MinSamples < 1)
            errors.Add("MinSamples must be >= 1");
        if (MaxStepPercent < 1 || MaxStepPercent > 50)
            errors.Add("MaxStepPercent must be between 1 and 50 (never drain a whole cluster)");
        if (CooldownSeconds < 0)
            errors.Add("CooldownSeconds must be >= 0");
        if (Action == MitigationActionKind.SwitchTimeout)
        {
            if (!double.TryParse(ActionValue, out var seconds) || seconds <= 0 || seconds > 600)
                errors.Add("SwitchTimeout requires ActionValue in seconds (1..600)");
        }
        if (ScopeKind != MitigationScopeKind.Global && string.IsNullOrWhiteSpace(Scope))
            errors.Add("Scope is required for non-global rules");
        return errors;
    }
}

/// <summary>Window measurement behind a mitigation decision.</summary>
public sealed record MitigationMeasurement(
    double Value,
    long Samples,
    int ObservedSeconds,
    string? TopDestination = null,
    double TopDestinationShare = 0,
    bool Truncated = false
);

/// <summary>Decision produced by the local deterministic evaluator.</summary>
public sealed record AutoMitigationDecision(
    string PolicyId,
    MitigationActionKind Action,
    string? Target,
    string? ClusterId,
    double Value,
    long Samples,
    bool DryRun,
    bool CanExecute,
    string Reason,
    string? ActionValue = null
);

/// <summary>Outcome of executing or dry-running a decision.</summary>
public sealed record AutoMitigationActionResult(
    bool Success,
    bool DryRun,
    string Message,
    long? BeforeVersion,
    long? AfterVersion,
    string? Target
);
