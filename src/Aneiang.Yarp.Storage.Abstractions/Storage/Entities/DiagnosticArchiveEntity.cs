namespace Aneiang.Yarp.Storage.Entities;

/// <summary>
/// A saved troubleshooting scene. It keeps the filter that produced the evidence, the
/// snapshot taken at archive time and optional notes, so the scene can still be reviewed
/// after the underlying logs have been rotated out by retention.
/// </summary>
public class DiagnosticArchiveEntity
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;

    /// <summary>Severity label: low / medium / high.</summary>
    public string Severity { get; set; } = "medium";

    /// <summary>Workflow status: open / investigating / resolved.</summary>
    public string Status { get; set; } = "open";

    public string? RootCause { get; set; }
    public string? Notes { get; set; }
    public string? ClusterId { get; set; }
    public string? RouteId { get; set; }
    public string? Method { get; set; }
    public string? Path { get; set; }

    /// <summary>JSON of the history search filter used to build the snapshot.</summary>
    public string FilterJson { get; set; } = "{}";

    /// <summary>JSON summary computed server-side when the archive was created.</summary>
    public string SummaryJson { get; set; } = "{}";

    /// <summary>JSON summary computed on the last recheck; null until rechecked.</summary>
    public string? RecheckSummaryJson { get; set; }

    public DateTime? RecheckedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
