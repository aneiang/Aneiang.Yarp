using System.Text.Json;
using Aneiang.Yarp.Storage;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Export;

/// <summary>
/// JSON Lines-friendly array sink. Writes directly to the response stream with
/// Utf8JsonWriter so exporting thousands of rows does not build a large object graph.
/// </summary>
public sealed class JsonLogExportSink : ILogExportSink
{
    public string Format => "json";
    public string ContentType => "application/json; charset=utf-8";
    public string FileExtension => "json";

    public async Task<long> WriteAsync(
        Stream output,
        ProxyLogExportQuery query,
        IAsyncEnumerable<ProxyLogExportEntry> entries,
        CancellationToken ct
    )
    {
        await using var writer = new Utf8JsonWriter(
            output,
            new JsonWriterOptions { Indented = false }
        );
        writer.WriteStartArray();

        long count = 0;
        await foreach (var entry in entries.WithCancellation(ct))
        {
            var meta = entry.Meta;
            writer.WriteStartObject();
            writer.WriteNumber("id", meta.Id);
            writer.WriteString("timestamp", meta.Timestamp);
            writer.WriteString("eventType", meta.EventType);
            writer.WriteString("level", meta.Level);
            WriteOptionalString(writer, "routeId", meta.RouteId);
            WriteOptionalString(writer, "clusterId", meta.ClusterId);
            WriteOptionalString(writer, "method", meta.Method);
            WriteOptionalString(writer, "upstreamPath", meta.UpstreamPath);
            writer.WriteNumber("statusCode", meta.StatusCode);
            writer.WriteNumber("elapsedMs", meta.ElapsedMs);
            WriteOptionalString(writer, "traceId", meta.TraceId);
            WriteOptionalString(writer, "downstreamUrl", meta.DownstreamUrl);

            if (query.IncludeBody)
            {
                var body = entry.Body;
                writer.WriteStartObject("body");
                WriteOptionalString(writer, "message", body?.Message);
                WriteOptionalString(writer, "requestBody", body?.RequestBody);
                WriteOptionalString(writer, "responseBody", body?.ResponseBody);
                WriteOptionalString(writer, "requestHeaders", body?.RequestHeaders);
                WriteOptionalString(writer, "responseHeaders", body?.ResponseHeaders);
                WriteOptionalString(writer, "downstreamBody", body?.DownstreamBody);
                WriteOptionalString(writer, "exception", body?.Exception);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            count++;
        }

        writer.WriteEndArray();
        await writer.FlushAsync(ct);
        await output.FlushAsync(ct);
        return count;
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value == null)
            writer.WriteNull(name);
        else
            writer.WriteString(name, value);
    }
}
