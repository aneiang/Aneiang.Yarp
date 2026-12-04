using Aneiang.Yarp.Plugins;

namespace Aneiang.Yarp.Plugins.ProxyLog;

/// <summary>
/// Migrates proxy-log config from schema v1 to v2.
/// v2 adds <c>captureGrpcMetadata</c> and <c>redactAuthorizationHeader</c> fields.
/// </summary>
public sealed class ProxyLogConfigMigrator : IPluginConfigurationMigrator
{
    public string PluginId => "proxy-log";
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

                if (!doc.RootElement.TryGetProperty("captureGrpcMetadata", out _))
                    writer.WriteBoolean("captureGrpcMetadata", false);

                if (!doc.RootElement.TryGetProperty("redactAuthorizationHeader", out _))
                    writer.WriteBoolean("redactAuthorizationHeader", true);
            }
        );
}
