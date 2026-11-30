using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Models;

namespace Aneiang.Yarp.Dashboard.Modules.Environments;

/// <summary>
/// Stable fingerprint of an environment pair, used to bind an approval to the exact state reviewed.
/// </summary>
/// <remarks>
/// Hashes the config inputs, not the rendered diff: an added route has no field-level detail in a
/// diff, so editing it between approval and apply would otherwise keep the same fingerprint and
/// promote unreviewed content. A change on the target side also invalidates the approval, by design.
/// </remarks>
public static class ConfigFingerprint
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Of(GatewayDynamicConfig source, GatewayDynamicConfig target)
    {
        var builder = new StringBuilder();

        Append(builder, "source", source);
        Append(builder, "target", target);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void Append(StringBuilder builder, string label, GatewayDynamicConfig config)
    {
        builder.Append("## ").Append(label).Append('\n');

        foreach (var route in config.Routes.OrderBy(r => r.Config.RouteId, StringComparer.Ordinal))
            builder.Append("R:").Append(JsonSerializer.Serialize(route.Config, Json)).Append('\n');

        foreach (
            var cluster in config.Clusters.OrderBy(c => c.Config.ClusterId, StringComparer.Ordinal)
        )
            builder
                .Append("C:")
                .Append(JsonSerializer.Serialize(cluster.Config, Json))
                .Append('\n');
    }
}
