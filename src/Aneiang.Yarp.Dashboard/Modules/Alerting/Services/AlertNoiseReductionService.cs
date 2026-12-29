using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aneiang.Yarp.Dashboard.Modules.Alerting.Models;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Alerting.Services;

/// <summary>Scheduled silence window for a scope (local gateway time).</summary>
public sealed record AlertMaintenanceWindow
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public AlertScopeKind ScopeKind { get; init; } = AlertScopeKind.Cluster;
    public string? Scope { get; init; }
    public int StartHour { get; init; }
    public int EndHour { get; init; }

    /// <summary>Comma-separated day numbers: 0=Sunday … 6=Saturday. Empty = every day.</summary>
    public string DaysOfWeek { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public string? Reason { get; init; }
}

/// <summary>Outcome of noise-reduction evaluation for one candidate notification.</summary>
public sealed record NoiseDecision(
    bool Suppressed,
    string Reason,
    string Fingerprint,
    bool DowngradedToInfo,
    int BatchedCount
);

public sealed record AlertNoiseStats(
    long Delivered,
    long SuppressedByDependency,
    long SuppressedByMaintenance,
    long Batched,
    double CompressionRatio
)
{
    public long TotalCandidates =>
        Delivered + SuppressedByDependency + SuppressedByMaintenance + Batched;
};

/// <summary>
/// Deterministic, local alert convergence: root-cause fingerprints, dependency suppression,
/// a 30-second batch window and maintenance windows. No external service required.
/// </summary>
public sealed class AlertNoiseReductionService
{
    public const int BatchWindowSeconds = 30;

    private static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IDynamicYarpConfigService? _config;
    private readonly IProxyLogRepository? _logs;
    private readonly ILogger<AlertNoiseReductionService>? _logger;
    private readonly string _path;
    private readonly object _gate = new();

    private readonly List<AlertMaintenanceWindow> _windows = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSent = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, int> _batchCounts = new(StringComparer.Ordinal);

    private long _delivered;
    private long _suppressedDependency;
    private long _suppressedMaintenance;
    private long _batched;

    public AlertNoiseReductionService(
        IOptions<StorageOptions> storage,
        IDynamicYarpConfigService? config = null,
        IProxyLogRepository? logs = null,
        ILogger<AlertNoiseReductionService>? logger = null
    )
    {
        _config = config;
        _logs = logs;
        _logger = logger;
        _path = ResolvePath(storage.Value);
        Load();
    }

    public IReadOnlyList<AlertMaintenanceWindow> GetWindows()
    {
        lock (_gate)
            return _windows.ToArray();
    }

    public void SaveWindow(AlertMaintenanceWindow window)
    {
        if (string.IsNullOrWhiteSpace(window.Id))
            window = window with { Id = Guid.NewGuid().ToString("N") };
        lock (_gate)
        {
            _windows.RemoveAll(w =>
                string.Equals(w.Id, window.Id, StringComparison.OrdinalIgnoreCase)
            );
            _windows.Add(window);
            Persist();
        }
    }

