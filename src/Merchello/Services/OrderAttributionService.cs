using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Services;

/// <summary>
/// Web implementation of <see cref="IOrderAttributionService"/> backed by a DataProtection-signed,
/// store-partitioned HttpOnly cookie and per-request HttpContext cache.
/// </summary>
public class OrderAttributionService(
    IHttpContextAccessor httpContextAccessor,
    IDataProtectionProvider dataProtectionProvider,
    IOptions<MerchelloSettings> settings,
    ILogger<OrderAttributionService> logger,
    IStoreContext? storeContext = null) : IOrderAttributionService
{
    private const string HttpContextItemKey = "Merchello.OrderAttribution";
    private const string ProtectorPurpose = "Merchello.OrderAttribution.v1";
    private const int MaxUtmLength = 200;
    private const int MaxClickIdLength = 300;
    private const int MaxUrlLength = 1000;
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

    private static readonly string[] ClickIdQueryParams =
    [
        "gclid",
        "fbclid",
        "ttclid",
        "epik",
        "msclkid",
        "gbraid",
        "wbraid",
        "dclid",
        "yclid"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record OrderAttributionCookiePayload(
        string? UtmSource,
        string? UtmMedium,
        string? UtmCampaign,
        string? UtmTerm,
        string? UtmContent,
        string? ClickId,
        string? ReferringSite,
        string? LandingPage,
        Guid? StoreId,
        DateTime ExpiresUtc);

    public OrderAttributionData? GetCurrentAttribution()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return null;
        }

        if (context.Items.TryGetValue(HttpContextItemKey, out var cached))
        {
            return cached as OrderAttributionData;
        }

        var cookieName = StorefrontCookieHelper.ResolveCookieName(
            Constants.Cookies.OrderAttribution,
            storeContext);
        if (!context.Request.Cookies.TryGetValue(cookieName, out var cookieValue) ||
            string.IsNullOrWhiteSpace(cookieValue))
        {
            return null;
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(ResolveProtectorPurpose());
            var decrypted = protector.Unprotect(cookieValue);
            var payload = JsonSerializer.Deserialize<OrderAttributionCookiePayload>(decrypted, JsonOptions);
            if (payload == null || payload.ExpiresUtc <= DateTime.UtcNow)
            {
                ClearAttribution();
                return null;
            }

            var activeStoreId = ResolveActiveStoreId();
            if (activeStoreId.HasValue && payload.StoreId.HasValue && payload.StoreId.Value != activeStoreId.Value)
            {
                ClearAttribution();
                return null;
            }

            if (activeStoreId.HasValue && !payload.StoreId.HasValue && storeContext is { IsDefaultStore: false })
            {
                ClearAttribution();
                return null;
            }

            var data = Sanitize(new OrderAttributionData
            {
                UtmSource = payload.UtmSource,
                UtmMedium = payload.UtmMedium,
                UtmCampaign = payload.UtmCampaign,
                UtmTerm = payload.UtmTerm,
                UtmContent = payload.UtmContent,
                ClickId = payload.ClickId,
                ReferringSite = payload.ReferringSite,
                LandingPage = payload.LandingPage
            });

            if (!data.HasAnyAttribution)
            {
                ClearAttribution();
                return null;
            }

            context.Items[HttpContextItemKey] = data;
            return data;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to read order attribution cookie; clearing.");
            ClearAttribution();
            return null;
        }
    }

    public bool CaptureFromHttpContext()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return false;
        }

        var incoming = ExtractFromRequest(context.Request);
        if (!incoming.HasAnyAttribution)
        {
            return false;
        }

        var existing = GetCurrentAttribution();
        var merged = MergeAttribution(existing, incoming);
        if (merged == null || AreEquivalent(existing, merged))
        {
            return false;
        }

        return SetAttribution(merged);
    }

    public bool SetAttribution(OrderAttributionData attribution)
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null || attribution == null)
        {
            return false;
        }

        var sanitized = Sanitize(attribution);
        if (!sanitized.HasAnyAttribution)
        {
            return false;
        }

        context.Items[HttpContextItemKey] = sanitized;

        if (context.Response.HasStarted)
        {
            return true;
        }

        try
        {
            var expiresUtc = DateTime.UtcNow.Add(CookieLifetime);
            var payload = new OrderAttributionCookiePayload(
                sanitized.UtmSource,
                sanitized.UtmMedium,
                sanitized.UtmCampaign,
                sanitized.UtmTerm,
                sanitized.UtmContent,
                sanitized.ClickId,
                sanitized.ReferringSite,
                sanitized.LandingPage,
                ResolveActiveStoreId(),
                expiresUtc);

            var protector = dataProtectionProvider.CreateProtector(ResolveProtectorPurpose());
            var encrypted = protector.Protect(JsonSerializer.Serialize(payload, JsonOptions));
            var cookieName = StorefrontCookieHelper.ResolveCookieName(
                Constants.Cookies.OrderAttribution,
                storeContext);

            context.Response.Cookies.Append(
                cookieName,
                encrypted,
                StorefrontCookieHelper.BuildAppendOptions(
                    settings.Value.Cookies,
                    context,
                    expires: new DateTimeOffset(expiresUtc, TimeSpan.Zero),
                    httpOnly: true,
                    defaultSameSite: SameSiteMode.Lax,
                    requireSecureWhenDefault: false,
                    isEssential: false));

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist order attribution cookie.");
            return false;
        }
    }

    public void ClearAttribution()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return;
        }

        context.Items.Remove(HttpContextItemKey);
        if (context.Response.HasStarted)
        {
            return;
        }

        var cookieName = StorefrontCookieHelper.ResolveCookieName(
            Constants.Cookies.OrderAttribution,
            storeContext);
        context.Response.Cookies.Delete(
            cookieName,
            StorefrontCookieHelper.BuildDeleteOptions(
                settings.Value.Cookies,
                context,
                httpOnly: true,
                defaultSameSite: SameSiteMode.Lax,
                requireSecureWhenDefault: false));
    }

    public bool ApplyToBasket(Basket basket)
    {
        if (basket == null)
        {
            return false;
        }

        var current = GetCurrentAttribution();
        if (current == null || !current.HasAnyAttribution)
        {
            return false;
        }

        var basketCurrent = new OrderAttributionData
        {
            UtmSource = basket.UtmSource,
            UtmMedium = basket.UtmMedium,
            UtmCampaign = basket.UtmCampaign,
            UtmTerm = basket.UtmTerm,
            UtmContent = basket.UtmContent,
            ClickId = basket.ClickId,
            ReferringSite = basket.ReferringSite,
            LandingPage = basket.LandingPage
        };

        var merged = MergeAttribution(basketCurrent.HasAnyAttribution ? basketCurrent : null, current);
        if (merged == null || AreEquivalent(basketCurrent, merged))
        {
            return false;
        }

        basket.UtmSource = merged.UtmSource;
        basket.UtmMedium = merged.UtmMedium;
        basket.UtmCampaign = merged.UtmCampaign;
        basket.UtmTerm = merged.UtmTerm;
        basket.UtmContent = merged.UtmContent;
        basket.ClickId = merged.ClickId;
        basket.ReferringSite = merged.ReferringSite;
        basket.LandingPage = merged.LandingPage;
        return true;
    }

    internal static OrderAttributionData ExtractFromRequest(HttpRequest request)
    {
        var query = request.Query;
        string? clickId = null;
        foreach (var param in ClickIdQueryParams)
        {
            var candidate = GetFirstQueryValue(query, param);
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                clickId = SanitizeToken(candidate, MaxClickIdLength);
                if (!string.IsNullOrWhiteSpace(clickId))
                {
                    break;
                }
            }
        }

        var referringSite = ExtractExternalReferrer(request);
        var landingPage = ExtractSafeLandingPath(request);

        return new OrderAttributionData
        {
            UtmSource = SanitizeToken(GetFirstQueryValue(query, "utm_source"), MaxUtmLength),
            UtmMedium = SanitizeToken(GetFirstQueryValue(query, "utm_medium"), MaxUtmLength),
            UtmCampaign = SanitizeToken(GetFirstQueryValue(query, "utm_campaign"), MaxUtmLength),
            UtmTerm = SanitizeToken(GetFirstQueryValue(query, "utm_term"), MaxUtmLength),
            UtmContent = SanitizeToken(GetFirstQueryValue(query, "utm_content"), MaxUtmLength),
            ClickId = clickId,
            ReferringSite = referringSite,
            LandingPage = landingPage
        };
    }

    internal static OrderAttributionData? MergeAttribution(
        OrderAttributionData? existing,
        OrderAttributionData incoming)
    {
        if (!incoming.HasAnyAttribution)
        {
            return existing;
        }

        // Case 1: Incoming request carries campaign parameters (UTMs or Click ID) -> last non-direct campaign touch wins.
        // Replace all campaign fields together so stale click IDs/terms from an earlier campaign never mix with the new one.
        if (incoming.HasCampaignData)
        {
            return new OrderAttributionData
            {
                UtmSource = incoming.UtmSource,
                UtmMedium = incoming.UtmMedium,
                UtmCampaign = incoming.UtmCampaign,
                UtmTerm = incoming.UtmTerm,
                UtmContent = incoming.UtmContent,
                ClickId = incoming.ClickId,
                ReferringSite = incoming.ReferringSite ?? (existing?.HasCampaignData == false ? existing.ReferringSite : null),
                LandingPage = incoming.LandingPage ?? existing?.LandingPage
            };
        }

        // Case 2: Incoming request carries an external referrer (no UTMs/Click ID).
        if (!string.IsNullOrWhiteSpace(incoming.ReferringSite))
        {
            // Never clobber an existing paid/UTM campaign attribution with a subsequent organic/untagged referral.
            if (existing is { HasCampaignData: true })
            {
                return existing;
            }

            return new OrderAttributionData
            {
                ReferringSite = incoming.ReferringSite,
                LandingPage = incoming.LandingPage ?? existing?.LandingPage
            };
        }

        // Case 3: Direct visit (landing page only) -> capture only when no attribution exists yet.
        if (existing is { HasAnyAttribution: true })
        {
            return existing;
        }

        return new OrderAttributionData
        {
            LandingPage = incoming.LandingPage
        };
    }

    internal static string? ExtractExternalReferrer(HttpRequest request)
    {
        var rawReferer = request.Headers.Referer.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (string.IsNullOrWhiteSpace(rawReferer))
        {
            return null;
        }

        if (!Uri.TryCreate(rawReferer.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Ignore self-referrals from the same host
        var requestHost = request.Host.Host;
        if (!string.IsNullOrWhiteSpace(requestHost) &&
            string.Equals(uri.Host, requestHost, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Strip query string and fragment so external tokens/PII are never stored
        var cleanPath = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var cleanUrl = $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority}{cleanPath}";
        return SanitizeToken(cleanUrl, MaxUrlLength);
    }

    internal static string? ExtractSafeLandingPath(HttpRequest request)
    {
        var rawPath = $"{request.PathBase.Value}{request.Path.Value}";
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath[0] != '/')
        {
            return null;
        }

        if (rawPath.Length > 1 && (rawPath[1] == '/' || rawPath[1] == '\\'))
        {
            return null;
        }

        return SanitizeToken(rawPath, MaxUrlLength);
    }

    private static string? GetFirstQueryValue(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var values))
        {
            return null;
        }

        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }

    private static OrderAttributionData Sanitize(OrderAttributionData data) => new()
    {
        UtmSource = SanitizeToken(data.UtmSource, MaxUtmLength),
        UtmMedium = SanitizeToken(data.UtmMedium, MaxUtmLength),
        UtmCampaign = SanitizeToken(data.UtmCampaign, MaxUtmLength),
        UtmTerm = SanitizeToken(data.UtmTerm, MaxUtmLength),
        UtmContent = SanitizeToken(data.UtmContent, MaxUtmLength),
        ClickId = SanitizeToken(data.ClickId, MaxClickIdLength),
        ReferringSite = SanitizeReferrerUrl(data.ReferringSite),
        LandingPage = SanitizeLocalPath(data.LandingPage)
    };

    private static string? SanitizeReferrerUrl(string? value)
    {
        var cleaned = SanitizeToken(value, MaxUrlLength);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var cleanPath = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        return SanitizeToken($"{uri.Scheme.ToLowerInvariant()}://{uri.Authority}{cleanPath}", MaxUrlLength);
    }

    private static string? SanitizeLocalPath(string? value)
    {
        var cleaned = SanitizeToken(value, MaxUrlLength);
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned[0] != '/')
        {
            return null;
        }

        if (cleaned.Length > 1 && (cleaned[1] == '/' || cleaned[1] == '\\'))
        {
            return null;
        }

        return cleaned;
    }

    private static string? SanitizeToken(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        var buffer = new char[Math.Min(trimmed.Length, maxLength)];
        var count = 0;
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            if (count >= maxLength)
            {
                break;
            }

            buffer[count++] = ch;
        }

        if (count == 0)
        {
            return null;
        }

        var result = new string(buffer, 0, count).Trim();
        return result.Length == 0 ? null : result;
    }

    private static bool AreEquivalent(OrderAttributionData? a, OrderAttributionData? b)
    {
        if (a == null && b == null)
        {
            return true;
        }

        if (a == null || b == null)
        {
            return false;
        }

        return string.Equals(a.UtmSource, b.UtmSource, StringComparison.Ordinal) &&
               string.Equals(a.UtmMedium, b.UtmMedium, StringComparison.Ordinal) &&
               string.Equals(a.UtmCampaign, b.UtmCampaign, StringComparison.Ordinal) &&
               string.Equals(a.UtmTerm, b.UtmTerm, StringComparison.Ordinal) &&
               string.Equals(a.UtmContent, b.UtmContent, StringComparison.Ordinal) &&
               string.Equals(a.ClickId, b.ClickId, StringComparison.Ordinal) &&
               string.Equals(a.ReferringSite, b.ReferringSite, StringComparison.Ordinal) &&
               string.Equals(a.LandingPage, b.LandingPage, StringComparison.Ordinal);
    }

    private Guid? ResolveActiveStoreId() =>
        storeContext?.CurrentStoreId is { } id && id != Guid.Empty ? id : null;

    private string ResolveProtectorPurpose()
    {
        if (storeContext == null ||
            storeContext.IsDefaultStore ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return ProtectorPurpose;
        }

        return $"{ProtectorPurpose}:{storeContext.CurrentStoreId:N}";
    }
}
