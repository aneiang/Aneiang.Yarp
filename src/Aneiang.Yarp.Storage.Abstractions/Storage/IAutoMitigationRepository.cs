using Aneiang.Yarp.Storage.Entities;

namespace Aneiang.Yarp.Storage;

/// <summary>Persistence for auto-mitigation policies and their action ledger.</summary>
public interface IAutoMitigationRepository
{
    Task<List<AutoMitigationPolicyEntity>> ListPoliciesAsync(CancellationToken ct = default);

    Task<AutoMitigationPolicyEntity?> GetPolicyAsync(string id, CancellationToken ct = default);

    Task SavePolicyAsync(AutoMitigationPolicyEntity policy, CancellationToken ct = default);

    Task<bool> DeletePolicyAsync(string id, CancellationToken ct = default);

    Task<long> AppendActionAsync(AutoMitigationActionEntity action, CancellationToken ct = default);

    Task<List<AutoMitigationActionEntity>> ListActionsAsync(
        string? policyId = null,
        int limit = 100,
        CancellationToken ct = default
    );
}
