using System.Text.Json;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;

namespace Merchello.Middleware;

public class GoogleAutoDiscountMiddleware(
    RequestDelegate next,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<GoogleAutoDiscountMiddleware> logger,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IRuntimeState? runtimeState = null)
{
    private const string CookieName = "merchello_gad";
    private const string HttpContextKey = "MerchelloGoogleAutoDiscount";
    private const string ProtectorPurpose = "MerchelloGoogleAutoDiscount";
    private static readonly TimeSpan PageExpiry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CheckoutExpiry = TimeSpan.FromHours(48);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task InvokeAsync(
        HttpContext context,
        IProductFeedService productFeedService,
        IGoogleAutoDiscountService autoDiscountService)
    {
        if (runtimeState is not null && runtimeState.Level != RuntimeLevel.Run)
        {
            await next(context);
            return;
        }

        try
        {
            // Handle pv2 parameter on GET requests
            if (HttpMethods.IsGet(context.Request.Method) &&
                context.Request.Query.TryGetValue("pv2", out var pv2Values) &&
                !string.IsNullOrWhiteSpace(pv2Values.ToString()))
            {
                await HandlePv2TokenAsync(context, productFeedService, autoDiscountService, pv2Values.ToString()!);
                return;
            }

            // On every request, try to restore from cookie
            RestoreFromCookie(context);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error in Google auto discount middleware; continuing request pipeline.");
        }

        await next(context);
    }

    private async Task HandlePv2TokenAsync(
        HttpContext context,
        IProductFeedService productFeedService,
        IGoogleAutoDiscountService autoDiscountService,
        string pv2Token)
    {
        try
        {
            var merchantIds = await productFeedService.GetAutoDiscountMerchantIdsAsync(context.RequestAborted);
            if (merchantIds.Count == 0)
            {
                logger.LogDebug("No enabled product feeds with auto discount merchant IDs configured.");
                await next(context);
                return;
            }

            foreach (var merchantId in merchantIds)
            {
                var result = await autoDiscountService.ValidateAndParseAsync(pv2Token, merchantId, context.RequestAborted);
                if (result == null)
                {
                    continue;
                }

                var now = DateTime.UtcNow;
                var jwtExpiry = result.ExpiresUtc;
                var dto = new GoogleAutoDiscountActiveDto
                {
                    DiscountedPrice = result.DiscountedPrice,
                    DiscountPercentage = result.DiscountPercentage,
                    DiscountCode = result.DiscountCode,
                    CurrencyCode = result.CurrencyCode,
                    OfferId = result.OfferId,
                    PageExpiryUtc = Min(now.Add(PageExpiry), jwtExpiry),
                    CheckoutExpiryUtc = Min(now.Add(CheckoutExpiry), jwtExpiry)
                };

                // Set HttpContext item for immediate use
                context.Items[HttpContextKey] = dto;

                // Encrypt and store in cookie
                SetCookie(context, dto);

                // Redirect to same URL without pv2 parameter
                var redirectUrl = BuildUrlWithoutPv2(context.Request);
                context.Response.Redirect(redirectUrl, permanent: false);
                return;
            }

            logger.LogDebug("Google auto discount JWT did not validate against any configured merchant ID.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error processing Google auto discount pv2 token; continuing request pipeline.");
        }

        await next(context);
    }

    private void RestoreFromCookie(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(CookieName, out var cookieValue) ||
            string.IsNullOrWhiteSpace(cookieValue))
        {
            return;
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
            var decrypted = protector.Unprotect(cookieValue);
            var dto = JsonSerializer.Deserialize<GoogleAutoDiscountActiveDto>(decrypted, JsonOptions);

            if (dto == null)
            {
                DeleteCookie(context);
                return;
            }

            // Check if the checkout expiry has passed (cookie-level expiry)
            if (dto.CheckoutExpiryUtc <= DateTime.UtcNow)
            {
                DeleteCookie(context);
                return;
            }

            context.Items[HttpContextKey] = dto;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to decrypt or parse Google auto discount cookie; removing it.");
            DeleteCookie(context);
        }
    }

    private void SetCookie(HttpContext context, GoogleAutoDiscountActiveDto dto)
    {
        try
        {
            var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            var encrypted = protector.Protect(json);

            context.Response.Cookies.Append(
                CookieName,
                encrypted,
                StorefrontCookieHelper.BuildAppendOptions(
                    merchelloSettings?.Value.Cookies,
                    context,
                    expires: new DateTimeOffset(dto.CheckoutExpiryUtc, TimeSpan.Zero),
                    httpOnly: true,
                    defaultSameSite: SameSiteMode.Lax,
                    requireSecureWhenDefault: true,
                    isEssential: true));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to set Google auto discount cookie.");
        }
    }

    private void DeleteCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(
            CookieName,
            StorefrontCookieHelper.BuildDeleteOptions(
                merchelloSettings?.Value.Cookies,
                context,
                httpOnly: true,
                defaultSameSite: SameSiteMode.Lax,
                requireSecureWhenDefault: true));
    }

    private static string BuildUrlWithoutPv2(HttpRequest request)
    {
        var rawPath = $"{request.PathBase.Value}{request.Path.Value}";
        var safePath = IsSafeLocalPath(rawPath) ? rawPath : "/";

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var (key, values) in request.Query)
        {
            if (string.Equals(key, "pv2", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in values)
            {
                pairs.Add(new KeyValuePair<string, string?>(key, value));
            }
        }

        var queryString = pairs.Count > 0
            ? QueryString.Create(pairs).Value ?? string.Empty
            : string.Empty;

        return $"{safePath}{queryString}";
    }

    private static bool IsSafeLocalPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            return false;
        }

        // Reject protocol-relative redirects (//evil.com, /\evil.com) and control characters
        if (path.Length > 1 && (path[1] == '/' || path[1] == '\\'))
        {
            return false;
        }

        return path.IndexOfAny(['\r', '\n']) < 0;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
