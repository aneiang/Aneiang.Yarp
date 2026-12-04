using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Plugins.CircuitBreaker;

/// <summary>
/// Migrates circuit-breaker config from schema v1 to v2.
/// v2 adds <c>circuitOpenStatusCodes</c> and <c>onOpenWebhookUrl</c> fields.
/// </summary>
public sealed class CircuitBreakerConfigMigrator : IPluginConfigurationMigrator
{
    public string PluginId => "circuit-breaker";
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

                if (!doc.RootElement.TryGetProperty("circuitOpenStatusCodes", out _))
                {
                    writer.WriteStartArray("circuitOpenStatusCodes");
                    foreach (var code in new[] { 502, 503, 504 })
                        writer.WriteNumberValue(code);
                    writer.WriteEndArray();
                }

                if (!doc.RootElement.TryGetProperty("onOpenWebhookUrl", out _))
                    writer.WriteString("onOpenWebhookUrl", (string?)null);
            }
        );
}
