using Aneiang.Yarp.Storage;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Export;

/// <summary>
/// Resolves the requested export sink and records who exported what. The audit line is
/// intentionally structured: an operator can correlate a downloaded incident bundle with
/// the account that produced it without opening the file.
/// </summary>
public interface ILogExportService
{
    ILogExportSink? Resolve(string? format);

    Task ExportAsync(
        string format,
        ProxyLogExportQuery query,
        string requestedBy,
        Stream output,
        CancellationToken ct
    );
}

public sealed class LogExportService : ILogExportService
{
    private const int MaxRowsCap = 100_000;

    private readonly IReadOnlyList<ILogExportSink> _sinks;
    private readonly IProxyLogRepository _repository;
    private readonly ILogger<LogExportService> _logger;

    public LogExportService(
        IEnumerable<ILogExportSink> sinks,
        IProxyLogRepository repository,
        ILogger<LogExportService> logger
    )
    {
        _sinks = sinks.ToList();
        _repository = repository;
        _logger = logger;
    }

    public ILogExportSink? Resolve(string? format) =>
        string.IsNullOrWhiteSpace(format)
            ? _sinks.FirstOrDefault(s => s.Format == "csv")
            : _sinks.FirstOrDefault(s =>
                string.Equals(s.Format, format, StringComparison.OrdinalIgnoreCase)
            );

    public async Task ExportAsync(
        string format,
        ProxyLogExportQuery query,
        string requestedBy,
        Stream output,
        CancellationToken ct
    )
    {
        var sink = Resolve(format)
            ?? throw new ArgumentException(
                $"Unsupported log export format: {format}",
                nameof(format)
            );
        query.MaxRows = Math.Clamp(query.MaxRows, 1, MaxRowsCap);

        var entries = _repository.StreamForExportAsync(query, ct);
        var written = await sink.WriteAsync(output, query, entries, ct);

        _logger.LogInformation(
            "Log export completed: format={Format} rows={Rows} maxRows={MaxRows} "
                + "route={RouteId} cluster={ClusterId} trace={TraceId} "
                + "from={StartTime:O} to={EndTime:O} includeBody={IncludeBody} by={RequestedBy}",
            sink.Format,
            written,
            query.MaxRows,
            query.RouteId,
            query.ClusterId,
            query.TraceId,
            query.StartTime,
            query.EndTime,
            query.IncludeBody,
            requestedBy
        );
    }
}
