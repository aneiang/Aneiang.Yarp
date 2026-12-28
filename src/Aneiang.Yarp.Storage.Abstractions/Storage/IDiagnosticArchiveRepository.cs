using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.Storage;

/// <summary>Repository for troubleshooting archive scenes.</summary>
public interface IDiagnosticArchiveRepository
{
    Task<List<DiagnosticArchiveEntity>> ListAsync(
        string? keyword,
        string? status,
        int limit,
        CancellationToken ct = default
    );

    Task<DiagnosticArchiveEntity?> GetAsync(long id, CancellationToken ct = default);

    /// <summary>Insert (Id == 0) or update; returns the archive id.</summary>
    Task<long> SaveAsync(DiagnosticArchiveEntity archive, CancellationToken ct = default);

    Task<bool> DeleteAsync(long id, CancellationToken ct = default);
}
