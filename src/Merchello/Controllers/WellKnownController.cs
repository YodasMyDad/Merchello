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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// Controller for protocol discovery endpoints at /.well-known/{protocol}.
/// </summary>
[ApiController]
[Route(".well-known")]
[AllowAnonymous]
public partial class WellKnownController(
    ICommerceProtocolManager protocolManager,
    ISigningKeyStore signingKeyStore,
    IOptions<ProtocolSettings> settings,
    IHostEnvironment? hostEnvironment = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ControllerBase
{
    [GeneratedRegex("^[a-zA-Z0-9._-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex ValidAgentIdRegex();
    /// <summary>
    /// Gets the protocol manifest/profile for discovery.
    /// </summary>
    /// <param name="protocol">The protocol alias (e.g., "ucp").</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The protocol manifest or 404 if not found/disabled.</returns>
    [HttpGet("{protocol}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetManifest(string protocol, CancellationToken ct)
    {
        // Ensure adapters are loaded (triggers ExtensionManager discovery on first call)
        await protocolManager.GetAdaptersAsync(ct);

        // Check if the specific protocol is supported
        if (!protocolManager.IsProtocolSupported(protocol))
        {
            return NotFound(new { error = $"Protocol '{protocol}' is not supported" });
        }

        // Get agent identity from headers for capability negotiation
        var agentIdentity = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext) ?? ParseAgentIdentity();

        // Get the manifest (negotiated if agent provides capabilities)
        var manifest = await protocolManager.GetNegotiatedManifestAsync(protocol, agentIdentity, ct);
        if (manifest == null)
        {
            return NotFound(new { error = $"Protocol '{protocol}' manifest not available" });
        }

        // Add cache headers per spec recommendation
        Response.Headers.CacheControl = $"public, max-age={settings.Value.ManifestCacheDurationMinutes * 60}";

        return Ok(manifest);
    }

    [HttpGet("ucp-test-agent/{agentId}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(UcpAgentProfile), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetUcpTestAgentProfile(string agentId, CancellationToken ct)
    {
        if (hostEnvironment == null || !hostEnvironment.IsDevelopment())
        {
            return NotFound();
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        if (normalizedAgentId == null || !ValidAgentIdRegex().IsMatch(normalizedAgentId))
        {
            return BadRequest(new { error = "AgentId must be 1-64 alphanumeric, dot, underscore, or hyphen characters." });
        }

        var effectiveUcp = await ResolveEffectiveUcpSettingsAsync(ct);

        var publicKeys = await signingKeyStore.GetPublicKeysAsync(ct);
        var signingKeys = publicKeys
            .Where(k =>
                !string.IsNullOrWhiteSpace(k.Kid) &&
                !string.IsNullOrWhiteSpace(k.Kty) &&
                !string.IsNullOrWhiteSpace(k.Crv) &&
                !string.IsNullOrWhiteSpace(k.X) &&
                !string.IsNullOrWhiteSpace(k.Y))
            .Select(k => new UcpSigningKey
            {
                Kty = k.Kty!,
                Kid = k.Kid!,
                Crv = k.Crv!,
                X = k.X!,
                Y = k.Y!,
                Use = string.IsNullOrWhiteSpace(k.Use) ? "sig" : k.Use!,
                Alg = string.IsNullOrWhiteSpace(k.Alg) ? "ES256" : k.Alg!
            })
            .ToList();

        var capabilities = BuildSimulatedAgentCapabilities(effectiveUcp);
        var profile = new UcpAgentProfile
        {
            Name = $"Merchello UCP Test Agent ({normalizedAgentId})",
            Ucp = new UcpAgentProfileMetadata
            {
                Version = effectiveUcp.Version,
                Capabilities = capabilities,
                SigningKeys = signingKeys
            },
            SigningKeys = signingKeys
        };

        Response.Headers.CacheControl = "no-store";
        return Ok(profile);
    }

    /// <summary>
    /// OAuth 2.0 Authorization Server Metadata endpoint.
    /// Only available when Identity Linking capability is enabled.
    /// </summary>
    [HttpGet("oauth-authorization-server")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOAuthMetadata(CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings);

        // Check if UCP Identity Linking capability is enabled
        if (!effectiveUcp.Capabilities.IdentityLinking)
        {
            return NotFound(new { error = "OAuth metadata not available" });
        }

        // Return OAuth 2.0 Authorization Server Metadata per RFC 8414
        var baseUrl = ResolveCanonicalBaseUrl(runtimeSettings);

        var metadata = new
        {
            issuer = baseUrl,
            authorization_endpoint = $"{baseUrl}/oauth/authorize",
            token_endpoint = $"{baseUrl}/oauth/token",
            revocation_endpoint = $"{baseUrl}/oauth/revoke",
            scopes_supported = new[] { "ucp:scopes:checkout_session" },
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_basic" },
            code_challenge_methods_supported = new[] { "S256" }
        };

        return Ok(metadata);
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
        catch
        {
            return null;
        }
    }

    private async Task<UcpSettings> ResolveEffectiveUcpSettingsAsync(CancellationToken ct)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        return BuildEffectiveUcpSettings(runtimeSettings);
    }

    private UcpSettings BuildEffectiveUcpSettings(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var cfg = settings.Value.Ucp;
        var db = runtimeSettings?.Ucp;
        if (db == null)
        {
            return cfg;
        }

        return new UcpSettings
        {
            Version = cfg.Version,
            AllowedAgents = db.AllowedAgents ?? cfg.AllowedAgents,
            SigningKeyRotationDays = cfg.SigningKeyRotationDays,
            WebhookTimeoutSeconds = db.WebhookTimeoutSeconds ?? cfg.WebhookTimeoutSeconds,
            Capabilities = new UcpCapabilitySettings
            {
                Checkout = db.CapabilityCheckout ?? cfg.Capabilities.Checkout,
                Order = db.CapabilityOrder ?? cfg.Capabilities.Order,
                IdentityLinking = db.CapabilityIdentityLinking ?? cfg.Capabilities.IdentityLinking,
                Cart = db.CapabilityCart ?? cfg.Capabilities.Cart,
                CatalogSearch = db.CapabilityCatalogSearch ?? cfg.Capabilities.CatalogSearch,
                CatalogLookup = db.CapabilityCatalogLookup ?? cfg.Capabilities.CatalogLookup
            },
            Extensions = new UcpExtensionSettings
            {
                Discount = db.ExtensionDiscount ?? cfg.Extensions.Discount,
                Fulfillment = db.ExtensionFulfillment ?? cfg.Extensions.Fulfillment,
                BuyerConsent = db.ExtensionBuyerConsent ?? cfg.Extensions.BuyerConsent,
                Ap2Mandates = db.ExtensionAp2Mandates ?? cfg.Extensions.Ap2Mandates
            }
        };
    }

    private string ResolveCanonicalBaseUrl(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp?.PublicBaseUrl,
            settings.Value.PublicBaseUrl,
            runtimeSettings?.Merchello?.Store?.WebsiteUrl
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var parsed) &&
                (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return parsed.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            }
        }

        return $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
    }

    private AgentIdentity? ParseAgentIdentity()
    {
        // Check for UCP-Agent header
        if (!Request.Headers.TryGetValue(ProtocolHeaders.UcpAgent, out var agentHeader))
        {
            return null;
        }

        var headerValue = agentHeader.ToString();
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        // Parse profile using the shared UCP header parser
        var profileUri = UcpAgentHeaderParser.GetProfileUri(headerValue);
        if (string.IsNullOrEmpty(profileUri))
        {
            return null;
        }

        return new AgentIdentity
        {
            AgentId = profileUri,
            ProfileUri = profileUri,
            Protocol = ProtocolAliases.Ucp,
            Capabilities = [] // Will be populated from profile fetch if needed
        };
    }

    private static List<UcpAgentCapability> BuildSimulatedAgentCapabilities(UcpSettings protocolSettings)
    {
        List<UcpAgentCapability> capabilities = [];

        if (protocolSettings.Capabilities.Checkout)
        {
            capabilities.Add(new UcpAgentCapability
            {
                Name = UcpCapabilityNames.Checkout,
                Version = protocolSettings.Version
            });

            if (protocolSettings.Extensions.Discount)
            {
                capabilities.Add(new UcpAgentCapability
                {
                    Name = UcpExtensionNames.Discount,
                    Version = protocolSettings.Version
                });
            }

            if (protocolSettings.Extensions.Fulfillment)
            {
                capabilities.Add(new UcpAgentCapability
                {
                    Name = UcpExtensionNames.Fulfillment,
                    Version = protocolSettings.Version
                });
            }

            if (protocolSettings.Extensions.BuyerConsent)
            {
                capabilities.Add(new UcpAgentCapability
                {
                    Name = UcpExtensionNames.BuyerConsent,
                    Version = protocolSettings.Version
                });
            }

            if (protocolSettings.Extensions.Ap2Mandates)
            {
                capabilities.Add(new UcpAgentCapability
                {
                    Name = UcpExtensionNames.Ap2Mandates,
                    Version = protocolSettings.Version
                });
            }
        }

        if (protocolSettings.Capabilities.Order)
        {
            capabilities.Add(new UcpAgentCapability
            {
                Name = UcpCapabilityNames.Order,
                Version = protocolSettings.Version
            });
        }

        if (protocolSettings.Capabilities.IdentityLinking)
        {
            capabilities.Add(new UcpAgentCapability
            {
                Name = UcpCapabilityNames.IdentityLinking,
                Version = protocolSettings.Version
            });
        }

        return capabilities;
    }
}