    public bool DeleteWindow(string id)
    {
        lock (_gate)
        {
            var removed =
                _windows.RemoveAll(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase))
                > 0;
            if (removed)
                Persist();
            return removed;
        }
    }

    /// <summary>
    /// Stable root-cause fingerprint for one rule/incident. Kept to scope + kind rather than
    /// individual log samples so a transient change in the top failing destination cannot
    /// split one incident into repeated notifications; sample-level cause is added to the body.
    /// </summary>
    public static string BuildFingerprint(MetricAlertRule rule, MetricAlertIncident incident)
    {
        var scope = string.IsNullOrWhiteSpace(rule.Scope) ? "all" : rule.Scope.Trim();
        return rule.ScopeKind switch
        {
            AlertScopeKind.Cluster => $"cluster:{scope}:{rule.Kind}",
            AlertScopeKind.Route => $"route:{scope}:{rule.Kind}",
            _ => $"global:{rule.Kind}",
        };
    }

    /// <summary>
    /// Decides whether a notification should be delivered, suppressed or downgraded.
    /// Call <see cref="RecordDelivery"/> after the message is actually sent.
    /// </summary>
    public NoiseDecision Evaluate(
        MetricAlertRule rule,
        MetricAlertIncident incident,
        IReadOnlyList<(MetricAlertRule Rule, MetricAlertIncident Incident)> activeIncidents,
        DateTimeOffset now
    )
    {
        var fingerprint = BuildFingerprint(rule, incident);

        if (IsInMaintenance(rule, now))
        {
            // A maintenance window must never hide a Critical incident; it only quiets
            // Warning/Info noise so an operator cannot accidentally silence every alert.
            if (rule.Severity == AlertSeverity.Critical)
                return new NoiseDecision(
                    false,
                    "critical bypasses maintenance window",
                    fingerprint,
                    false,
                    0
                );
            Interlocked.Increment(ref _suppressedMaintenance);
            return new NoiseDecision(true, "maintenance window", fingerprint, false, 0);
        }

        // Dependency suppression: a Cluster-level firing explains its Routes; a Global rule
        // explained by any Cluster firing is downgraded to Info rather than dropped.
        var clusterFirings = activeIncidents
            .Where(x =>
                x.Incident.State == AlertIncidentState.Firing
                && x.Rule.ScopeKind == AlertScopeKind.Cluster
            )
            .ToList();

        if (rule.ScopeKind == AlertScopeKind.Route && !string.IsNullOrWhiteSpace(rule.Scope))
        {
            var owner = ResolveCluster(rule.Scope!);
            if (
                owner is not null
                && clusterFirings.Any(x =>
                    string.Equals(x.Rule.Scope, owner, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                Interlocked.Increment(ref _suppressedDependency);
                return new NoiseDecision(
                    true,
                    $"suppressed by cluster '{owner}' firing",
                    fingerprint,
                    false,
                    0
                );
            }
        }

        if (rule.ScopeKind == AlertScopeKind.Cluster)
        {
            var sameClusterDifferentKind = clusterFirings.FirstOrDefault(x =>
                string.Equals(x.Rule.Scope, rule.Scope, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(x.Rule.Id, rule.Id, StringComparison.Ordinal)
                && x.Incident.Id != incident.Id
            );
            if (sameClusterDifferentKind.Rule is not null)
            {
                Interlocked.Increment(ref _suppressedDependency);
                return new NoiseDecision(
                    true,
                    $"grouped with cluster '{rule.Scope}' incident",
                    fingerprint,
                    false,
                    0
                );
            }
        }

        if (rule.ScopeKind == AlertScopeKind.Global && clusterFirings.Count > 0)
        {
            return new NoiseDecision(
                false,
                $"downgraded: explained by {clusterFirings.Count} cluster incident(s)",
                fingerprint,
                true,
                0
            );
        }

        // 30s batch window per fingerprint: one notification per root cause.
        if (
            _lastSent.TryGetValue(fingerprint, out var last)
            && now - last < TimeSpan.FromSeconds(BatchWindowSeconds)
        )
        {
            var count = _batchCounts.AddOrUpdate(fingerprint, 1, (_, n) => n + 1);
            Interlocked.Increment(ref _batched);
            return new NoiseDecision(true, "batched in 30s window", fingerprint, false, count);
        }

        return new NoiseDecision(false, "deliver", fingerprint, false, 0);
    }

    /// <summary>Marks a fingerprint delivered so the batch window starts.</summary>
    public void RecordDelivery(string fingerprint, DateTimeOffset now)
    {
        _lastSent[fingerprint] = now;
        _batchCounts.TryRemove(fingerprint, out _);
        Interlocked.Increment(ref _delivered);
    }

    /// <summary>Appends affected route count, sample TraceId and relative dashboard deep links.</summary>
    public async Task<string> EnrichMessageAsync(
        MetricAlertRule rule,
        MetricAlertIncident incident,
        string baseMessage,
        CancellationToken ct = default
    )
    {
        var affectedRoutes = 0;
        string? sampleTrace = null;
        string? sampleCause = null;
        try
        {
            if (_config is not null)
            {
                var routes = _config.GetRoutes();
                affectedRoutes = string.IsNullOrWhiteSpace(rule.Scope)
                    ? routes.Count
                    : rule.ScopeKind switch
                    {
                        AlertScopeKind.Cluster => routes.Count(r =>
                            string.Equals(
                                r.ClusterId,
                                rule.Scope,
                                StringComparison.OrdinalIgnoreCase
                            )
                        ),
                        AlertScopeKind.Route => 1,
                        _ => routes.Count,
                    };
            }
            if (_logs is not null)
            {
                var (rows, _) = await _logs.SearchRequestsAsync(
                    new ProxyLogRequestQuery
                    {
                        RouteId = rule.ScopeKind == AlertScopeKind.Route ? rule.Scope : null,
                        ClusterId = rule.ScopeKind == AlertScopeKind.Cluster ? rule.Scope : null,
                        Page = 1,
                        PageSize = 20,
                        BypassCountCache = true,
                    },
                    ct
                );
                sampleTrace = rows.FirstOrDefault(r =>
                    !string.IsNullOrWhiteSpace(r.TraceId)
                )?.TraceId;
                var failed = rows.FirstOrDefault(r =>
                    !string.IsNullOrWhiteSpace(r.GatewayError) || (r.StatusCode ?? 0) >= 500
                );
                if (failed is not null)
                    sampleCause = !string.IsNullOrWhiteSpace(failed.GatewayError)
                        ? failed.GatewayError.Trim()
                        : failed.Destination;
            }
        }
        catch
        {
            // Enrichment is best-effort; the core alert text must still be delivered.
        }

        var prefix = DashboardPagesController.RoutePrefix;
        var links = new List<string> { $"Incident: /{prefix}/logs" };
        if (!string.IsNullOrWhiteSpace(sampleTrace))
            links[0] += "?incidentTraceId=" + Uri.EscapeDataString(sampleTrace!);
        links.Add($"Archive: /{prefix}/archives");
        links.Add($"Mitigate: /{prefix}/auto-mitigation");

        var causeText = string.IsNullOrWhiteSpace(sampleCause)
            ? string.Empty
            : $" Recent failure: {sampleCause}.";

        return $"{baseMessage} Fingerprint: {BuildFingerprint(rule, incident)}."
            + $" Affected routes: {affectedRoutes}."
            + causeText
            + " "
            + string.Join(" | ", links);
    }

    /// <summary>Whether a rule falls inside an enabled maintenance window.</summary>
    public bool IsInMaintenance(MetricAlertRule rule, DateTimeOffset now)
    {
        var local = now.ToLocalTime();
        lock (_gate)
        {
            foreach (var w in _windows)
            {
                if (!w.Enabled || !MatchesScope(w, rule))
                    continue;
                var days = ParseDays(w.DaysOfWeek);
                if (days.Count > 0 && !days.Contains((int)local.DayOfWeek))
                    continue;

                var hour = local.Hour;
                var inRange =
                    w.StartHour <= w.EndHour
                        ? hour >= w.StartHour && hour < w.EndHour
                        : hour >= w.StartHour || hour < w.EndHour;
                if (inRange)
                    return true;
            }
        }
        return false;
    }

    public AlertNoiseStats GetStats()
    {
        var delivered = Interlocked.Read(ref _delivered);
        var dep = Interlocked.Read(ref _suppressedDependency);
        var maint = Interlocked.Read(ref _suppressedMaintenance);
        var batched = Interlocked.Read(ref _batched);
        var suppressed = dep + maint + batched;
        return new AlertNoiseStats(
            delivered,
            dep,
            maint,
            batched,
            delivered > 0 ? (delivered + suppressed) / (double)delivered : 1
        );
    }

    private string? ResolveCluster(string routeId) =>
        _config
            ?.GetRoutes()
            .FirstOrDefault(r =>
                string.Equals(r.RouteId, routeId, StringComparison.OrdinalIgnoreCase)
            )
            ?.ClusterId;

    private static bool MatchesScope(AlertMaintenanceWindow w, MetricAlertRule rule)
    {
        if (w.ScopeKind == AlertScopeKind.Global)
            return true;
        if (w.ScopeKind != rule.ScopeKind)
            return false;
        return string.IsNullOrWhiteSpace(w.Scope)
            || string.Equals(w.Scope, rule.Scope, StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<int> ParseDays(string days)
    {
        var set = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(days))
            return set;
        foreach (var part in days.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), out var d) && d is >= 0 and <= 6)
                set.Add(d);
        }
        return set;
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!System.IO.File.Exists(_path))
                    return;
                var json = System.IO.File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<List<AlertMaintenanceWindow>>(
                    json,
                    FileJson
                );
                if (loaded is not null)
                    _windows.AddRange(loaded);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Alert noise-reduction config at {Path} could not be read",
                    _path
                );
            }
        }
    }

    private void Persist()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                System.IO.Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(_windows, FileJson));
            System.IO.File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Alert noise-reduction config could not be written to {Path}",
                _path
            );
        }
    }

    private static string ResolvePath(StorageOptions storage)
    {
        var dbFileName = "gateway-store.db";
        var connStr = storage?.Sqlite?.ConnectionString;
        if (!string.IsNullOrEmpty(connStr))
        {
            var idx = connStr.IndexOf("Data Source=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var start = idx + "Data Source=".Length;
                var end = connStr.IndexOf(';', start);
                dbFileName = connStr[start..(end < 0 ? connStr.Length : end)].Trim();
                if (!System.IO.Path.IsPathRooted(dbFileName))
                    dbFileName = System.IO.Path.GetFullPath(dbFileName);
            }
        }
        var dir = System.IO.Path.GetDirectoryName(dbFileName);
        if (string.IsNullOrEmpty(dir))
            dir = AppContext.BaseDirectory;
        return System.IO.Path.Combine(dir, "alert-noise-reduction.json");
    }
}
