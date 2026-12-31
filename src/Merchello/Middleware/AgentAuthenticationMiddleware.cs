using System.Globalization;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Middleware;

/// <summary>
/// Middleware that authenticates external UCP agents, validates protocol version & allowlist,
/// enforces durable idempotency replay/409 protection, and signs UCP REST responses per RFC 9421.
/// </summary>
public class AgentAuthenticationMiddleware(
    RequestDelegate next,
    ILogger<AgentAuthenticationMiddleware> logger,
    IOptions<ProtocolSettings> settings)
{
    private const int MaxIdempotencyBodyBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions ErrorJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly PathString[] ProtocolPathPrefixes =
    [
        new(ProtocolWellKnownPaths.Ucp),
        new(ProtocolWellKnownPaths.OAuthServer),
        new(ProtocolWellKnownPaths.OAuthProtectedResource),
        new("/api/v1/checkout-sessions"),
        new("/api/v1/orders"),
        new("/api/v1/carts"),
        new("/api/v1/catalog")
    ];

    private static readonly PathString[] TransactionalUcpPrefixes =
    [
        new("/api/v1/checkout-sessions"),
        new("/api/v1/orders"),
        new("/api/v1/carts"),
        new("/api/v1/catalog")
    ];

    public async Task InvokeAsync(
        HttpContext context,
        IMerchelloNotificationPublisher notificationPublisher,
        IEnumerable<IAgentAuthenticator> authenticators,
        IMerchelloStoreSettingsService? storeSettingsService = null,
        IUcpIdempotencyStore? idempotencyStore = null,
        IUcpHttpMessageSigner? responseSigner = null)
    {
        var path = context.Request.Path;
        if (!IsProtocolPath(path))
        {
            await next(context);
            return;
        }

        var protocol = DetectProtocol(context.Request);
        var isTransactionalUcp = string.Equals(protocol, ProtocolAliases.Ucp, StringComparison.OrdinalIgnoreCase) &&
                                 IsTransactionalUcpPath(path);

        // Validate Request-Id across ALL protocol & discovery routes BEFORE registering OnStarting echo callback.
        string? requestIdHeader = null;
        if (context.Request.Headers.TryGetValue(ProtocolHeaders.RequestId, out var rawReqId) &&
            !string.IsNullOrWhiteSpace(rawReqId))
        {
            var candidateRequestId = rawReqId.ToString().Trim();
            if (candidateRequestId.Length > 128 || !IsValidRequestIdHeader(candidateRequestId))
            {
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProtocolErrorCodes.InvalidRequestId,
                    $"{ProtocolHeaders.RequestId} header is invalid or exceeds maximum length of 128 characters.");
                return;
            }

            requestIdHeader = candidateRequestId;
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[ProtocolHeaders.RequestId] = requestIdHeader;
                return Task.CompletedTask;
            });
        }

        // 1. HTTPS enforcement
        if (settings.Value.RequireHttps && !context.Request.IsHttps)
        {
            logger.LogWarning("Rejected non-HTTPS protocol request to {Path}", path);
            await WriteProtocolErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                ProtocolErrorCodes.HttpsRequired,
                "HTTPS is required for protocol endpoints.");
            return;
        }

        // 2. Minimum TLS version enforcement (when TLS feature is available directly on Kestrel/host)
        var tlsFeature = context.Features.Get<ITlsHandshakeFeature>();
        if (tlsFeature != null && TryParseTlsVersion(settings.Value.MinimumTlsVersion, out var minTls))
        {
            var requestTls = ToComparableTlsVersion(tlsFeature.Protocol);
            if (requestTls != null && requestTls < minTls)
            {
                logger.LogWarning(
                    "Rejected protocol request with TLS {Protocol} below minimum {MinimumTlsVersion} on {Path}",
                    tlsFeature.Protocol,
                    settings.Value.MinimumTlsVersion,
                    path);
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    ProtocolErrorCodes.TlsVersionUnsupported,
                    $"TLS {settings.Value.MinimumTlsVersion} or higher is required.");
                return;
            }
        }

        // 3. Validate optional UCP-Agent header version parameter early (HTTP 422 per UCP v2026-08-25)
        if (context.Request.Headers.TryGetValue(ProtocolHeaders.UcpAgent, out var agentHeader))
        {
            var requestedHeaderVersion = UcpAgentHeaderParser.GetVersion(agentHeader.ToString());
            if (!string.IsNullOrWhiteSpace(requestedHeaderVersion) &&
                IsVersionUnsupported(requestedHeaderVersion, settings.Value.Ucp.Version))
            {
                logger.LogWarning(
                    "Rejected request with unsupported UCP header version {RequestedVersion}. Supported: {SupportedVersion}",
                    requestedHeaderVersion,
                    settings.Value.Ucp.Version);

                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status422UnprocessableEntity,
                    ProtocolErrorCodes.VersionUnsupported,
                    $"Protocol version '{requestedHeaderVersion}' is not supported. Supported version: '{settings.Value.Ucp.Version}'.");
                return;
            }
        }

        // 4. Transactional header pre-checks
        string? idempotencyKey = null;
        var requiresIdempotency = isTransactionalUcp && RequiresIdempotencyKey(context.Request.Method, path);
        if (isTransactionalUcp)
        {
            if (!context.Request.Headers.TryGetValue(ProtocolHeaders.UcpAgent, out var rawUcpAgent) ||
                string.IsNullOrWhiteSpace(rawUcpAgent))
            {
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    ProtocolErrorCodes.MissingUcpAgent,
                    $"Missing required {ProtocolHeaders.UcpAgent} header.");
                return;
            }

            if (!context.Request.Headers.TryGetValue(ProtocolHeaders.SignatureInput, out var rawSigInput) ||
                string.IsNullOrWhiteSpace(rawSigInput) ||
                !context.Request.Headers.TryGetValue(ProtocolHeaders.Signature, out var rawSig) ||
                string.IsNullOrWhiteSpace(rawSig))
            {
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    ProtocolErrorCodes.SignatureMissing,
                    $"Missing required {ProtocolHeaders.SignatureInput} or {ProtocolHeaders.Signature} header.");
                return;
            }

            if (requiresIdempotency)
            {
                if (!context.Request.Headers.TryGetValue(ProtocolHeaders.IdempotencyKey, out var rawKey) ||
                    string.IsNullOrWhiteSpace(rawKey))
                {
                    await WriteProtocolErrorAsync(
                        context,
                        StatusCodes.Status400BadRequest,
                        ProtocolErrorCodes.IdempotencyKeyRequired,
                        $"Missing required {ProtocolHeaders.IdempotencyKey} header for this state-changing operation.");
                    return;
                }

                idempotencyKey = rawKey.ToString().Trim();
                if (idempotencyKey.Length > 256)
                {
                    await WriteProtocolErrorAsync(
                        context,
                        StatusCodes.Status400BadRequest,
                        ProtocolErrorCodes.BadRequest,
                        $"{ProtocolHeaders.IdempotencyKey} header exceeds maximum length of 256 characters.");
                    return;
                }
            }
        }

        // Parse header identity (for allowlist & authenticating notification)
        var parsedHeaderAgent = ParseAgentInfo(context.Request, protocol);

        // 5. Publish cancelable AgentAuthenticatingNotification
        var authenticatingNotification = new AgentAuthenticatingNotification(
            context.Request,
            protocol,
            parsedHeaderAgent?.AgentId);

        if (await notificationPublisher.PublishCancelableAsync(authenticatingNotification, context.RequestAborted))
        {
            logger.LogWarning(
                "Agent authentication cancelled by handler: {Reason}",
                authenticatingNotification.CancelReason);
            await WriteProtocolErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                ProtocolErrorCodes.AccessDenied,
                authenticatingNotification.CancelReason ?? "Authentication denied.");
            return;
        }

        // 6. Enforce allowlist BEFORE or alongside profile fetch when UCP-Agent is present
        // Prevents allowlist bypass on /.well-known/ucp when profile resolution fails.
        var allowedAgents = await GetEffectiveAllowedAgentsAsync(storeSettingsService, context.RequestAborted);
        if (parsedHeaderAgent != null && !IsAgentAllowed(parsedHeaderAgent, allowedAgents))
        {
            logger.LogWarning(
                "Agent {AgentId} ({ProfileUri}) is not in allowed agents list",
                parsedHeaderAgent.AgentId,
                parsedHeaderAgent.ProfileUri);
            await WriteProtocolErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                ProtocolErrorCodes.ProfileNotTrusted,
                "Agent is not authorized to access this store.");
            return;
        }

        // 7. Run protocol authenticator (fail closed on transactional routes!)
        AgentIdentity? verifiedAgent = null;
        var authenticator = authenticators.FirstOrDefault(a =>
            string.Equals(a.Alias, protocol, StringComparison.OrdinalIgnoreCase));

        if (authenticator == null)
        {
            if (isTransactionalUcp)
            {
                logger.LogError("No IAgentAuthenticator registered for protocol '{Protocol}'; failing closed.", protocol);
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    ProtocolErrorCodes.ServiceUnavailable,
                    "Protocol authentication service is unavailable.");
                return;
            }

            verifiedAgent = parsedHeaderAgent;
        }
        else if (isTransactionalUcp || context.Request.Headers.ContainsKey(ProtocolHeaders.UcpAgent))
        {
            var authResult = await authenticator.AuthenticateAsync(context.Request, context.RequestAborted);
            if (!authResult.IsAuthenticated)
            {
                if (isTransactionalUcp)
                {
                    logger.LogWarning(
                        "Agent authentication failed for {Path}: {Code} ({Status}) - {Reason}",
                        path,
                        authResult.ErrorCode,
                        authResult.StatusCode,
                        authResult.ErrorMessage);

                    await WriteProtocolErrorAsync(
                        context,
                        authResult.StatusCode,
                        authResult.ErrorCode ?? ProtocolErrorCodes.Unauthorized,
                        authResult.ErrorMessage ?? "Authentication failed.");
                    return;
                }

                // On discovery (/.well-known/ucp), if a client provided UCP-Agent with an invalid/untrusted profile
                // or malformed profile, propagate explicit 400/422/424 error rather than silently downgrading.
                if (authResult.StatusCode is StatusCodes.Status400BadRequest or StatusCodes.Status422UnprocessableEntity or StatusCodes.Status424FailedDependency)
                {
                    await WriteProtocolErrorAsync(
                        context,
                        authResult.StatusCode,
                        authResult.ErrorCode ?? ProtocolErrorCodes.ProfileUnreachable,
                        authResult.ErrorMessage ?? "Unable to validate UCP agent profile.");
                    return;
                }

                logger.LogDebug(
                    "Optional discovery authentication did not resolve agent identity for {Path}: {Reason}",
                    path,
                    authResult.ErrorMessage);
                verifiedAgent = null;
            }
            else
            {
                verifiedAgent = authResult.Identity;
            }
        }

        // 8. Validate verified platform profile ucp.version against business supported version (HTTP 422 per UCP v2026-08-25)
        if (verifiedAgent != null &&
            !string.IsNullOrWhiteSpace(verifiedAgent.ProtocolVersion) &&
            IsVersionUnsupported(verifiedAgent.ProtocolVersion, settings.Value.Ucp.Version))
        {
            logger.LogWarning(
                "Rejected platform profile {ProfileUri} declaring unsupported UCP version {RequestedVersion}. Supported: {SupportedVersion}",
                verifiedAgent.ProfileUri,
                verifiedAgent.ProtocolVersion,
                settings.Value.Ucp.Version);

            await WriteProtocolErrorAsync(
                context,
                StatusCodes.Status422UnprocessableEntity,
                ProtocolErrorCodes.VersionUnsupported,
                $"Platform profile version '{verifiedAgent.ProtocolVersion}' is not supported. Supported version: '{settings.Value.Ucp.Version}'.");
            return;
        }

        // Re-check allowlist on verified identity (canonicalized AgentId/ProfileUri)
        if (verifiedAgent != null && !IsAgentAllowed(verifiedAgent, allowedAgents))
        {
            logger.LogWarning(
                "Verified agent {AgentId} ({ProfileUri}) is not in allowed agents list",
                verifiedAgent.AgentId,
                verifiedAgent.ProfileUri);
            await WriteProtocolErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                ProtocolErrorCodes.ProfileNotTrusted,
                "Agent is not authorized to access this store.");
            return;
        }

        if (verifiedAgent != null)
        {
            context.Items["Merchello.AgentIdentity"] = verifiedAgent;
            await notificationPublisher.PublishAsync(
                new AgentAuthenticatedNotification(verifiedAgent),
                context.RequestAborted);
        }

        // 9. Durable Idempotency Enforcement & RFC 9421 Response Signing on transactional UCP routes
        if (isTransactionalUcp)
        {
            await ExecuteTransactionalWithIdempotencyAndSigningAsync(
                context,
                protocol,
                verifiedAgent,
                requiresIdempotency ? idempotencyKey : null,
                idempotencyStore,
                responseSigner);
            return;
        }

        await next(context);
    }

    private async Task ExecuteTransactionalWithIdempotencyAndSigningAsync(
        HttpContext context,
        string protocol,
        AgentIdentity? agent,
        string? idempotencyKey,
        IUcpIdempotencyStore? idempotencyStore,
        IUcpHttpMessageSigner? responseSigner)
    {
        string? acquiredKeyHash = null;

        if (!string.IsNullOrWhiteSpace(idempotencyKey) && agent != null)
        {
            if (idempotencyStore == null)
            {
                // Fail closed per UCP v2026-08-25 signatures.md Replay Protection
                logger.LogError("IUcpIdempotencyStore is unavailable for state-changing request {Method} {Path}; failing closed with 503.",
                    context.Request.Method, context.Request.Path);
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    ProtocolErrorCodes.ServiceUnavailable,
                    "Idempotency service is temporarily unavailable.");
                return;
            }

            var rawBodyBytes = await ReadRequestBodyForHashAsync(context.Request, context.RequestAborted);
            var bodySha256 = UcpIdempotencyStore.ComputeBodySha256(rawBodyBytes);
            var normalizedPath = NormalizePathForIdempotency(context.Request.Path.Value);

            IdempotencyAcquireResult acquireResult;
            try
            {
                var storeContext = context.RequestServices?.GetService<IStoreContext>();
                var storeId = storeContext?.GetStampStoreId();
                acquireResult = storeId.HasValue
                    ? await idempotencyStore.AcquireAsync(
                        protocol,
                        agent.AgentId,
                        context.Request.Method,
                        normalizedPath,
                        idempotencyKey,
                        bodySha256,
                        storeId,
                        context.RequestAborted)
                    : await idempotencyStore.AcquireAsync(
                        protocol,
                        agent.AgentId,
                        context.Request.Method,
                        normalizedPath,
                        idempotencyKey,
                        bodySha256,
                        context.RequestAborted);
            }
            catch (Exception ex)
            {
                // Fail closed with 503 on idempotency storage failure
                logger.LogError(ex, "Idempotency store failure on {Method} {Path}; failing closed with 503.",
                    context.Request.Method, normalizedPath);
                await WriteProtocolErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    ProtocolErrorCodes.ServiceUnavailable,
                    "Idempotency service is temporarily unavailable.");
                return;
            }

            switch (acquireResult.Outcome)
            {
                case IdempotencyAcquireOutcome.PayloadMismatch:
                    await WriteProtocolErrorAsync(
                        context,
                        StatusCodes.Status409Conflict,
                        ProtocolErrorCodes.IdempotencyConflict,
                        "Idempotency-Key was previously used with a different request payload.");
                    return;

                case IdempotencyAcquireOutcome.InProgress:
                    await WriteProtocolErrorAsync(
                        context,
                        StatusCodes.Status409Conflict,
                        ProtocolErrorCodes.IdempotencyInProgress,
                        "A request with this Idempotency-Key is currently in progress.");
                    return;

                case IdempotencyAcquireOutcome.ReplayCached:
                    var cachedBytes = Encoding.UTF8.GetBytes(acquireResult.CachedResponseBody ?? string.Empty);
                    var contentType = string.IsNullOrWhiteSpace(acquireResult.CachedContentType)
                        ? "application/json; charset=utf-8"
                        : acquireResult.CachedContentType;

                    context.Response.StatusCode = acquireResult.CachedStatusCode;
                    context.Response.ContentType = contentType;
                    await TryAttachResponseSignatureAsync(
                        context.Response,
                        acquireResult.CachedStatusCode,
                        contentType,
                        cachedBytes,
                        responseSigner,
                        context.RequestAborted);
                    await context.Response.Body.WriteAsync(cachedBytes, context.RequestAborted);
                    return;

                case IdempotencyAcquireOutcome.Acquired:
                    acquiredKeyHash = acquireResult.CompositeKeyHash;
                    break;
            }
        }

        // Capture response body in memory so we can persist for idempotency AND sign per RFC 9421
        var originalBodyStream = context.Response.Body;
        using var responseBuffer = new MemoryStream();
        context.Response.Body = responseBuffer;
        var nextCompletedNonServerError = false;

        try
        {
            using (ProtocolExecutionContext.BeginScope())
            {
                await next(context);
            }

            var responseBytes = responseBuffer.ToArray();
            var statusCode = context.Response.StatusCode;
            var contentType = context.Response.ContentType;

            if (acquiredKeyHash != null && idempotencyStore != null)
            {
                if (statusCode >= 500)
                {
                    await SafeReleaseIdempotencyLockAsync(idempotencyStore, acquiredKeyHash);
                }
                else
                {
                    // Downstream handler already produced a committed non-5xx response:
                    // never cancel idempotency completion on client disconnect (RequestAborted),
                    // and never delete the lock if writing the response stream later throws.
                    nextCompletedNonServerError = true;
                    var bodyString = Encoding.UTF8.GetString(responseBytes);
                    await idempotencyStore.CompleteAsync(
                        acquiredKeyHash,
                        statusCode,
                        contentType,
                        bodyString,
                        CancellationToken.None);
                }
            }

            await TryAttachResponseSignatureAsync(
                context.Response,
                statusCode,
                contentType,
                responseBytes,
                responseSigner,
                context.RequestAborted);

            context.Response.Body = originalBodyStream;
            if (responseBytes.Length > 0)
            {
                context.Response.ContentLength = responseBytes.Length;
                await originalBodyStream.WriteAsync(responseBytes, context.RequestAborted);
            }
        }
        catch
        {
            context.Response.Body = originalBodyStream;
            if (!nextCompletedNonServerError && acquiredKeyHash != null && idempotencyStore != null)
            {
                await SafeReleaseIdempotencyLockAsync(idempotencyStore, acquiredKeyHash);
            }
            throw;
        }
    }

    private async Task TryAttachResponseSignatureAsync(
        HttpResponse response,
        int statusCode,
        string? contentType,
        byte[] responseBytes,
        IUcpHttpMessageSigner? responseSigner,
        CancellationToken ct)
    {
        if (responseSigner == null)
        {
            return;
        }

        try
        {
            var signed = await responseSigner.SignResponseAsync(statusCode, contentType, responseBytes, keyId: null, ct);
            if (!string.IsNullOrWhiteSpace(signed.ContentDigest))
            {
                response.Headers[ProtocolHeaders.ContentDigest] = signed.ContentDigest;
            }

            response.Headers[ProtocolHeaders.SignatureInput] = signed.SignatureInput;
            response.Headers[ProtocolHeaders.Signature] = signed.Signature;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to attach RFC 9421 response signature on HTTP {StatusCode} UCP response.", statusCode);
        }
    }

    private async Task SafeReleaseIdempotencyLockAsync(IUcpIdempotencyStore store, string compositeKeyHash)
    {
        try
        {
            await store.ReleaseInProgressAsync(compositeKeyHash, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release in-progress idempotency marker {CompositeKeyHash}", compositeKeyHash);
        }
    }

    private static async Task<byte[]> ReadRequestBodyForHashAsync(HttpRequest request, CancellationToken ct)
    {
        request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxIdempotencyBodyBytes);
        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        using var ms = new MemoryStream();
        await request.Body.CopyToAsync(ms, ct);

        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        return ms.ToArray();
    }

    private static readonly PathString[] McpWellKnownExcludedPrefixes =
    [
        new("/.well-known/oauth-protected-resource/merchello"),
        new("/.well-known/oauth-authorization-server/merchello")
    ];

    private static bool IsValidRequestIdHeader(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsProtocolPath(PathString path)
    {
        if (McpWellKnownExcludedPrefixes.Any(excluded => path.StartsWithSegments(excluded, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return ProtocolPathPrefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTransactionalUcpPath(PathString path)
        => TransactionalUcpPrefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool RequiresIdempotencyKey(string method, PathString path)
    {
        var normalized = NormalizePathForIdempotency(path.Value);

        if (HttpMethods.IsPut(method))
        {
            return normalized.StartsWith("/api/v1/checkout-sessions/", StringComparison.OrdinalIgnoreCase) ||
                   normalized.StartsWith("/api/v1/carts/", StringComparison.OrdinalIgnoreCase);
        }

        if (HttpMethods.IsPost(method))
        {
            if (string.Equals(normalized, "/api/v1/checkout-sessions", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "/api/v1/carts", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (normalized.StartsWith("/api/v1/checkout-sessions/", StringComparison.OrdinalIgnoreCase) &&
                (normalized.EndsWith("/complete", StringComparison.OrdinalIgnoreCase) ||
                 normalized.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (normalized.StartsWith("/api/v1/carts/", StringComparison.OrdinalIgnoreCase) &&
                normalized.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePathForIdempotency(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var trimmed = path.Trim().TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private static string DetectProtocol(HttpRequest request)
    {
        if (request.Headers.ContainsKey(ProtocolHeaders.UcpAgent))
        {
            return ProtocolAliases.Ucp;
        }

        if (request.Path.StartsWithSegments(ProtocolWellKnownPaths.Ucp, StringComparison.OrdinalIgnoreCase) ||
            request.Path.StartsWithSegments(ProtocolWellKnownPaths.OAuthServer, StringComparison.OrdinalIgnoreCase) ||
            request.Path.StartsWithSegments(ProtocolWellKnownPaths.OAuthProtectedResource, StringComparison.OrdinalIgnoreCase) ||
            IsTransactionalUcpPath(request.Path))
        {
            return ProtocolAliases.Ucp;
        }

        return ProtocolAliases.Ucp;
    }

    private static AgentIdentity? ParseAgentInfo(HttpRequest request, string protocol)
    {
        if (string.Equals(protocol, ProtocolAliases.Ucp, StringComparison.OrdinalIgnoreCase) &&
            request.Headers.TryGetValue(ProtocolHeaders.UcpAgent, out var agentHeader))
        {
            var agentInfo = UcpAgentHeaderParser.ParseAgentInfo(agentHeader.ToString());
            if (agentInfo?.ProfileUri != null)
            {
                return new AgentIdentity
                {
                    AgentId = agentInfo.ProfileUri,
                    ProfileUri = agentInfo.ProfileUri,
                    Protocol = ProtocolAliases.Ucp,
                    ProtocolVersion = agentInfo.Version,
                    Capabilities = []
                };
            }
        }

        return null;
    }

    private static bool IsVersionUnsupported(string requestedVersion, string supportedVersion)
    {
        var req = requestedVersion.Trim();
        var sup = supportedVersion.Trim();

        // UCP v2026-08-25 requires exact YYYY-MM-DD match against supported version
        if (!DateOnly.TryParseExact(req, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return true;
        }

        return !string.Equals(req, sup, StringComparison.Ordinal);
    }

    private static bool TryParseTlsVersion(string? configured, out Version version)
    {
        version = new Version(1, 3);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return false;
        }

        return Version.TryParse(configured.Trim(), out version!);
    }

    private static Version? ToComparableTlsVersion(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls13 => new Version(1, 3),
        SslProtocols.Tls12 => new Version(1, 2),
#pragma warning disable SYSLIB0039
        SslProtocols.Tls11 => new Version(1, 1),
        SslProtocols.Tls => new Version(1, 0),
#pragma warning restore SYSLIB0039
        _ => null
    };

    private async Task<List<string>> GetEffectiveAllowedAgentsAsync(
        IMerchelloStoreSettingsService? storeSettingsService,
        CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            try
            {
#pragma warning disable MERCH048 // Nobody gets in when the list of allowed agents cannot be read.
                var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
#pragma warning restore MERCH048
                if (runtimeSettings.Ucp.AllowedAgents != null)
                {
                    return runtimeSettings.Ucp.AllowedAgents;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fail closed on transient DB/settings load failures instead of falling back to wildcard appsettings defaults.
                logger.LogError(ex, "Failed to resolve DB UCP AllowedAgents; failing closed (deny all agents).");
                return [];
            }
        }

        return settings.Value.Ucp.AllowedAgents ?? [];
    }

    private static bool IsAgentAllowed(AgentIdentity agent, List<string> allowedAgents)
    {
        if (allowedAgents == null || allowedAgents.Count == 0)
        {
            return false;
        }

        if (allowedAgents.Contains("*"))
        {
            return true;
        }

        return allowedAgents.Any(pattern =>
            string.Equals(pattern, agent.AgentId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(agent.ProfileUri) &&
             MatchesProfileUriAllowlistEntry(pattern, agent.ProfileUri)));
    }

    private static bool MatchesProfileUriAllowlistEntry(string allowlistEntry, string profileUri)
    {
        if (string.IsNullOrWhiteSpace(allowlistEntry) || string.IsNullOrWhiteSpace(profileUri))
        {
            return false;
        }

        if (string.Equals(allowlistEntry, profileUri, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(allowlistEntry.Trim(), UriKind.Absolute, out var allowedUri) ||
            !Uri.TryCreate(profileUri.Trim(), UriKind.Absolute, out var candidateUri))
        {
            return false;
        }

        if (!string.Equals(allowedUri.Scheme, candidateUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(allowedUri.Host, candidateUri.Host, StringComparison.OrdinalIgnoreCase) ||
            allowedUri.Port != candidateUri.Port)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(allowedUri.Query) &&
            !string.Equals(allowedUri.Query, candidateUri.Query, StringComparison.Ordinal))
        {
            return false;
        }

        var allowedPath = NormalizePath(allowedUri.AbsolutePath);
        var candidatePath = NormalizePath(candidateUri.AbsolutePath);

        if (allowedPath == "/")
        {
            return true;
        }

        if (string.Equals(candidatePath, allowedPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return candidatePath.StartsWith(allowedPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return "/";
        }

        return path.TrimEnd('/');
    }

    private static async Task WriteProtocolErrorAsync(
        HttpContext context,
        int statusCode,
        string code,
        string content,
        string? continueUrl = null)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = new
        {
            code,
            content,
            continue_url = continueUrl
        };

        await context.Response.WriteAsync(
            JsonSerializer.Serialize(payload, ErrorJsonOptions),
            context.RequestAborted);
    }

    /// <summary>
    /// Gets the authenticated agent identity from HttpContext.
    /// </summary>
    public static AgentIdentity? GetAgentIdentity(HttpContext context)
    {
        return context.Items.TryGetValue("Merchello.AgentIdentity", out var identity)
            ? identity as AgentIdentity
            : null;
    }
}
