using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Plugins.RateLimit;

/// <summary>
/// Migrates rate-limit config from schema v1 to v2.
/// v2 adds <c>ipHeaderName</c> for custom IP extraction and <c>exemptIps</c> list.
/// </summary>
public sealed class RateLimitConfigMigrator : IPluginConfigurationMigrator
{
    public string PluginId => "rate-limit";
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

                if (!doc.RootElement.TryGetProperty("ipHeaderName", out _))
                    writer.WriteNull("ipHeaderName");

                if (!doc.RootElement.TryGetProperty("exemptIps", out _))
                {
                    writer.WriteStartArray("exemptIps");
                    writer.WriteEndArray();
                }
            }
        );
}
