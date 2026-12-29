using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure.Policies;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Infrastructure;
using Aneiang.Yarp.Serialization;
using Aneiang.Yarp.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Controllers;

/// <summary>
/// Pre-flight diagnostics for configuration: validate-before-save, whole-config integrity
/// check, and the list of policy names a route may reference.
///
/// All three are read-only. Nothing here writes to the live configuration, which is the
/// whole point — the save endpoints can be called after a green result, or the operator
/// can just look.
/// </summary>
[Route("api/config")]
[ApiController]
public class ConfigDiagnosticsController : ControllerBase
{
    private readonly IConfigurationValidator _validator;
    private readonly IGatewayPolicyCatalog _policies;
    private readonly ConfigPlanService _plans;

    public ConfigDiagnosticsController(
        IConfigurationValidator validator,
        IGatewayPolicyCatalog policies,
        ConfigPlanService plans
    )
    {
        _validator = validator;
        _policies = policies;
        _plans = plans;
    }

    /// <summary>
    /// Validates one route or cluster without saving it.
    /// Body: <c>{ "kind": "route"|"cluster", "config": {...}, "clusterWillBeCreated": false }</c>
    /// </summary>
    [HttpPost("validate")]
    public async Task<IActionResult> Validate([FromBody] JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { code = 400, message = "Body must be an object" });

        var kind = body.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() : null;
        if (
            !body.TryGetProperty("config", out var configElement)
            || configElement.ValueKind != JsonValueKind.Object
        )
            return BadRequest(new { code = 400, message = "config is required" });

        var createCluster =
            body.TryGetProperty("clusterWillBeCreated", out var createProp)
            && createProp.ValueKind == JsonValueKind.True;

        try
        {
            if (string.Equals(kind, "route", StringComparison.OrdinalIgnoreCase))
            {
                var route = YarpJsonConfig.DeserializeRoute(configElement);
                if (route == null)
                    return BadRequest(
                        new { code = 400, message = "Route configuration is required" }
                    );

                var report = await _validator.ValidateRouteAsync(route, createCluster);
                return Ok(new { code = 200, data = report });
            }

            if (string.Equals(kind, "cluster", StringComparison.OrdinalIgnoreCase))
            {
                var cluster = YarpJsonConfig.DeserializeCluster(configElement);
                if (cluster == null)
                    return BadRequest(
                        new { code = 400, message = "Cluster configuration is required" }
                    );

                var report = await _validator.ValidateClusterAsync(cluster);
                return Ok(new { code = 200, data = report });
            }

            return BadRequest(new { code = 400, message = "kind must be 'route' or 'cluster'" });
        }
        catch (JsonException ex)
        {
            // A parse failure is a finding, not a transport error: report it the same way
            // so the form can highlight the offending property instead of a raw 400.
            var field = string.IsNullOrWhiteSpace(ex.Path)
                ? "config"
                : ex.Path!.TrimStart('$', '.');
            var report = ConfigValidationReport.From(
                new[]
                {
                    new ConfigValidationIssue(nameof(ValidationSeverity.Error), field, ex.Message),
                }
            );
            return Ok(new { code = 200, data = report });
        }
    }

    /// <summary>Cross-checks the entire live configuration.</summary>
    [HttpGet("integrity")]
    public async Task<IActionResult> Integrity()
    {
        var report = await _validator.ValidateAllAsync();
        return Ok(new { code = 200, data = report });
    }

    /// <summary>
    /// Every policy name that may be referenced by a route, grouped by kind.
    /// <c>meta.unverifiable</c> lists the kinds ASP.NET Core cannot enumerate — a miss there
    /// is only a warning, never a rejection.
    /// </summary>
    [HttpGet("policies")]
    public IActionResult GetPolicies()
    {
        List<object> Map(GatewayPolicyKind kind) =>
            _policies
                .GetPolicies(kind)
                .Select(p =>
                    (object)
                        new
                        {
                            name = p.Name,
                            description = p.Description,
                            builtIn = p.BuiltIn,
                        }
                )
                .ToList();

        return Ok(
            new
            {
                code = 200,
                data = new
                {
                    authorization = Map(GatewayPolicyKind.Authorization),
                    cors = Map(GatewayPolicyKind.Cors),
                    rateLimiter = Map(GatewayPolicyKind.RateLimiter),
                    outputCache = Map(GatewayPolicyKind.OutputCache),
                    timeout = Map(GatewayPolicyKind.Timeout),
                },
                meta = new { unverifiable = new[] { "rateLimiter", "outputCache" } },
            }
        );
    }

    /// <summary>
    /// Dry-run a candidate configuration: compile it against the live plugin compiler,
    /// diff it against current state, and report impact, traffic share and findings.
    /// Nothing is published until <c>POST /api/config/plan/{id}/apply</c>.
    /// </summary>
    [HttpPost("plan")]
    public async Task<IActionResult> CreatePlan(
        [FromBody] ConfigPlanRequest request,
        CancellationToken ct
    )
    {
        if (request is null || request.Config.ValueKind != JsonValueKind.Object)
            return BadRequest(new { code = 400, message = "Body must contain a config object" });

        var expectedVersion = ConfigConcurrency.ReadExpectedVersion(Request);
        if (expectedVersion.HasValue && !request.ExpectedVersion.HasValue)
            request.ExpectedVersion = expectedVersion;

        var report = await _plans.CreatePlanAsync(request, ct);
        return Ok(new { code = 200, data = report });
    }

    /// <summary>Reads a cached plan report by ID.</summary>
    [HttpGet("plan/{planId}")]
    public IActionResult GetPlan(string planId)
    {
        var report = _plans.GetPlan(planId);
        return report is null
            ? NotFound(new { code = 404, message = "Plan not found or expired" })
            : Ok(new { code = 200, data = report });
    }

    /// <summary>
    /// Applies a previously generated plan under an optimistic version guard.
    /// Requires <c>expectedVersion</c> in the body or <c>X-Config-Version</c> header.
    /// </summary>
    [HttpPost("plan/{planId}/apply")]
    public async Task<IActionResult> ApplyPlan(
        string planId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JsonElement? body = null,
        CancellationToken ct = default
    )
    {
        long? expectedVersion = ConfigConcurrency.ReadExpectedVersion(Request);
        if (
            !expectedVersion.HasValue
            && body.HasValue
            && body.Value.ValueKind == JsonValueKind.Object
        )
        {
            if (
                body.Value.TryGetProperty("expectedVersion", out var v)
                && v.TryGetInt64(out var parsed)
            )
                expectedVersion = parsed;
        }

        var (result, conflict) = await _plans.ApplyPlanAsync(
            planId,
            expectedVersion,
            ClientIpResolver.GetClientIp(HttpContext),
            ct
        );
        if (result is null)
            return NotFound(new { code = 404, message = "Plan not found or expired" });
        if (conflict)
            return Conflict(
                new
                {
                    code = 409,
                    data = result,
                    message = result.Message,
                }
            );
        return result.Success
            ? Ok(
                new
                {
                    code = 200,
                    data = result,
                    message = result.Message,
                }
            )
            : BadRequest(
                new
                {
                    code = 400,
                    data = result,
                    message = result.Message,
                }
            );
    }
}
