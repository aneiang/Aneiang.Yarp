namespace Aneiang.Yarp.Storage.Entities;

/// <summary>
/// One auto-mitigation rule. DryRun defaults to true: a policy never touches live traffic
/// until an operator explicitly disables dry-run for it.
/// </summary>
public sealed class AutoMitigationPolicyEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string ScopeKind { get; set; } = "Global";
    public string? Scope { get; set; }
    public string? ClusterId { get; set; }
    public string Trigger { get; set; } = "GatewayErrorRate";
    public double Threshold { get; set; } = 0.1;
    public int WindowSeconds { get; set; } = 60;
    public int ForSeconds { get; set; } = 60;
    public int MinSamples { get; set; } = 20;
    public string Action { get; set; } = "DrainDestination";
    public string? ActionValue { get; set; }
    public int MaxStepPercent { get; set; } = 50;
    public int CooldownSeconds { get; set; } = 300;
    public bool DryRun { get; set; } = true;
    public string CreatedBy { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string? LastExecutedAt { get; set; }
    public string? LastAction { get; set; }
}

/// <summary>Immutable record of one decision or action taken by the mitigation loop.</summary>
public sealed class AutoMitigationActionEntity
{
    public long Id { get; set; }
    public string PolicyId { get; set; } = string.Empty;
    public string ScopeKind { get; set; } = string.Empty;
    public string? Scope { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Target { get; set; }
    public string Mode { get; set; } = "dry-run";
    public bool Success { get; set; }
    public string? Message { get; set; }
    public double? MetricValue { get; set; }
    public long? BeforeVersion { get; set; }
    public long? AfterVersion { get; set; }
    public string? DetailsJson { get; set; }
    public string ExecutedAt { get; set; } = string.Empty;
}
