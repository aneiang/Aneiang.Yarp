using System.Text.Json;
using Aneiang.Yarp.Plugins;
using Aneiang.Yarp.Plugins.CircuitBreaker;
using Aneiang.Yarp.Plugins.ProxyLog;
using Aneiang.Yarp.Plugins.RateLimit;
using Aneiang.Yarp.Plugins.Retry;
using Aneiang.Yarp.Plugins.Waf;
using Xunit;

namespace Aneiang.Yarp.UnitTests;

/// <summary>
/// Guards the batch-3 move of plugin config migrators from Dashboard into their owning
/// plugin projects. Verifies the real implementations migrate v1->v2 correctly and that
/// the Dashboard compatibility shells delegate to the very same behaviour.
/// </summary>
public class PluginConfigMigratorTests
{
    private static bool HasProperty(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out _);
    }

    [Fact]
    public void RetryMigrator_RenamesBackoffAndAddsMax()
    {
        IPluginConfigurationMigrator m = new RetryConfigMigrator();
        var ok = m.TryMigrate("{\"backoffBaseMs\":250}", out var result, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(250, doc.RootElement.GetProperty("initialBackoffMs").GetInt64());
        Assert.Equal(2500, doc.RootElement.GetProperty("maxBackoffMs").GetInt64());
        Assert.False(doc.RootElement.TryGetProperty("backoffBaseMs", out _));
    }

    [Fact]
    public void CircuitBreakerMigrator_AddsNewFields_KeepingOriginals()
    {
        IPluginConfigurationMigrator m = new CircuitBreakerConfigMigrator();
        var ok = m.TryMigrate("{\"failureRateThreshold\":50}", out var result, out var error);

        Assert.True(ok, error);
        Assert.True(HasProperty(result, "failureRateThreshold"));
        Assert.True(HasProperty(result, "circuitOpenStatusCodes"));
        Assert.True(HasProperty(result, "onOpenWebhookUrl"));
    }

    [Fact]
    public void WafMigrator_AddsNewDefaults()
    {
        IPluginConfigurationMigrator m = new WafConfigMigrator();
        var ok = m.TryMigrate("{\"enabled\":true}", out var result, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(result);
        Assert.False(doc.RootElement.GetProperty("enableBotDetection").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("enableRateLimitIntegration").GetBoolean());
        Assert.Equal("Block", doc.RootElement.GetProperty("blockedAction").GetString());
    }

    [Fact]
    public void RateLimitMigrator_AddsNewFields()
    {
        IPluginConfigurationMigrator m = new RateLimitConfigMigrator();
        var ok = m.TryMigrate("{\"limit\":100}", out var result, out var error);

        Assert.True(ok, error);
        Assert.True(HasProperty(result, "ipHeaderName"));
        Assert.True(HasProperty(result, "exemptIps"));
    }

    [Fact]
    public void ProxyLogMigrator_AddsNewDefaults()
    {
        IPluginConfigurationMigrator m = new ProxyLogConfigMigrator();
        var ok = m.TryMigrate("{\"enabled\":true}", out var result, out var error);

        Assert.True(ok, error);
        using var doc = JsonDocument.Parse(result);
        Assert.False(doc.RootElement.GetProperty("captureGrpcMetadata").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("redactAuthorizationHeader").GetBoolean());
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("circuitbreaker")]
    [InlineData("waf")]
    [InlineData("ratelimit")]
    [InlineData("proxylog")]
    public void DashboardCompatibilityShell_DelegatesToPluginImplementation(string which)
    {
        IPluginConfigurationMigrator real = which switch
        {
            "retry" => new RetryConfigMigrator(),
            "circuitbreaker" => new CircuitBreakerConfigMigrator(),
            "waf" => new WafConfigMigrator(),
            "ratelimit" => new RateLimitConfigMigrator(),
            "proxylog" => new ProxyLogConfigMigrator(),
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };
        IPluginConfigurationMigrator shell = which switch
        {
            "retry" => new Aneiang.Yarp.Dashboard.Infrastructure.Plugin.RetryConfigMigrator(),
            "circuitbreaker" =>
                new Aneiang.Yarp.Dashboard.Infrastructure.Plugin.CircuitBreakerConfigMigrator(),
            "waf" => new Aneiang.Yarp.Dashboard.Infrastructure.Plugin.WafConfigMigrator(),
            "ratelimit" =>
                new Aneiang.Yarp.Dashboard.Infrastructure.Plugin.RateLimitConfigMigrator(),
            "proxylog" => new Aneiang.Yarp.Dashboard.Infrastructure.Plugin.ProxyLogConfigMigrator(),
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        const string input =
            "{\"backoffBaseMs\":250,\"failureRateThreshold\":50,\"enabled\":true,\"limit\":100}";
        Assert.Equal(real.PluginId, shell.PluginId);
        Assert.Equal(real.FromVersion, shell.FromVersion);
        Assert.Equal(real.ToVersion, shell.ToVersion);
        Assert.True(real.TryMigrate(input, out var realOut, out _));
        Assert.True(shell.TryMigrate(input, out var shellOut, out _));
        Assert.Equal(realOut, shellOut);
    }
}
