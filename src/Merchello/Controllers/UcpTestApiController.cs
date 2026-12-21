using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos.Testing;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class UcpTestApiController(
    IUcpFlowTestService ucpFlowTestService,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null,
    IHostEnvironment? hostEnvironment = null,
    IPaymentProviderManager? paymentProviderManager = null) : MerchelloApiControllerBase
{
    [HttpGet("ucp-test/diagnostics")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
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

        if (!request.DryRun)
        {
            if (string.IsNullOrWhiteSpace(request.Request?.PaymentHandlerId))
            {
                return BadRequest(new { errors = new[] { "PaymentHandlerId is required when DryRun is false." } });
            }

            // Live order creation via UCP Flow Tester requires Orders.Write in addition to ProvidersManage.
            if (currentUserPermissionService == null ||
                !currentUserPermissionService.HasPermission(MerchelloPermissions.Orders.Write))
            {
                return Forbid();
            }

            // Outside Development (or when host environment / provider manager cannot be verified),
            // non-dry-run completion is restricted to payment providers configured in test mode.
            if (hostEnvironment == null || !hostEnvironment.IsDevelopment())
            {
                var handlerId = request.Request.PaymentHandlerId.Trim();
                var providerAlias = handlerId.Split(':', 2)[0];
                var provider = paymentProviderManager != null
                    ? await paymentProviderManager.GetProviderAsync(providerAlias, requireEnabled: true, ct)
                    : null;
                if (provider?.Setting?.IsTestMode != true)
                {
                    return BadRequest(new
                    {
                        errors = new[]
                        {
                            $"Payment provider '{providerAlias}' must be configured in test mode to execute non-dry-run UCP flow tests outside Development."
                        }
                    });
                }
            }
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
