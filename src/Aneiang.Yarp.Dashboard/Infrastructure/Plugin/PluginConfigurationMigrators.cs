using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Plugin;

// These migrators now live with the plugins that own the schema (see each plugin project).
// The wrappers below delegate to them so code compiled against the Dashboard namespace keeps
// working. New code should reference the plugin-namespace implementations directly.

/// <summary>Compatibility wrapper for the circuit-breaker schema migrator.</summary>
public sealed class CircuitBreakerConfigMigrator : IPluginConfigurationMigrator
{
    private readonly Aneiang.Yarp.Plugins.CircuitBreaker.CircuitBreakerConfigMigrator _inner =
        new();

    public string PluginId => _inner.PluginId;
    public int FromVersion => _inner.FromVersion;
    public int ToVersion => _inner.ToVersion;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        _inner.TryMigrate(configJson, out migratedConfigJson, out error);
}

/// <summary>Compatibility wrapper for the request-retry schema migrator.</summary>
public sealed class RetryConfigMigrator : IPluginConfigurationMigrator
{
    private readonly Aneiang.Yarp.Plugins.Retry.RetryConfigMigrator _inner = new();

    public string PluginId => _inner.PluginId;
    public int FromVersion => _inner.FromVersion;
    public int ToVersion => _inner.ToVersion;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        _inner.TryMigrate(configJson, out migratedConfigJson, out error);
}

/// <summary>Compatibility wrapper for the WAF schema migrator.</summary>
public sealed class WafConfigMigrator : IPluginConfigurationMigrator
{
    private readonly Aneiang.Yarp.Plugins.Waf.WafConfigMigrator _inner = new();

    public string PluginId => _inner.PluginId;
    public int FromVersion => _inner.FromVersion;
    public int ToVersion => _inner.ToVersion;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        _inner.TryMigrate(configJson, out migratedConfigJson, out error);
}

/// <summary>Compatibility wrapper for the rate-limit schema migrator.</summary>
public sealed class RateLimitConfigMigrator : IPluginConfigurationMigrator
{
    private readonly Aneiang.Yarp.Plugins.RateLimit.RateLimitConfigMigrator _inner = new();

    public string PluginId => _inner.PluginId;
    public int FromVersion => _inner.FromVersion;
    public int ToVersion => _inner.ToVersion;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        _inner.TryMigrate(configJson, out migratedConfigJson, out error);
}

/// <summary>Compatibility wrapper for the proxy-log schema migrator.</summary>
public sealed class ProxyLogConfigMigrator : IPluginConfigurationMigrator
{
    private readonly Aneiang.Yarp.Plugins.ProxyLog.ProxyLogConfigMigrator _inner = new();

    public string PluginId => _inner.PluginId;
    public int FromVersion => _inner.FromVersion;
    public int ToVersion => _inner.ToVersion;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        _inner.TryMigrate(configJson, out migratedConfigJson, out error);
}
