using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// Controller for UCP v2026-08-25 discovery and OAuth metadata endpoints under /.well-known.
/// </summary>
[ApiController]
[Route(".well-known")]
[AllowAnonymous]
[EnableRateLimiting("ucp")]
public partial class WellKnownController(
    ICommerceProtocolManager protocolManager,
    ISigningKeyStore signingKeyStore,
    IOptions<ProtocolSettings> settings,
    IHostEnvironment? hostEnvironment = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ILogger<WellKnownController>? logger = null) : ControllerBase
{
    private const int MinManifestCacheSeconds = 60;

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex("^[a-zA-Z0-9._-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex ValidAgentIdRegex();

    /// <summary>
    /// Gets the protocol manifest/profile for discovery (e.g. /.well-known/ucp).
    /// Includes Vary: UCP-Agent, Cache-Control (>= 60s floor), and strong ETag / 304 support.
    /// </summary>
    [HttpGet("{protocol}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetManifest(string protocol, CancellationToken ct)
    {
        await protocolManager.GetAdaptersAsync(ct);

        if (!protocolManager.IsProtocolSupported(protocol))
        {
            return NotFound(new
            {
                code = ProtocolErrorCodes.NotFound,
                content = $"Protocol '{protocol}' is not supported or disabled."
            });
        }

        // Only trust agent identity verified by AgentAuthenticationMiddleware (do not bypass middleware checks)
        var agentIdentity = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);

        var manifest = await protocolManager.GetNegotiatedManifestAsync(protocol, agentIdentity, ct);
        if (manifest == null)
        {
            if (agentIdentity?.Capabilities is { Count: > 0 })
            {
                return StatusCode(StatusCodes.Status422UnprocessableEntity, new
                {
                    code = ProtocolErrorCodes.CapabilityUnsupported,
                    content = "No mutually supported capabilities were found between platform and business profiles."
                });
            }

            return NotFound(new
            {
                code = ProtocolErrorCodes.NotFound,
                content = $"Protocol '{protocol}' manifest not available."
            });
        }

        var maxAgeSeconds = Math.Max(MinManifestCacheSeconds, settings.Value.ManifestCacheDurationMinutes * 60);
        Response.Headers.CacheControl = $"public, max-age={maxAgeSeconds}";
        Response.Headers.Append("Vary", ProtocolHeaders.UcpAgent);

        var serialized = JsonSerializer.Serialize(manifest, CanonicalJsonOptions);
        var etag = ComputeETag(serialized);
        Response.Headers.ETag = etag;

        if (Request.Headers.TryGetValue("If-None-Match", out var ifNoneMatch) &&
            ifNoneMatch.Any(v => MatchesETag(v, etag)))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return Content(serialized, "application/json; charset=utf-8");
    }

    /// <summary>
    /// Development-only simulated UCP v2026-08-25 platform profile endpoint for backoffice Strict Mode testing.
    /// </summary>
    [HttpGet("ucp-test-agent/{agentId}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(UcpAgentProfile), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetUcpTestAgentProfile(string agentId, CancellationToken ct)
    {
        if (hostEnvironment == null || !hostEnvironment.IsDevelopment())
        {
            return NotFound(new
            {
                code = ProtocolErrorCodes.NotFound,
                content = "UCP test agent profile endpoint is only available in Development."
            });
        }

        var normalizedAgentId = agentId.Trim();
        if (!ValidAgentIdRegex().IsMatch(normalizedAgentId))
        {
            return BadRequest(new
            {
                code = ProtocolErrorCodes.BadRequest,
                content = "Invalid agentId. Only alphanumeric characters, '.', '_', and '-' (max 64 chars) are allowed."
            });
        }

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings);
        var publicKeys = await signingKeyStore.GetPublicKeysAsync(ct);

        var signingKeys = publicKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.Kid) &&
                        !string.IsNullOrWhiteSpace(k.Kty))
            .Select(k => new UcpSigningKey
            {
                Kid = k.Kid!,
                Kty = k.Kty!,
                Crv = k.Crv,
                X = k.X,
                Y = k.Y,
                Use = string.IsNullOrWhiteSpace(k.Use) ? "sig" : k.Use,
                Alg = string.IsNullOrWhiteSpace(k.Alg) ? "ES256" : k.Alg,
                KeyOps = ["verify"]
            })
            .ToList();

        var version = effectiveUcp.Version;
        var profile = new UcpAgentProfile
        {
            Name = $"Merchello Simulated UCP Agent ({normalizedAgentId})",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = version,
                Services = new Dictionary<string, List<UcpServiceBinding>>
                {
                    [UcpServiceNames.Shopping] =
                    [
                        new UcpServiceBinding
                        {
                            Version = version,
                            Spec = $"https://ucp.dev/{version}/specification/overview/",
                            Transport = "rest",
                            Schema = $"https://ucp.dev/{version}/services/shopping/rest.openapi.json"
                        }
                    ]
                },
                Capabilities = BuildSimulatedAgentCapabilities(effectiveUcp),
                PaymentHandlers = new Dictionary<string, List<UcpPaymentHandlerDeclaration>>()
            },
            Keys = signingKeys
        };

        Response.Headers.CacheControl = "no-store";
        return Ok(profile);
    }

    /// <summary>
    /// OAuth 2.0 Authorization Server Metadata (RFC 8414) for UCP v2026-08-25 Identity Linking capability.
    /// </summary>
    [HttpGet("oauth-authorization-server")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOAuthMetadata(CancellationToken ct)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings);
        if (!effectiveUcp.Capabilities.IdentityLinking)
        {
            return NotFound(new
            {
                code = ProtocolErrorCodes.NotFound,
                content = "Identity linking is not enabled."
            });
        }

        var baseUrl = ResolveCanonicalBaseUrl(runtimeSettings);
        var scopes = BuildOAuthScopes(effectiveUcp);

        Response.Headers.CacheControl = $"public, max-age={Math.Max(MinManifestCacheSeconds, settings.Value.ManifestCacheDurationMinutes * 60)}";
        return Ok(new
        {
            issuer = baseUrl,
            authorization_endpoint = $"{baseUrl}/oauth/authorize",
            token_endpoint = $"{baseUrl}/oauth/token",
            revocation_endpoint = $"{baseUrl}/oauth/revoke",
            scopes_supported = scopes,
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_basic", "client_secret_post" },
            code_challenge_methods_supported = new[] { "S256" }
        });
    }

    /// <summary>
    /// OAuth 2.0 Protected Resource Metadata (RFC 9728) recommended by UCP v2026-08-25 Identity Linking.
    /// </summary>
    [HttpGet("oauth-protected-resource")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOAuthProtectedResourceMetadata(CancellationToken ct)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings);
        if (!effectiveUcp.Capabilities.IdentityLinking)
        {
            return NotFound(new
            {
                code = ProtocolErrorCodes.NotFound,
                content = "Identity linking is not enabled."
            });
        }

        var baseUrl = ResolveCanonicalBaseUrl(runtimeSettings);
        var scopes = BuildOAuthScopes(effectiveUcp);

        Response.Headers.CacheControl = $"public, max-age={Math.Max(MinManifestCacheSeconds, settings.Value.ManifestCacheDurationMinutes * 60)}";
        return Ok(new
        {
            resource = $"{baseUrl}/api/v1",
            authorization_servers = new[] { baseUrl },
            scopes_supported = scopes,
            bearer_methods_supported = new[] { "header" }
        });
    }

    private static List<string> BuildOAuthScopes(UcpSettings ucp)
    {
        var scopes = new List<string>();
        if (ucp.Capabilities.Checkout)
        {
            scopes.Add($"{UcpCapabilityNames.Checkout}:manage");
        }
        if (ucp.Capabilities.Cart)
        {
            scopes.Add($"{UcpCapabilityNames.Cart}:manage");
        }
        if (ucp.Capabilities.Order)
        {
            scopes.Add($"{UcpCapabilityNames.Order}:read");
        }
        return scopes;
    }

    private async Task<MerchelloStoreRuntimeSettings?> GetRuntimeSettingsSafeAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        try
        {
            return await storeSettingsService.GetRuntimeSettingsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Failed to load runtime store settings in WellKnownController; falling back to appsettings.");
            return null;
        }
    }

    private UcpSettings BuildEffectiveUcpSettings(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var db = runtimeSettings?.Ucp;
        var cfg = settings.Value.Ucp;

        return new UcpSettings
        {
            Version = cfg.Version,
            AllowedAgents = db?.AllowedAgents ?? cfg.AllowedAgents,
            SigningKeyRotationDays = cfg.SigningKeyRotationDays,
            WebhookTimeoutSeconds = db?.WebhookTimeoutSeconds ?? cfg.WebhookTimeoutSeconds,
            Capabilities = new UcpCapabilitySettings
            {
                Checkout = db?.CapabilityCheckout ?? cfg.Capabilities.Checkout,
                Order = db?.CapabilityOrder ?? cfg.Capabilities.Order,
                IdentityLinking = db?.CapabilityIdentityLinking ?? cfg.Capabilities.IdentityLinking,
                Cart = db?.CapabilityCart ?? cfg.Capabilities.Cart,
                CatalogSearch = db?.CapabilityCatalogSearch ?? cfg.Capabilities.CatalogSearch,
                CatalogLookup = db?.CapabilityCatalogLookup ?? cfg.Capabilities.CatalogLookup
            },
            Extensions = new UcpExtensionSettings
            {
                Discount = db?.ExtensionDiscount ?? cfg.Extensions.Discount,
                Fulfillment = db?.ExtensionFulfillment ?? cfg.Extensions.Fulfillment,
                BuyerConsent = db?.ExtensionBuyerConsent ?? cfg.Extensions.BuyerConsent,
                Ap2Mandates = db?.ExtensionAp2Mandates ?? cfg.Extensions.Ap2Mandates
            }
        };
    }

    private string ResolveCanonicalBaseUrl(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var configuredBaseUrl = runtimeSettings?.Ucp.PublicBaseUrl;
        if (string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            configuredBaseUrl = settings.Value.PublicBaseUrl;
        }

        if (string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            configuredBaseUrl = runtimeSettings?.Merchello.Store.WebsiteUrl;
        }

        if (!string.IsNullOrWhiteSpace(configuredBaseUrl) &&
            Uri.TryCreate(configuredBaseUrl.Trim(), UriKind.Absolute, out var parsed) &&
            (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return parsed.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        var scheme = settings.Value.RequireHttps ? Uri.UriSchemeHttps : Request.Scheme;
        return $"{scheme}://{Request.Host}".TrimEnd('/');
    }

    private static Dictionary<string, List<UcpAgentCapability>> BuildSimulatedAgentCapabilities(UcpSettings ucp)
    {
        var v = ucp.Version;
        var capabilities = new Dictionary<string, List<UcpAgentCapability>>(StringComparer.Ordinal);

        if (ucp.Capabilities.Checkout)
        {
            capabilities[UcpCapabilityNames.Checkout] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/checkout/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/checkout.json"
                }
            ];
        }

        if (ucp.Capabilities.Cart)
        {
            capabilities[UcpCapabilityNames.Cart] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/cart/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/cart.json"
                }
            ];
        }

        if (ucp.Capabilities.CatalogSearch)
        {
            capabilities[UcpCapabilityNames.CatalogSearch] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/catalog/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/catalog_search.json"
                }
            ];
        }

        if (ucp.Capabilities.CatalogLookup)
        {
            capabilities[UcpCapabilityNames.CatalogLookup] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/catalog/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/catalog_lookup.json"
                }
            ];
        }

        if (ucp.Capabilities.Checkout || ucp.Capabilities.Cart)
        {
            if (ucp.Extensions.Discount)
            {
                capabilities[UcpExtensionNames.Discount] =
                [
                    new UcpAgentCapability
                    {
                        Version = v,
                        Spec = $"https://ucp.dev/{v}/specification/discount/",
                        Schema = $"https://ucp.dev/{v}/schemas/shopping/discount.json"
                    }
                ];
            }

            if (ucp.Extensions.BuyerConsent)
            {
                capabilities[UcpExtensionNames.BuyerConsent] =
                [
                    new UcpAgentCapability
                    {
                        Version = v,
                        Spec = $"https://ucp.dev/{v}/specification/buyer-consent/",
                        Schema = $"https://ucp.dev/{v}/schemas/shopping/buyer_consent.json"
                    }
                ];
            }
        }

        if (ucp.Capabilities.Checkout || ucp.Capabilities.CatalogSearch || ucp.Capabilities.CatalogLookup)
        {
            if (ucp.Extensions.Fulfillment)
            {
                capabilities[UcpExtensionNames.Fulfillment] =
                [
                    new UcpAgentCapability
                    {
                        Version = v,
                        Spec = $"https://ucp.dev/{v}/specification/fulfillment/",
                        Schema = $"https://ucp.dev/{v}/schemas/shopping/fulfillment.json",
                        Config = new UcpAgentCapabilityConfig { SupportsMultiGroup = true }
                    }
                ];
            }
        }

        if (ucp.Capabilities.Checkout && ucp.Extensions.Ap2Mandates)
        {
            capabilities[UcpExtensionNames.Ap2Mandates] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/ap2-mandates/",
                    Schema = $"https://ucp.dev/{v}/schemas/common/payment_ap2_mandate.json"
                }
            ];
        }

        if (ucp.Capabilities.Order)
        {
            capabilities[UcpCapabilityNames.Order] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/order/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/order.json"
                }
            ];
        }

        if (ucp.Capabilities.IdentityLinking)
        {
            capabilities[UcpCapabilityNames.IdentityLinking] =
            [
                new UcpAgentCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/identity-linking/",
                    Schema = $"https://ucp.dev/{v}/schemas/common/identity_linking.json"
                }
            ];
        }

        return capabilities;
    }

    private static string ComputeETag(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return $"\"{Convert.ToHexString(hash)[..24].ToLowerInvariant()}\"";
    }

    private static bool MatchesETag(string? ifNoneMatchHeader, string currentETag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader))
        {
            return false;
        }

        foreach (var rawTag in ifNoneMatchHeader.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawTag.Trim();
            if (trimmed == "*" ||
                string.Equals(trimmed, currentETag, StringComparison.Ordinal) ||
                string.Equals(trimmed, "W/" + currentETag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
