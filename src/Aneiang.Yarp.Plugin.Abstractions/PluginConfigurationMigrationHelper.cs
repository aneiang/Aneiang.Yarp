using System.Text;
using System.Text.Json;

namespace Aneiang.Yarp.Plugins;

/// <summary>
/// Shared JSON rewrite primitive for plugin configuration migrations.
/// Each plugin owns its migration rules; only this mechanical parse/serialize shell is shared.
/// </summary>
public static class PluginConfigurationMigrationHelper
{
    public delegate void MigrateAction(JsonDocument doc, Utf8JsonWriter writer);

    /// <summary>
    /// Parses <paramref name="configJson"/>, lets <paramref name="action"/> rewrite the object,
    /// and returns the serialized result. Never throws; failures are reported in
    /// <paramref name="error"/> with the original JSON preserved.
    /// </summary>
    public static bool TryMigrate(
        string configJson,
        out string migratedConfigJson,
        out string error,
        MigrateAction action
    )
    {
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                action(doc, writer);
                writer.WriteEndObject();
                writer.Flush();
            }

            migratedConfigJson = Encoding.UTF8.GetString(ms.ToArray());
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            migratedConfigJson = configJson;
            error = ex.Message;
            return false;
        }
    }
}
