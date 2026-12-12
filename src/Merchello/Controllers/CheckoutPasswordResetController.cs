using System.Globalization;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// MVC controller for the password reset page.
/// Renders the reset password form within the checkout experience.
/// Disabled automatically when <see cref="MerchelloSettings.EnableCheckout"/> is false.
/// </summary>
[Route("checkout/reset-password")]
[Route("{storePrefix}/checkout/reset-password")]
[Route("{storePrefix1}/{storePrefix2}/checkout/reset-password")]
public class CheckoutPasswordResetController(
    ICheckoutMemberService checkoutMemberService,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null) : Controller
{
    private const int MaxResetPageAttemptsPerMinute = 10;

    /// <summary>
    /// Renders the password reset form.
    /// Validates the token on page load and displays appropriate UI.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Index(
        [FromQuery] string? email,
        [FromQuery] string? token,
        CancellationToken ct)
    {
        if (merchelloSettings?.Value.EnableCheckout == false)
        {
            return NotFound();
        }

        if (Response != null)
        {
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";
        }

        var culture = !string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
            ? CultureInfo.CurrentUICulture.Name
            : "en";
        var localizedStrings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(culture, ct)
            : new Dictionary<string, string>();
        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;

        var viewModel = new PasswordResetViewModel
        {
            Email = email ?? "",
            Token = token ?? "",
            CheckoutSettings = runtimeSettings?.Checkout,
            StoreSettings = runtimeSettings?.Merchello.Store ?? merchelloSettings?.Value.Store,
            Culture = culture,
            LocalizedStrings = localizedStrings,
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            StoreHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext)
        };

        if (rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection.RemoteIpAddress?.ToString();
            if (string.IsNullOrWhiteSpace(clientIp))
            {
                clientIp = "unknown";
            }

            var rateLimit = rateLimiter.TryAcquire(
                $"checkout-reset-page:{clientIp}",
                MaxResetPageAttemptsPerMinute,
                TimeSpan.FromMinutes(1));
            if (!rateLimit.IsAllowed)
            {
                if (Response != null)
                {
                    Response.StatusCode = StatusCodes.Status429TooManyRequests;
                }
                viewModel.TokenValid = false;
                viewModel.ErrorMessage = "Too many attempts. Please try again later.";
                return View("Checkout/ResetPassword", viewModel);
            }
        }

        // Validate token on page load
        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(token))
        {
            var validation = await checkoutMemberService.ValidateResetTokenAsync(email, token, ct);
            viewModel.TokenValid = validation.IsValid;
            viewModel.ErrorMessage = validation.ErrorMessage;
        }
        else
        {
            viewModel.TokenValid = false;
            viewModel.ErrorMessage = "Invalid reset link. Please request a new password reset.";
        }

        return View("Checkout/ResetPassword", viewModel);
    }
}
