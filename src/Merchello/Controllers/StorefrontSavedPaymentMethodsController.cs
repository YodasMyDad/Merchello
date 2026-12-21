using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Storefront API controller for customer-facing saved payment method management.
/// Requires authentication - customers can only access their own payment methods.
/// </summary>
[ApiController]
[Route("api/merchello/storefront/payment-methods")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class StorefrontSavedPaymentMethodsController(
    ISavedPaymentMethodService savedPaymentMethodService,
    ICustomerService customerService,
    IPaymentProviderManager paymentProviderManager,
    IMemberManager memberManager,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICorsPolicyProvider? corsPolicyProvider = null) : ControllerBase
{
    private const int MaxVaultMutationAttemptsPerMinute = 15;
    private static readonly TimeSpan VaultRateLimitWindow = TimeSpan.FromMinutes(1);
    /// <summary>
    /// Get all saved payment methods for the current customer.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetPaymentMethods(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to access your saved payment methods." });
        }

        var methods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customer.Id, ct);
        var result = new List<StorefrontSavedMethodDto>();

        foreach (var method in methods)
        {
            var dto = await MapToStorefrontDtoAsync(method, ct);
            result.Add(dto);
        }

        return Ok(result);
    }

    /// <summary>
    /// Create a vault setup session to add a new payment method.
    /// </summary>
    [HttpPost("setup")]
    public async Task<IActionResult> CreateSetupSession(
        [FromBody] VaultSetupRequestDto request,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to add a payment method." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquireVaultRateLimit("setup", customer.Id))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new VaultSetupResponseDto
            {
                Success = false,
                ErrorMessage = "Too many attempts. Please wait a moment and try again."
            });
        }

        if (!string.IsNullOrWhiteSpace(request.ReturnUrl) && !await IsSafeVaultRedirectUrlAsync(request.ReturnUrl, ct))
        {
            return BadRequest(new VaultSetupResponseDto
            {
                Success = false,
                ErrorMessage = "ReturnUrl must be a valid relative path or same-origin HTTP(S) URL."
            });
        }

        if (!string.IsNullOrWhiteSpace(request.CancelUrl) && !await IsSafeVaultRedirectUrlAsync(request.CancelUrl, ct))
        {
            return BadRequest(new VaultSetupResponseDto
            {
                Success = false,
                ErrorMessage = "CancelUrl must be a valid relative path or same-origin HTTP(S) URL."
            });
        }

        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();

        var result = await savedPaymentMethodService.CreateSetupSessionAsync(
            new CreateVaultSetupParameters
            {
                CustomerId = customer.Id,
                ProviderAlias = request.ProviderAlias,
                MethodAlias = request.MethodAlias,
                ReturnUrl = request.ReturnUrl,
                CancelUrl = request.CancelUrl,
                IpAddress = ipAddress
            },
            ct);

        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Failed to create setup session.";
            return BadRequest(new VaultSetupResponseDto
            {
                Success = false,
                ErrorMessage = errorMessage
            });
        }

        var setupResult = result.ResultObject;

        return Ok(new VaultSetupResponseDto
        {
            Success = true,
            SetupSessionId = setupResult.SetupSessionId,
            ClientSecret = setupResult.ClientSecret,
            RedirectUrl = setupResult.RedirectUrl,
            ProviderCustomerId = setupResult.ProviderCustomerId,
            SdkConfig = setupResult.SdkConfig
        });
    }

    /// <summary>
    /// Confirm a vault setup and save the payment method.
    /// </summary>
    [HttpPost("confirm")]
    public async Task<IActionResult> ConfirmSetup(
        [FromBody] VaultConfirmRequestDto request,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to save a payment method." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquireVaultRateLimit("confirm", customer.Id))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                success = false,
                error = "Too many attempts. Please wait a moment and try again."
            });
        }

        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();

        var result = await savedPaymentMethodService.ConfirmSetupAsync(
            new ConfirmVaultSetupParameters
            {
                CustomerId = customer.Id,
                ProviderAlias = request.ProviderAlias,
                SetupSessionId = request.SetupSessionId,
                PaymentMethodToken = request.PaymentMethodToken,
                ProviderCustomerId = request.ProviderCustomerId,
                SetAsDefault = request.SetAsDefault,
                IpAddress = ipAddress
            },
            ct);

        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Failed to save payment method.";
            return BadRequest(new { success = false, error = errorMessage });
        }

        var savedMethod = result.ResultObject;
        var dto = await MapToStorefrontDtoAsync(savedMethod, ct);

        return Ok(new { success = true, paymentMethod = dto });
    }

    /// <summary>
    /// Set a payment method as the default.
    /// </summary>
    [HttpPost("{id:guid}/set-default")]
    public async Task<IActionResult> SetDefault(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to manage your payment methods." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquireVaultRateLimit("set-default", customer.Id))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                success = false,
                error = "Too many attempts. Please wait a moment and try again."
            });
        }

        // Verify the payment method belongs to this customer AND is visible in the active store's provider scope
        var visibleMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customer.Id, ct);
        var method = visibleMethods.FirstOrDefault(m => m.Id == id);
        if (method == null || method.CustomerId != customer.Id)
        {
            return NotFound(new { error = "Payment method not found." });
        }

        var result = await savedPaymentMethodService.SetDefaultAsync(id, ct);

        if (!result.Success)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Failed to set default payment method.";
            return BadRequest(new { success = false, error = errorMessage });
        }

        return Ok(new { success = true, message = "Default payment method updated." });
    }

    /// <summary>
    /// Delete a saved payment method.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to manage your payment methods." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquireVaultRateLimit("delete", customer.Id))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                success = false,
                error = "Too many attempts. Please wait a moment and try again."
            });
        }

        // Verify the payment method belongs to this customer AND is visible in the active store's provider scope
        var visibleMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customer.Id, ct);
        var method = visibleMethods.FirstOrDefault(m => m.Id == id);
        if (method == null || method.CustomerId != customer.Id)
        {
            return NotFound(new { error = "Payment method not found." });
        }

        var result = await savedPaymentMethodService.DeleteAsync(id, ct);

        if (!result.Success)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Failed to delete payment method.";
            return BadRequest(new { success = false, error = errorMessage });
        }

        return Ok(new { success = true, message = "Payment method deleted." });
    }

    /// <summary>
    /// Get available vault-enabled payment providers.
    /// </summary>
    [HttpGet("providers")]
    public async Task<IActionResult> GetVaultProviders(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Please sign in to view payment options." });
        }

        var providers = await paymentProviderManager.GetEnabledProvidersAsync(ct);
        var vaultProviders = providers
            .Where(p => p.Metadata.SupportsVaultedPayments && p.Setting?.IsVaultingEnabled == true)
            .Select(p => new
            {
                Alias = p.Metadata.Alias,
                DisplayName = p.Metadata.DisplayName,
                IconHtml = p.Metadata.IconHtml,
                RequiresProviderCustomerId = p.Metadata.RequiresProviderCustomerId
            })
            .ToList();

        return Ok(vaultProviders);
    }

    // =====================================================
    // Helper Methods
    // =====================================================

    /// <summary>
    /// Get the current logged-in customer.
    /// </summary>
    private async Task<Core.Customers.Models.Customer?> GetCurrentCustomerAsync(CancellationToken ct)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return null;
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        return customer is { IsAnonymized: false } ? customer : null;
    }

    /// <summary>
    /// Map a SavedPaymentMethod to a StorefrontSavedMethodDto.
    /// </summary>
    private async Task<StorefrontSavedMethodDto> MapToStorefrontDtoAsync(
        SavedPaymentMethod method,
        CancellationToken ct)
    {
        string? iconHtml = null;

        var provider = await paymentProviderManager.GetProviderAsync(
            method.ProviderAlias,
            requireEnabled: false,
            ct);

        if (provider != null)
        {
            iconHtml = provider.Metadata.IconHtml;
        }

        return new StorefrontSavedMethodDto
        {
            Id = method.Id,
            ProviderAlias = method.ProviderAlias,
            MethodType = method.MethodType,
            CardBrand = method.CardBrand,
            Last4 = method.Last4,
            ExpiryFormatted = FormatExpiry(method.ExpiryMonth, method.ExpiryYear),
            IsExpired = IsExpired(method.ExpiryMonth, method.ExpiryYear),
            DisplayLabel = method.DisplayLabel,
            IsDefault = method.IsDefault,
            IconHtml = iconHtml
        };
    }

    private bool TryAcquireVaultRateLimit(string bucket, Guid customerId)
    {
        if (rateLimiter == null)
        {
            return true;
        }

        var ip = HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var byCustomer = rateLimiter.TryAcquire($"vault:{bucket}:cust:{customerId}", MaxVaultMutationAttemptsPerMinute, VaultRateLimitWindow);
        var byIp = rateLimiter.TryAcquire($"vault:{bucket}:ip:{ip}", MaxVaultMutationAttemptsPerMinute * 2, VaultRateLimitWindow);
        return byCustomer.IsAllowed && byIp.IsAllowed;
    }

    private async Task<bool> IsSafeVaultRedirectUrlAsync(string candidate, CancellationToken ct)
    {
        var trimmed = candidate.Trim();
        if (trimmed.Any(char.IsControl))
        {
            return false;
        }

        if (trimmed.StartsWith('/'))
        {
            return !trimmed.StartsWith("//", StringComparison.Ordinal) &&
                   !trimmed.StartsWith("/\\", StringComparison.Ordinal);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (HttpContext?.Request.Host.HasValue != true)
        {
            return false;
        }

        var scheme = string.IsNullOrWhiteSpace(HttpContext.Request.Scheme) ? Uri.UriSchemeHttps : HttpContext.Request.Scheme;
        if (Uri.TryCreate($"{scheme}://{HttpContext.Request.Host}", UriKind.Absolute, out var requestOrigin) &&
            string.Equals(uri.Scheme, requestOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(uri.Host, requestOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
            uri.Port == requestOrigin.Port)
        {
            return true;
        }

        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
            if (!string.IsNullOrWhiteSpace(websiteUrl) &&
                Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var storeOrigin) &&
                string.Equals(uri.Scheme, storeOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(uri.Host, storeOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
                uri.Port == storeOrigin.Port)
            {
                return true;
            }
        }

        return false;
    }

    private Task<IActionResult?> ValidateCsrfProtectionAsync(CancellationToken ct)
        => StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, ct);

    private static string? FormatExpiry(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.FormatExpiry(month, year);

    private static bool IsExpired(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.IsExpired(month, year);
}
