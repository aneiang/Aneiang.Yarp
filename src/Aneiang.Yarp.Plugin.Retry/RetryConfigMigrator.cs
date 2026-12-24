using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Plugins.Retry;

/// <summary>
/// Migrates request-retry config from schema v1 to v2.
/// v2 renames <c>backoffBaseMs</c> to <c>initialBackoffMs</c> and adds <c>maxBackoffMs</c>.
/// </summary>
public sealed class RetryConfigMigrator : IPluginConfigurationMigrator
{
    public string PluginId => "request-retry";
    public int FromVersion => 1;
    public int ToVersion => 2;

    public bool TryMigrate(string configJson, out string migratedConfigJson, out string error) =>
        PluginConfigurationMigrationHelper.TryMigrate(
            configJson,
            out migratedConfigJson,
            out error,
            (doc, writer) =>
            {
                long? oldBackoffBaseMs = null;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.NameEquals("backoffBaseMs"))
                    {
                        oldBackoffBaseMs = prop.Value.GetInt64();
                        writer.WriteNumber("initialBackoffMs", oldBackoffBaseMs.Value);
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }

                if (
                    !doc.RootElement.TryGetProperty("initialBackoffMs", out _)
                    && !doc.RootElement.TryGetProperty("backoffBaseMs", out _)
                )
                {
                    writer.WriteNumber("initialBackoffMs", 100);
                }

                if (!doc.RootElement.TryGetProperty("maxBackoffMs", out _))
                {
                    var baseMs = oldBackoffBaseMs ?? 100;
                    writer.WriteNumber("maxBackoffMs", baseMs * 10);
                }
            }
        );
}
