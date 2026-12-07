using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Protocols.UCP.Dtos.Testing;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class UcpTestApiController(
    IUcpFlowTestService ucpFlowTestService) : MerchelloApiControllerBase
{
    [HttpGet("ucp-test/diagnostics")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<UcpFlowDiagnosticsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDiagnostics(CancellationToken ct)
    {
        var result = await ucpFlowTestService.GetDiagnosticsAsync(ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/manifest")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Manifest([FromBody] UcpTestManifestRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        var result = await ucpFlowTestService.ExecuteManifestAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/sessions/create")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateSession([FromBody] UcpTestCreateSessionRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        var result = await ucpFlowTestService.ExecuteCreateSessionAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/sessions/get")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetSession([FromBody] UcpTestGetSessionRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest(new { errors = new[] { "SessionId is required." } });
        }

        var result = await ucpFlowTestService.ExecuteGetSessionAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/sessions/update")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateSession([FromBody] UcpTestUpdateSessionRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest(new { errors = new[] { "SessionId is required." } });
        }

        var result = await ucpFlowTestService.ExecuteUpdateSessionAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/sessions/complete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CompleteSession([FromBody] UcpTestCompleteSessionRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest(new { errors = new[] { "SessionId is required." } });
        }

        if (!request.DryRun && string.IsNullOrWhiteSpace(request.Request?.PaymentHandlerId))
        {
            return BadRequest(new { errors = new[] { "PaymentHandlerId is required when DryRun is false." } });
        }

        var result = await ucpFlowTestService.ExecuteCompleteSessionAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/sessions/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CancelSession([FromBody] UcpTestCancelSessionRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest(new { errors = new[] { "SessionId is required." } });
        }

        var result = await ucpFlowTestService.ExecuteCancelSessionAsync(request, ct);
        return Ok(result);
    }

    [HttpPost("ucp-test/orders/get")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<UcpFlowStepResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetOrder([FromBody] UcpTestGetOrderRequestDto? request, CancellationToken ct)
    {
        if (request == null)
        {
            return BadRequest(new { errors = new[] { "Request body is required." } });
        }

        if (string.IsNullOrWhiteSpace(request.OrderId))
        {
            return BadRequest(new { errors = new[] { "OrderId is required." } });
        }

        var result = await ucpFlowTestService.ExecuteGetOrderAsync(request, ct);
        return Ok(result);
    }
}
