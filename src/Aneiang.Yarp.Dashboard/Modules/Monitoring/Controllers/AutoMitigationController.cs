using Aneiang.Yarp.Dashboard.Modules.Monitoring.Models;
using Aneiang.Yarp.Dashboard.Modules.Monitoring.Services;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Mvc;

namespace Aneiang.Yarp.Dashboard.Modules.Monitoring.Controllers;

/// <summary>Manage auto-mitigation policies, simulate decisions and inspect the action ledger.</summary>
[Route("api/auto-mitigation")]
[ApiController]
public sealed class AutoMitigationController : ControllerBase
{
    private readonly AutoMitigationService _service;
    private readonly MitigationExecutor _executor;
    private readonly IDynamicYarpConfigService _config;

    public AutoMitigationController(
        AutoMitigationService service,
        MitigationExecutor executor,
        IDynamicYarpConfigService config
    )
    {
        _service = service;
        _executor = executor;
        _config = config;
    }

    [HttpGet]
    public async Task<IActionResult> ListAsync(
        [FromQuery] string? policyId = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default
    )
    {
        var policies = await _service.ListPoliciesAsync(ct);
        var actions = await _service.ListActionsAsync(policyId, limit, ct);
        return Ok(
            new
            {
                code = 200,
                data = new
                {
                    policies = policies.Select(AutoMitigationService.ToModel).ToList(),
                    actions = actions.Select(AutoMitigationService.ToActionDto).ToList(),
                },
            }
        );
    }

    [HttpPost]
    public async Task<IActionResult> CreateAsync(
        [FromBody] AutoMitigationPolicy policy,
        CancellationToken ct = default
    )
    {
        var errors = policy.Validate();
        if (errors.Count > 0)
            return BadRequest(new { code = 400, message = string.Join("; ", errors) });

        var saved = await _service.SavePolicyAsync(
            policy with
            {
                Id = string.Empty,
            },
            User?.Identity?.Name ?? "dashboard-user",
            ct
        );
        return Ok(new { code = 200, data = saved });
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateAsync(
        string id,
        [FromBody] AutoMitigationPolicy policy,
        CancellationToken ct = default
    )
    {
        var errors = policy.Validate();
        if (errors.Count > 0)
            return BadRequest(new { code = 400, message = string.Join("; ", errors) });

        var existing = (await _service.ListPoliciesAsync(ct)).FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
        );
        if (existing is null)
            return NotFound(new { code = 404, message = "Policy not found" });

        var saved = await _service.SavePolicyAsync(
            policy with
            {
                Id = existing.Id,
            },
            createdBy: existing.CreatedBy,
            ct
        );
        return Ok(new { code = 200, data = saved });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteAsync(string id, CancellationToken ct = default) =>
        await _service.DeletePolicyAsync(id, ct)
            ? Ok(new { code = 200, message = "Policy deleted" })
            : NotFound(new { code = 404, message = "Policy not found" });

    /// <summary>Dry-run simulation without touching live configuration.</summary>
    [HttpPost("{id}/simulate")]
    public async Task<IActionResult> SimulateAsync(string id, CancellationToken ct = default)
    {
        var entity = (await _service.ListPoliciesAsync(ct)).FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
        );
        if (entity is null)
            return NotFound(new { code = 404, message = "Policy not found" });

        var policy = AutoMitigationService.ToModel(entity);
        var measurement = await _service.MeasureAsync(policy, DateTimeOffset.UtcNow, ct);
        var decision = AutoMitigationEvaluator.PickDecision(
            policy,
            measurement,
            _config.GetRoutes(),
            _config.GetClusters()
        );
        return Ok(
            new
            {
                code = 200,
                data = new
                {
                    measurement,
                    decision,
                    breaching = AutoMitigationEvaluator.IsBreaching(policy, measurement),
                },
            }
        );
    }

    /// <summary>Run the configured decision immediately (respects DryRun).</summary>
    [HttpPost("{id}/execute")]
    public async Task<IActionResult> ExecuteAsync(string id, CancellationToken ct = default)
    {
        var entity = (await _service.ListPoliciesAsync(ct)).FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
        );
        if (entity is null)
            return NotFound(new { code = 404, message = "Policy not found" });

        var policy = AutoMitigationService.ToModel(entity);
        var measurement = await _service.MeasureAsync(policy, DateTimeOffset.UtcNow, ct);
        var decision = AutoMitigationEvaluator.PickDecision(
            policy,
            measurement,
            _config.GetRoutes(),
            _config.GetClusters()
        );
        var result = await _executor.ExecuteAsync(policy, decision, ct);
        return Ok(
            new
            {
                code = 200,
                data = new
                {
                    measurement,
                    decision,
                    result,
                },
            }
        );
    }

    /// <summary>Restore the most recently drained destination for this policy.</summary>
    [HttpPost("{id}/restore")]
    public async Task<IActionResult> RestoreAsync(string id, CancellationToken ct = default)
    {
        var entity = (await _service.ListPoliciesAsync(ct)).FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
        );
        if (entity is null)
            return NotFound(new { code = 404, message = "Policy not found" });

        var result = await _executor.RestoreAsync(AutoMitigationService.ToModel(entity), null, ct);
        return Ok(
            new
            {
                code = 200,
                data = result,
                message = result.Message,
            }
        );
    }
}
