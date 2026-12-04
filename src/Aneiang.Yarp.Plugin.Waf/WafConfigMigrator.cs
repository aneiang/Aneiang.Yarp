using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Plugins.Waf;

/// <summary>
/// Migrates WAF config from schema v1 to v2.
/// v2 adds <c>enableBotDetection</c>, <c>enableRateLimitIntegration</c> and <c>blockedAction</c>.
/// </summary>
public sealed class WafConfigMigrator : IPluginConfigurationMigrator
{
    public string PluginId => "waf";
    public int FromVersion => 1;
    public int ToVersion => 2;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        PluginConfigurationMigrationHelper.TryMigrate(
            configJson,
            out migratedConfigJson,
            out error,
            (doc, writer) =>
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                    prop.WriteTo(writer);

                if (!doc.RootElement.TryGetProperty("enableBotDetection", out _))
                    writer.WriteBoolean("enableBotDetection", false);

                if (!doc.RootElement.TryGetProperty("enableRateLimitIntegration", out _))
                    writer.WriteBoolean("enableRateLimitIntegration", false);

                if (!doc.RootElement.TryGetProperty("blockedAction", out _))
                    writer.WriteString("blockedAction", "Block");
            }
        );
}
