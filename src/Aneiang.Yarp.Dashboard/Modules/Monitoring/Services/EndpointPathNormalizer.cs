namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;

/// <summary>
/// Collapses concrete request paths into their YARP route template, so that
/// /api/orders/1 and /api/orders/2 become the single endpoint /api/orders/{id}.
/// A path with no matching route pattern is returned unchanged.
/// </summary>
public static class EndpointPathNormalizer
{
    /// <summary>
    /// Normalize an upstream path against a YARP Match.Path pattern.
    /// Query strings are ignored; catch-all parameters consume the remaining segments.
    /// </summary>
    public static string Normalize(string? path, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "(unknown)";

        var cleanPath = StripQuery(path.Trim());
        if (string.IsNullOrWhiteSpace(pattern))
            return cleanPath;

        var cleanPattern = StripQuery(pattern.Trim());
        if (cleanPattern.Length == 0 || cleanPattern[0] != '/')
            return cleanPath;

        var pathParts = cleanPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var patternParts = cleanPattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (patternParts.Length == 0)
            return "/";

        var result = new List<string>(patternParts.Length);
        for (var i = 0; i < pathParts.Length; i++)
        {
            if (i < patternParts.Length)
            {
                var part = patternParts[i];
                if (
                    !IsParameter(part)
                    && !string.Equals(part, pathParts[i], StringComparison.OrdinalIgnoreCase)
                )
                {
                    // Literal segment does not match: this pattern is not the one that served
                    // the request, so collapsing would silently merge unrelated endpoints.
                    return cleanPath;
                }
                result.Add(IsParameter(part) ? part : pathParts[i]);
                continue;
            }

            // Path is longer than the pattern. Only a catch-all can absorb the rest.
            var last = patternParts[^1];
            if (IsCatchAll(last))
            {
                result.RemoveAt(result.Count - 1);
                result.Add(last);
            }
            else
            {
                // More segments than the pattern and no catch-all: not a match.
                return cleanPath;
            }
        }

        // Path shorter than the pattern: keep the template for the missing tail only when
        // those segments are parameters; otherwise the pattern did not really match.
        for (var i = pathParts.Length; i < patternParts.Length; i++)
        {
            if (!IsParameter(patternParts[i]))
                return cleanPath;
            result.Add(patternParts[i]);
        }

        return "/" + string.Join("/", result);
    }

    /// <summary>Both {id} and {**rest} are treated as parameters.</summary>
    private static bool IsParameter(string segment) =>
        segment.Length > 2 && segment[0] == '{' && segment[^1] == '}';

    private static bool IsCatchAll(string segment) =>
        segment.StartsWith("{**", StringComparison.Ordinal) && segment.EndsWith('}');

    private static string StripQuery(string value)
    {
        var index = value.IndexOf('?');
        return index >= 0 ? value[..index] : value;
    }
}
