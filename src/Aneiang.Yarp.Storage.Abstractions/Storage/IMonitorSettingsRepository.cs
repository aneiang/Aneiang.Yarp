namespace Aneiang.Yarp.Storage;

/// <summary>Persisted thresholds for interface and service monitoring.</summary>
public class MonitorSettings
{
    public int SlowThresholdMs { get; set; } = 2000;
    public int WindowMinutes { get; set; } = 5;
    public int Offline502Threshold { get; set; } = 3;
    public int TimelineHours { get; set; } = 12;
    public int BucketMinutes { get; set; } = 5;
}

/// <summary>Repository for monitor settings; the whole document is stored as one JSON row.</summary>
public interface IMonitorSettingsRepository
{
    Task<MonitorSettings> GetAsync(CancellationToken ct = default);
    Task SaveAsync(MonitorSettings settings, CancellationToken ct = default);
}
