namespace Aneiang.Yarp.Storage;

/// <summary>
/// Single source of truth for the troubleshooting error taxonomy shared by aggregation,
/// monitoring and history queries.
/// Gateway error: the gateway could not complete the call to a destination — a forwarder
/// error was recorded, or the response is 502/504. Downstream error: the destination
/// answered with a non-2xx/3xx status and it was not a gateway failure.
/// </summary>
public static class ProxyLogErrorClassifier
{
    public const string Gateway = "gateway";
    public const string Downstream = "downstream";
    public const string Error = "error";

    public static bool IsGatewayError(int? statusCode, string? gatewayError) =>
        !string.IsNullOrWhiteSpace(gatewayError) || statusCode is 502 or 504;

    public static bool IsError(int? statusCode, string? gatewayError) =>
        IsGatewayError(statusCode, gatewayError) || statusCode >= 400;

    public static bool IsDownstreamError(int? statusCode, string? gatewayError) =>
        !IsGatewayError(statusCode, gatewayError) && statusCode >= 400;

    /// <summary>Normalize the filter value to gateway / downstream / error; null when unknown.</summary>
    public static string? NormalizeFilter(string? errorType)
    {
        if (string.IsNullOrWhiteSpace(errorType))
            return null;
        return errorType.Trim().ToLowerInvariant() switch
        {
            "gateway" or "gatewayerror" => Gateway,
            "downstream" or "downstreamerror" => Downstream,
            "error" or "errors" => Error,
            _ => null,
        };
    }
}
