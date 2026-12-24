using Aneiang.Yarp.Storage;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Export;

/// <summary>
/// Output format for streaming log exports. Register an implementation in DI to make a
/// new format available to <c>GET /api/logs/export?format=...</c> without touching the
/// controller or the repository.
/// </summary>
public interface ILogExportSink
{
    /// <summary>Query value that selects this sink, e.g. "csv" or "json".</summary>
    string Format { get; }

    /// <summary>HTTP Content-Type of the generated file.</summary>
    string ContentType { get; }

    /// <summary>File extension without the leading dot.</summary>
    string FileExtension { get; }

    /// <summary>Stream all entries to the output and return the number of rows written.</summary>
    Task<long> WriteAsync(
        Stream output,
        ProxyLogExportQuery query,
        IAsyncEnumerable<ProxyLogExportEntry> entries,
        CancellationToken ct
    );
}
