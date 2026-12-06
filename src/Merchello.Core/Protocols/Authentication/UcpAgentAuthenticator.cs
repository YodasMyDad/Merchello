using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Protocols.Authentication;

/// <summary>
/// UCP v2026-08-25 authenticator for discovery and transactional protocol API requests.
/// Verifies RFC 9421 HTTP Message Signatures + RFC 9530 Content-Digest against platform profile <c>keys[]</c>,
/// with rate-limited cache busting on unknown <c>kid</c>.
/// </summary>
public class UcpAgentAuthenticator(
    IUcpAgentProfileService agentProfileService,
    IUcpHttpMessageSigner httpMessageSigner,
    ILogger<UcpAgentAuthenticator> logger) : IAgentAuthenticator
{
    private const int MaxRequestBodyBytes = 2 * 1024 * 1024; // 2 MB defensive cap

    private static readonly PathString[] TransactionalPathPrefixes =
    [
        new("/api/v1/checkout-sessions"),
        new("/api/v1/orders"),
        new("/api/v1/carts"),
        new("/api/v1/catalog")
    ];

    public string Alias => ProtocolAliases.Ucp;

    public async Task<AgentAuthenticationResult> AuthenticateAsync(
        HttpRequest request,
        CancellationToken ct = default)
    {
        if (!request.Headers.TryGetValue(ProtocolHeaders.UcpAgent, out var rawAgentHeader) ||
            string.IsNullOrWhiteSpace(rawAgentHeader))
        {
            return AgentAuthenticationResult.Failure(
                $"Missing required {ProtocolHeaders.UcpAgent} header.",
                ProtocolErrorCodes.MissingUcpAgent,
                StatusCodes.Status401Unauthorized);
        }

        var headerValue = rawAgentHeader.ToString();
        var agentInfo = UcpAgentHeaderParser.ParseAgentInfo(headerValue);
        if (agentInfo?.ProfileUri == null)
        {
            return AgentAuthenticationResult.Failure(
                $"Invalid {ProtocolHeaders.UcpAgent} header format.",
                ProtocolErrorCodes.InvalidProfileUrl,
                StatusCodes.Status400BadRequest);
        }

        var fetchResult = await agentProfileService.FetchProfileAsync(agentInfo.ProfileUri, forceRefresh: false, ct);
        if (!fetchResult.Success || fetchResult.Profile == null)
        {
            return AgentAuthenticationResult.Failure(
                fetchResult.ErrorMessage ?? "Unable to resolve UCP agent profile.",
                fetchResult.ErrorCode ?? ProtocolErrorCodes.ProfileUnreachable,
                fetchResult.StatusCode);
        }

        var profile = fetchResult.Profile;

        if (!IsTransactionalPath(request.Path))
        {
            return AgentAuthenticationResult.Success(BuildIdentity(agentInfo.ProfileUri, profile));
        }

        // Verify RFC 9421 HTTP Message Signature + RFC 9530 Content-Digest on all transactional paths
        if (!request.Headers.TryGetValue(ProtocolHeaders.SignatureInput, out var sigInput) ||
            string.IsNullOrWhiteSpace(sigInput) ||
            !request.Headers.TryGetValue(ProtocolHeaders.Signature, out var sig) ||
            string.IsNullOrWhiteSpace(sig))
        {
            return AgentAuthenticationResult.Failure(
                $"Missing required {ProtocolHeaders.SignatureInput} or {ProtocolHeaders.Signature} header.",
                ProtocolErrorCodes.SignatureMissing,
                StatusCodes.Status401Unauthorized);
        }

        var (readOk, rawBodyBytes, readErrorCode, readErrorMessage, readStatusCode) =
            await ReadBoundedRawBodyAsync(request, ct);
        if (!readOk)
        {
            return AgentAuthenticationResult.Failure(
                readErrorMessage ?? "Failed to read request body.",
                readErrorCode ?? ProtocolErrorCodes.BadRequest,
                readStatusCode);
        }

        var keys = profile.Keys ?? [];
        var verification = httpMessageSigner.VerifyRequest(request, rawBodyBytes, keys);

        // Per UCP v2026-08-25 signatures.md: on unknown kid, perform one rate-limited profile refresh and retry
        if (!verification.IsValid && verification.IsKeyNotFound)
        {
            logger.LogDebug(
                "Unknown signing key id on request from {ProfileUri}; attempting rate-limited profile refresh.",
                agentInfo.ProfileUri);

            var refreshed = await agentProfileService.FetchProfileAsync(agentInfo.ProfileUri, forceRefresh: true, ct);
            if (refreshed.Success && refreshed.Profile != null)
            {
                profile = refreshed.Profile;
                keys = profile.Keys ?? [];
                verification = httpMessageSigner.VerifyRequest(request, rawBodyBytes, keys);
            }
        }

        if (!verification.IsValid)
        {
            logger.LogWarning(
                "UCP RFC 9421 signature verification failed for {ProfileUri}: {ErrorCode} - {ErrorMessage}",
                agentInfo.ProfileUri,
                verification.ErrorCode,
                verification.ErrorMessage);

            return AgentAuthenticationResult.Failure(
                verification.ErrorMessage ?? "HTTP Message Signature verification failed.",
                verification.ErrorCode ?? ProtocolErrorCodes.SignatureInvalid,
                verification.StatusCode);
        }

        return AgentAuthenticationResult.Success(BuildIdentity(agentInfo.ProfileUri, profile));
    }

    private static AgentIdentity BuildIdentity(string profileUri, UcpAgentProfile profile)
    {
        var capabilityNames = profile.GetCapabilityNames();
        Dictionary<string, IReadOnlyList<string>>? capabilityVersions = null;

        if (profile.Ucp?.Capabilities is { Count: > 0 })
        {
            capabilityVersions = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, entries) in profile.Ucp.Capabilities)
            {
                if (string.IsNullOrWhiteSpace(name) || entries == null || entries.Count == 0)
                {
                    continue;
                }

                var versions = entries
                    .Select(e => e.Version)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (versions.Count > 0)
                {
                    capabilityVersions[name] = versions;
                }
            }
        }

        return new AgentIdentity
        {
            AgentId = profileUri,
            ProfileUri = profileUri,
            Protocol = ProtocolAliases.Ucp,
            ProtocolVersion = profile.Ucp?.Version,
            Capabilities = capabilityNames,
            CapabilityVersions = capabilityVersions,
            SupportsMultiGroupFulfillment = profile.SupportsMultiGroupFulfillment()
        };
    }

    private static bool IsTransactionalPath(PathString path)
        => TransactionalPathPrefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    private async Task<(bool Ok, byte[] Body, string? ErrorCode, string? ErrorMessage, int StatusCode)> ReadBoundedRawBodyAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        try
        {
            if (request.ContentLength is > MaxRequestBodyBytes)
            {
                return (
                    false,
                    [],
                    ProtocolErrorCodes.RequestTooLarge,
                    $"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.",
                    StatusCodes.Status400BadRequest);
            }

            request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxRequestBodyBytes);
            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var total = 0;

            while (true)
            {
                var read = await request.Body.ReadAsync(chunk, ct);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxRequestBodyBytes)
                {
                    return (
                        false,
                        [],
                        ProtocolErrorCodes.RequestTooLarge,
                        $"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.",
                        StatusCodes.Status400BadRequest);
                }

                buffer.Write(chunk, 0, read);
            }

            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }

            return (true, buffer.ToArray(), null, null, StatusCodes.Status200OK);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read raw request body for UCP RFC 9421 signature verification");
            return (
                false,
                [],
                ProtocolErrorCodes.BadRequest,
                "Unable to read request body for signature verification.",
                StatusCodes.Status400BadRequest);
        }
    }
}
