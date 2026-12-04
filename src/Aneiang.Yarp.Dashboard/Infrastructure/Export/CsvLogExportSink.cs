using System.Globalization;
using System.Text;
using Aneiang.Yarp.Storage;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Export;

/// <summary>
/// CSV sink with Excel-friendly UTF-8 BOM and RFC 4180 escaping. Headers and bodies are
/// optional so a lightweight metadata-only export stays small.
/// </summary>
public sealed class CsvLogExportSink : ILogExportSink
{
    public string Format => "csv";
    public string ContentType => "text/csv; charset=utf-8";
    public string FileExtension => "csv";

    public async Task<long> WriteAsync(
        Stream output,
        ProxyLogExportQuery query,
        IAsyncEnumerable<ProxyLogExportEntry> entries,
        CancellationToken ct
    )
    {
        // BOM makes Chinese values render correctly when the file is opened in Excel.
        await output.WriteAsync(new byte[] { 0xEF, 0xBB, 0xBF }, ct);

        await using var writer = new StreamWriter(
            output,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 16 * 1024,
            leaveOpen: true
        );

        await writer.WriteLineAsync(
            query.IncludeBody
                ? "Timestamp,EventType,Level,RouteId,ClusterId,Method,UpstreamPath,StatusCode,ElapsedMs,TraceId,DownstreamUrl,Message,RequestBody,ResponseBody,RequestHeaders,ResponseHeaders,DownstreamBody,Exception"
                : "Timestamp,EventType,Level,RouteId,ClusterId,Method,UpstreamPath,StatusCode,ElapsedMs,TraceId,DownstreamUrl"
        );

        long count = 0;
        await foreach (var entry in entries.WithCancellation(ct))
        {
            var meta = entry.Meta;
            var line = new StringBuilder(256);
            AppendEscape(line, meta.Timestamp);
            AppendEscape(line, meta.EventType);
            AppendEscape(line, meta.Level);
            AppendEscape(line, meta.RouteId);
            AppendEscape(line, meta.ClusterId);
            AppendEscape(line, meta.Method);
            AppendEscape(line, meta.UpstreamPath);
            AppendEscape(line, meta.StatusCode.ToString(CultureInfo.InvariantCulture));
            AppendEscape(line, meta.ElapsedMs.ToString("0.###", CultureInfo.InvariantCulture));
            AppendEscape(line, meta.TraceId);
            AppendEscape(line, meta.DownstreamUrl);

            if (query.IncludeBody)
            {
                var body = entry.Body;
                AppendEscape(line, body?.Message);
                AppendEscape(line, body?.RequestBody);
                AppendEscape(line, body?.ResponseBody);
                AppendEscape(line, body?.RequestHeaders);
                AppendEscape(line, body?.ResponseHeaders);
                AppendEscape(line, body?.DownstreamBody);
                AppendEscape(line, body?.Exception);
            }

            await writer.WriteLineAsync(line.ToString());
            count++;
        }

        await writer.FlushAsync(ct);
        return count;
    }

    private static void AppendEscape(StringBuilder builder, string? value)
    {
        if (builder.Length > 0)
            builder.Append(',');
        if (string.IsNullOrEmpty(value))
            return;

        var needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!needsQuotes)
        {
            builder.Append(value);
            return;
        }

        builder.Append('"');
        foreach (var c in value)
        {
            if (c == '"')
                builder.Append('"');
            builder.Append(c);
        }
        builder.Append('"');
    }
}
