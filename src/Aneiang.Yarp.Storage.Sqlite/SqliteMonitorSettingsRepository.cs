using System.Text.Json;
using Aneiang.Yarp.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// SQLite implementation of <see cref="IMonitorSettingsRepository"/>.
/// Stores the settings document as one JSON row (created by Migration017).
/// </summary>
public sealed class SqliteMonitorSettingsRepository : IMonitorSettingsRepository
{
    private const string SettingsKey = "settings";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly SqliteConnectionFactory _connections;
    private readonly ILogger<SqliteMonitorSettingsRepository> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteMonitorSettingsRepository(
        SqliteConnectionFactory connections,
        ILogger<SqliteMonitorSettingsRepository> logger
    )
    {
        _connections = connections;
        _logger = logger;
    }

    private async ValueTask EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
            return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized)
                return;
            await SqliteRepositoryInitializer.EnsureTableExistsAsync(
                _connections,
                "monitor_settings",
                ct
            );
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<MonitorSettings> GetAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM monitor_settings WHERE Key = @key";
        cmd.Parameters.AddWithValue("@key", SettingsKey);

        var json = await cmd.ExecuteScalarAsync(ct) as string;
        if (string.IsNullOrWhiteSpace(json))
            return new MonitorSettings();

        try
        {
            return JsonSerializer.Deserialize<MonitorSettings>(json, JsonOptions)
                ?? new MonitorSettings();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Monitor settings JSON is corrupted - returning defaults");
            return new MonitorSettings();
        }
    }

    public async Task SaveAsync(MonitorSettings settings, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        ArgumentNullException.ThrowIfNull(settings);
        var json = JsonSerializer.Serialize(settings, JsonOptions);

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO monitor_settings (Key, Value, UpdatedAt)
            VALUES (@key, @value, datetime('now'))
            ON CONFLICT(Key) DO UPDATE SET Value = @value, UpdatedAt = datetime('now')
            """;
        cmd.Parameters.AddWithValue("@key", SettingsKey);
        cmd.Parameters.AddWithValue("@value", json);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
