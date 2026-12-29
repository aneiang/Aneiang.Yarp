namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Shared destination identity and weight helpers. Keeping origin normalization in one place
/// ensures measurement, mitigation decisions and config planning agree on which node is drained.
/// </summary>
internal static class MitigationDestinationHelper
{
    /// <summary>Counts a destination as drained when its weight metadata is explicitly 0.</summary>
    public static bool IsZeroWeight(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return false;
        foreach (var (key, value) in metadata)
        {
            if (
                key.Equals("weight", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, out var weight)
            )
                return weight == 0;
        }
        return false;
    }

    /// <summary>Normalizes an absolute downstream URL to its authority (scheme://host[:port]).</summary>
    public static string? OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    /// <summary>
    /// Normalizes a log destination origin or a raw address for comparison; falls back to
    /// trimming trailing slashes when the input is not an absolute URL.
    /// </summary>
    public static string? NormalizeOrigin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        return OriginOf(url) ?? url.TrimEnd('/');
    }
}
