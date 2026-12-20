using System.Globalization;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Web;

namespace Merchello.Controllers;

/// <summary>
/// Storefront MVC + AJAX controller for migrated customer account activation at <c>/account/activate</c>.
/// GET validates the signed single-use claim token without consuming it (safe for email link scanners);
/// POST redeems the token with a chosen password, creates/links the Umbraco Member, and signs the shopper in.
/// </summary>
[Route("account/activate")]
[Route("{storePrefix}/account/activate")]
[Route("{storePrefix1}/{storePrefix2}/account/activate")]
public class CustomerAccountActivationController(
    ICustomerAccountActivationService accountActivationService,
    IAntiforgery antiforgery,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null,
    IStoreContext? storeContext = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    private const int MaxActivationPageAttemptsPerMinute = 20;
    private const int MaxActivationSubmitAttemptsPerMinute = 10;

    private string EffectiveStoreKeyForViews =>
        !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : Core.Constants.MultiStore.DefaultStoreKey;

    /// <summary>
    /// Renders the account activation form. Performs read-only token validation without consuming the token.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        ApplySensitiveTokenPageHeaders();

        var culture = !string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
            ? CultureInfo.CurrentUICulture.Name
            : "en";
        var localizedStrings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(culture, ct)
            : new Dictionary<string, string>();
        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;

        var prefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        var antiForgeryTokens = HttpContext != null ? antiforgery.GetAndStoreTokens(HttpContext) : null;
        var viewName = ResolveCheckoutViewName("Checkout/ActivateAccount");

        var viewModel = new AccountActivationViewModel
        {
            Token = token ?? string.Empty,
            CheckoutSettings = runtimeSettings?.Checkout,
            StoreSettings = runtimeSettings?.Merchello.Store ?? merchelloSettings?.Value.Store,
            Culture = culture,
            LocalizedStrings = localizedStrings,
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor),
            ActivateActionUrl = $"{prefix}/account/activate",
            AccountUrl = $"{prefix}/account",
            AntiForgeryToken = antiForgeryTokens?.RequestToken ?? string.Empty,
            AntiForgeryHeaderName = string.IsNullOrWhiteSpace(antiForgeryTokens?.HeaderName)
                ? "RequestVerificationToken"
                : antiForgeryTokens.HeaderName
        };

        if (rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection.RemoteIpAddress?.ToString();
            if (string.IsNullOrWhiteSpace(clientIp))
            {
                clientIp = "unknown";
            }

            var rateLimit = rateLimiter.TryAcquire(
                $"account-activate-page:{clientIp}",
                MaxActivationPageAttemptsPerMinute,
                TimeSpan.FromMinutes(1));
            if (!rateLimit.IsAllowed)
            {
                if (Response != null)
                {
                    Response.StatusCode = StatusCodes.Status429TooManyRequests;
                }

                viewModel.TokenValid = false;
                viewModel.Status = CustomerAccountActivationStatus.Error;
                viewModel.ErrorMessage = "Too many attempts. Please try again later.";
                viewModel.ErrorMessageKey = "checkout.tooManyAttempts";
                return View(viewName, viewModel);
            }
        }

        var validation = await accountActivationService.ValidateTokenAsync(token ?? string.Empty, ct);
        viewModel.TokenValid = validation.IsValid;
        viewModel.Status = validation.Status;
        viewModel.MaskedEmail = validation.MaskedEmail;
        viewModel.ExpiresUtc = validation.ExpiresUtc;
        viewModel.ErrorMessage = validation.ErrorMessage;
        viewModel.ErrorMessageKey = ResolveMessageKey(validation.Status);

        return View(viewName, viewModel);
    }

    /// <summary>
    /// Redeems a signed single-use account activation token with the shopper's chosen password.
    /// </summary>
    [HttpPost("")]
    [ValidateAntiForgeryToken]
    [ProducesResponseType<CompleteAccountActivationResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<CompleteAccountActivationResponseDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<CompleteAccountActivationResponseDto>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<CompleteAccountActivationResponseDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Complete(
        [FromBody] CompleteAccountActivationDto? request,
        CancellationToken ct)
    {
        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        ApplySensitiveTokenPageHeaders();

        if (rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection.RemoteIpAddress?.ToString();
            if (string.IsNullOrWhiteSpace(clientIp))
            {
                clientIp = "unknown";
            }

            var rateLimit = rateLimiter.TryAcquire(
                $"account-activate-submit:{clientIp}",
                MaxActivationSubmitAttemptsPerMinute,
                TimeSpan.FromMinutes(1));
            if (!rateLimit.IsAllowed)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, new CompleteAccountActivationResponseDto
                {
                    Success = false,
                    Status = nameof(CustomerAccountActivationStatus.Error),
                    ErrorMessage = "Too many attempts. Please try again later.",
                    ErrorMessageKey = "checkout.tooManyAttempts"
                });
            }
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Token))
        {
            return BadRequest(new CompleteAccountActivationResponseDto
            {
                Success = false,
                Status = nameof(CustomerAccountActivationStatus.MissingToken),
                ErrorMessage = "This activation link is missing a valid token.",
                ErrorMessageKey = ResolveMessageKey(CustomerAccountActivationStatus.MissingToken)
            });
        }

        var result = await accountActivationService.CompleteActivationAsync(
            new CompleteAccountActivationParameters
            {
                Token = request.Token,
                NewPassword = request.NewPassword,
                SignIn = true
            },
            ct);

        var prefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        var responseDto = new CompleteAccountActivationResponseDto
        {
            Success = result.Success,
            Status = result.Status.ToString(),
            MaskedEmail = result.MaskedEmail,
            ErrorMessage = result.ErrorMessage,
            ErrorMessageKey = result.Success ? null : ResolveMessageKey(result.Status),
            ValidationErrors = result.ValidationErrors,
            AccountUrl = result.Success ? $"{prefix}/account" : null
        };

        if (result.Success)
        {
            return Ok(responseDto);
        }

        if (result.Status is CustomerAccountActivationStatus.AlreadyActivated or CustomerAccountActivationStatus.MemberAlreadyExists)
        {
            return Conflict(responseDto);
        }

        return BadRequest(responseDto);
    }

    private bool MatchesActiveStorePrefix()
    {
        var routeValues = RouteData?.Values;
        var storePrefix = routeValues != null && routeValues.TryGetValue("storePrefix", out var p) ? p?.ToString() : null;
        var storePrefix1 = routeValues != null && routeValues.TryGetValue("storePrefix1", out var p1) ? p1?.ToString() : null;
        var storePrefix2 = routeValues != null && routeValues.TryGetValue("storePrefix2", out var p2) ? p2?.ToString() : null;

        var rawPrefix = !string.IsNullOrEmpty(storePrefix1) && !string.IsNullOrEmpty(storePrefix2)
            ? $"/{storePrefix1}/{storePrefix2}"
            : !string.IsNullOrEmpty(storePrefix)
                ? $"/{storePrefix}"
                : string.Empty;

        var routePrefix = StoreRoutingHelper.NormalizePathPrefix(rawPrefix);
        if (string.IsNullOrEmpty(routePrefix))
        {
            return true;
        }

        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        return string.Equals(routePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplySensitiveTokenPageHeaders()
    {
        if (Response == null)
        {
            return;
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private string ResolveCheckoutViewName(string logicalViewName)
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            logicalViewName,
            EffectiveStoreKeyForViews,
            isMainPage: true);
    }

    private static string? ResolveMessageKey(CustomerAccountActivationStatus status) => status switch
    {
        CustomerAccountActivationStatus.MissingToken => "checkout.accountActivationMissingToken",
        CustomerAccountActivationStatus.Expired => "checkout.accountActivationExpired",
        CustomerAccountActivationStatus.Superseded => "checkout.accountActivationSuperseded",
        CustomerAccountActivationStatus.AlreadyActivated => "checkout.accountActivationAlreadyActivated",
        CustomerAccountActivationStatus.MemberAlreadyExists => "checkout.accountActivationMemberExists",
        CustomerAccountActivationStatus.Invalid => "checkout.accountActivationInvalid",
        _ => null
    };
}
