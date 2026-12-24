using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpOAuthService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    McpOAuthClientFactory clientFactory,
    McpOAuthAuthorizeRequestFactory authorizeRequestFactory,
    McpOAuthAuthorizationCodeFactory authCodeFactory,
    McpOAuthGrantFactory grantFactory,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IUserService userService,
    IRateLimiter rateLimiter,
    IMcpAuditService auditService,
    IOptionsMonitor<McpOptions> mcpOptions,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMcpIpHasher? ipHasher = null) : IMcpOAuthService
{
    private const int MaxClientNameLength = 200;
    private const int MaxRedirectUrisPerClient = 10;
    private const int DcrMaxRegistrationsPerHourPerIp = 20;

    private readonly IMcpIpHasher _ipHasher = ipHasher ?? new McpIpHasher();

    public async Task<bool> IsMcpEnabledAsync(CancellationToken ct = default)
    {
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            return false;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtimeSettings.Mcp.Enabled;
    }

    public async Task<CrudResult<McpOAuthClientRegistrationResponseDto>> RegisterClientAsync(
        RegisterMcpOAuthClientParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpOAuthClientRegistrationResponseDto>();
        if (!await IsMcpEnabledAsync(ct))
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (parameters == null)
        {
            result.AddErrorMessage("Client registration payload is required.");
            return result;
        }

        var ipHash = _ipHasher.Hash(parameters.ClientIpAddress);
        var rateKey = $"mcp-dcr:{ipHash ?? "unknown"}";
        var rateResult = rateLimiter.TryAcquire(rateKey, DcrMaxRegistrationsPerHourPerIp, TimeSpan.FromHours(1));
        if (!rateResult.IsAllowed)
        {
            result.AddErrorMessage("rate_limit_exceeded: Too many client registration requests. Try again later.");
            return result;
        }

        var clientName = parameters.ClientName?.Trim();
        if (string.IsNullOrWhiteSpace(clientName) || clientName.Length > MaxClientNameLength)
        {
            result.AddErrorMessage($"client_name is required and must be {MaxClientNameLength} characters or fewer.");
            return result;
        }

        var redirectUris = parameters.RedirectUris?
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

        if (redirectUris.Count == 0 || redirectUris.Count > MaxRedirectUrisPerClient)
        {
            result.AddErrorMessage($"Between 1 and {MaxRedirectUrisPerClient} valid redirect_uris must be provided.");
            return result;
        }

        foreach (var uri in redirectUris)
        {
            if (!McpCryptoHelper.IsValidRedirectUri(uri, out var errorReason))
            {
                result.AddErrorMessage($"Invalid redirect_uri '{uri}': {errorReason}");
                return result;
            }
        }

        var authMethod = string.IsNullOrWhiteSpace(parameters.TokenEndpointAuthMethod)
            ? "none"
            : parameters.TokenEndpointAuthMethod.Trim().ToLowerInvariant();
        if (authMethod is not ("none" or "client_secret_post"))
        {
            result.AddErrorMessage("Unsupported token_endpoint_auth_method. Supported values: 'none', 'client_secret_post'.");
            return result;
        }

        var clientId = McpCryptoHelper.GenerateToken(McpCryptoHelper.ClientIdPrefix, 24);
        string? rawSecret = null;
        string? secretHash = null;
        if (authMethod == "client_secret_post")
        {
            rawSecret = McpCryptoHelper.GenerateToken(McpCryptoHelper.ClientSecretPrefix, 32);
            secretHash = McpCryptoHelper.ComputeSha256Hex(rawSecret);
        }

        var client = clientFactory.Create(new CreateMcpOAuthClientParameters
        {
            ClientId = clientId,
            ClientSecretHash = secretHash,
            ClientName = clientName,
            RedirectUrisJson = JsonSerializer.Serialize(redirectUris),
            TokenEndpointAuthMethod = authMethod,
            RegisteredIpHash = ipHash
        });

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.McpOAuthClients.Add(client);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthClient,
            EntityId = client.Id,
            EntityReference = client.ClientId,
            Action = AuditAction.Created,
            ActionDescription = "mcp.oauth.client_registered",
            IpHash = ipHash,
            ExtendedData = new Dictionary<string, object>
            {
                ["clientName"] = client.ClientName,
                ["authMethod"] = client.TokenEndpointAuthMethod,
                ["redirectUriCount"] = redirectUris.Count
            }
        }, ct);

        result.ResultObject = new McpOAuthClientRegistrationResponseDto
        {
            ClientId = client.ClientId,
            ClientSecret = rawSecret,
            ClientIdIssuedAt = new DateTimeOffset(client.DateCreatedUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
            ClientSecretExpiresAt = rawSecret != null ? 0 : null,
            ClientName = client.ClientName,
            RedirectUris = redirectUris,
            TokenEndpointAuthMethod = client.TokenEndpointAuthMethod
        };
        return result;
    }

    public async Task<CrudResult<McpOAuthAuthorizeRequest>> CreateAuthorizeRequestAsync(
        ValidateMcpOAuthAuthorizeParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpOAuthAuthorizeRequest>();
        if (!await IsMcpEnabledAsync(ct))
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (parameters == null)
        {
            result.AddErrorMessage("Authorization request parameters are required.");
            return result;
        }

        if (!string.Equals(parameters.ResponseType?.Trim(), "code", StringComparison.Ordinal))
        {
            result.AddErrorMessage("Unsupported response_type. Only 'code' is supported.");
            return result;
        }

        if (!string.Equals(parameters.CodeChallengeMethod?.Trim(), "S256", StringComparison.Ordinal))
        {
            result.AddErrorMessage("PKCE code_challenge_method must be 'S256'.");
            return result;
        }

        if (!McpCryptoHelper.IsValidPkceChallenge(parameters.CodeChallenge?.Trim()))
        {
            result.AddErrorMessage("A valid PKCE S256 code_challenge is required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.ClientId) || string.IsNullOrWhiteSpace(parameters.RedirectUri))
        {
            result.AddErrorMessage("client_id and redirect_uri are required.");
            return result;
        }

        var normalizedClientId = parameters.ClientId.Trim();
        var normalizedRedirectUri = parameters.RedirectUri.Trim();

        if (!McpCryptoHelper.IsValidRedirectUri(normalizedRedirectUri, out var uriError))
        {
            result.AddErrorMessage($"Invalid redirect_uri: {uriError}");
            return result;
        }

        McpOAuthClient? client;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            client = await scope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthClients
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ClientId == normalizedClientId, ct));
            scope.Complete();
        }

        if (client == null)
        {
            result.AddErrorMessage("Unknown client_id.");
            return result;
        }

        var registeredUris = DeserializeStringList(client.RedirectUrisJson);
        if (!registeredUris.Contains(normalizedRedirectUri, StringComparer.Ordinal))
        {
            result.AddErrorMessage("redirect_uri is not registered for this client.");
            return result;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var allowedStoreScopes = runtimeSettings.Mcp.AllowedScopes is { Count: > 0 }
            ? new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase)
            : null;

        List<string> requestedScopes;
        if (string.IsNullOrWhiteSpace(parameters.Scope))
        {
            requestedScopes = McpScopes.ReadOnlyNames
                .Where(s => allowedStoreScopes == null || allowedStoreScopes.Contains(s))
                .ToList();
        }
        else
        {
            var (valid, invalid) = McpScopes.ParseAndValidate([parameters.Scope]);
            if (invalid.Count > 0)
            {
                result.AddErrorMessage($"Unknown requested scope(s): {string.Join(", ", invalid)}.");
                return result;
            }

            requestedScopes = valid.ToList();
            if (allowedStoreScopes != null)
            {
                var disallowed = requestedScopes.Where(s => !allowedStoreScopes.Contains(s)).ToList();
                if (disallowed.Count > 0)
                {
                    result.AddErrorMessage($"Requested scope(s) are disabled on this store: {string.Join(", ", disallowed)}.");
                    return result;
                }
            }
        }

        if (!requestedScopes.Contains(McpScopes.McpRead, StringComparer.OrdinalIgnoreCase))
        {
            requestedScopes.Insert(0, McpScopes.McpRead);
        }

        var trimmedState = string.IsNullOrWhiteSpace(parameters.State) ? null : parameters.State.Trim();
        if (trimmedState != null && trimmedState.Length > 1024)
        {
            result.AddErrorMessage("state parameter exceeds the maximum length of 1024 characters.");
            return result;
        }

        var ttlMinutes = Math.Max(1, mcpOptions.CurrentValue.AuthorizeRequestTtlMinutes);
        var initiatingStoreId = storeContext?.GetStampStoreId();
        var entity = authorizeRequestFactory.Create(new CreateMcpOAuthAuthorizeRequestParameters
        {
            ClientId = client.ClientId,
            ClientName = client.ClientName,
            RedirectUri = normalizedRedirectUri,
            CodeChallenge = parameters.CodeChallenge!.Trim(),
            CodeChallengeMethod = "S256",
            State = trimmedState,
            RequestedScopesJson = SerializeAuthCodeScopesPayload(requestedScopes, initiatingStoreId),
            IncludeWriteProposals = requestedScopes.Any(McpScopes.IsWriteScope),
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(ttlMinutes)
        });

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.McpOAuthAuthorizeRequests.Add(entity);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        result.ResultObject = entity;
        return result;
    }

    public async Task<CrudResult<McpOAuthConsentRequestDto>> GetAuthorizeRequestForConsentAsync(
        Guid requestId,
        IUser currentUser,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpOAuthConsentRequestDto>();
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            result.AddErrorMessage("An active Backoffice user is required.");
            return result;
        }

        McpOAuthAuthorizeRequest? req;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            req = await scope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthAuthorizeRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId, ct));
            scope.Complete();
        }

        if (req == null)
        {
            result.AddErrorMessage("Authorization request not found.");
            return result;
        }

        if (req.ConsumedAtUtc != null)
        {
            result.AddErrorMessage("Authorization request has already been used.");
            return result;
        }

        if (req.ExpiresAtUtc <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Authorization request has expired. Please start the connection again.");
            return result;
        }

        var (requestedScopes, requestedStoreId) = ParseAuthCodeScopesPayload(req.RequestedScopesJson);
        var effectiveStoreId = requestedStoreId ?? storeContext?.GetStampStoreId();
        var requestStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(effectiveStoreId, multiStoreService, ct);
        using var requestStoreScope = storeContext.BeginResolvedStoreScope(requestStoreScopeTarget);

        if (!await IsMcpEnabledAsync(ct))
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        var hasSection = permissionEvaluator.HasSectionAccess(currentUser);
        if (!hasSection)
        {
            result.AddErrorMessage("You do not have access to the Merchello section.");
            return result;
        }

        if (multiStoreService != null)
        {
            var (targetStore, storeError) = await ValidateOAuthStoreAsync(effectiveStoreId, currentUser, ct);
            if (storeError != null)
            {
                result.AddErrorMessage(storeError);
                return result;
            }
            _ = targetStore;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var livePermissions = permissionEvaluator.GetEffectivePermissions(currentUser);
        var allowedStoreScopes = runtimeSettings.Mcp.AllowedScopes is { Count: > 0 }
            ? new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase)
            : null;

        var scopeItems = new List<McpConsentScopeItemDto>();
        foreach (var scopeName in requestedScopes)
        {
            var def = McpScopes.GetDefinition(scopeName);
            if (def == null)
            {
                continue;
            }

            string? ineligibleReason = null;
            var canGrant = true;

            if (allowedStoreScopes != null && !allowedStoreScopes.Contains(def.Name))
            {
                canGrant = false;
                ineligibleReason = "This scope is disabled in store MCP settings.";
            }
            else if (def.IsWriteScope && !runtimeSettings.Mcp.AllowWriteProposals)
            {
                canGrant = false;
                ineligibleReason = "AI write proposals are currently disabled in store MCP settings.";
            }
            else if (!McpScopes.CanUserHoldScope(def.Name, hasSection, livePermissions))
            {
                canGrant = false;
                ineligibleReason = "Your Umbraco user group does not grant the required Merchello permission(s).";
            }

            scopeItems.Add(new McpConsentScopeItemDto
            {
                Name = def.Name,
                Description = def.Description,
                IsWriteScope = def.IsWriteScope,
                UserCanGrant = canGrant,
                IneligibleReason = ineligibleReason
            });
        }

        var redirectOrigin = Uri.TryCreate(req.RedirectUri, UriKind.Absolute, out var parsedUri)
            ? parsedUri.GetLeftPart(UriPartial.Authority)
            : req.RedirectUri;

        result.ResultObject = new McpOAuthConsentRequestDto
        {
            RequestId = req.Id,
            ClientId = req.ClientId,
            ClientName = req.ClientName,
            RedirectUri = req.RedirectUri,
            RedirectOrigin = redirectOrigin,
            ExpiresAtUtc = req.ExpiresAtUtc,
            AllowWriteProposalsEnabled = runtimeSettings.Mcp.AllowWriteProposals,
            IncludeWriteProposalsRequested = req.IncludeWriteProposals,
            Scopes = scopeItems
        };
        return result;
    }

    public async Task<CrudResult<McpOAuthConsentDecisionResultDto>> ApproveAuthorizeRequestAsync(
        Guid requestId,
        IReadOnlyList<string> approvedScopes,
        IUser currentUser,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpOAuthConsentDecisionResultDto>();
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            result.AddErrorMessage("An active, approved Backoffice user is required.");
            return result;
        }

        var hasSection = permissionEvaluator.HasSectionAccess(currentUser);
        if (!hasSection)
        {
            result.AddErrorMessage("You do not have access to the Merchello section.");
            return result;
        }

        var (validScopes, invalidScopes) = McpScopes.ParseAndValidate(approvedScopes);
        if (invalidScopes.Count > 0)
        {
            result.AddErrorMessage($"Unknown MCP scope(s): {string.Join(", ", invalidScopes)}.");
            return result;
        }

        if (validScopes.Count == 0)
        {
            result.AddErrorMessage("At least one scope must be approved.");
            return result;
        }

        // Load the authorize request first so we bind to its initiating StoreId rather than whatever store
        // the Backoffice SPA currently has selected in X-Merchello-Store.
        McpOAuthAuthorizeRequest? preloadedReq;
        using (var preloadScope = efCoreScopeProvider.CreateScope())
        {
            preloadedReq = await preloadScope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthAuthorizeRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId, ct));
            preloadScope.Complete();
        }

        if (preloadedReq == null || preloadedReq.ConsumedAtUtc != null || preloadedReq.ExpiresAtUtc <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Authorization request not found, expired, or already used.");
            return result;
        }

        var (_, requestedStoreId) = ParseAuthCodeScopesPayload(preloadedReq.RequestedScopesJson);
        var stampedStoreId = requestedStoreId ?? storeContext?.GetStampStoreId();
        var requestStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(stampedStoreId, multiStoreService, ct);
        using var requestStoreScope = storeContext.BeginResolvedStoreScope(requestStoreScopeTarget);

        if (!await IsMcpEnabledAsync(ct))
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var allowedStoreScopes = runtimeSettings.Mcp.AllowedScopes is { Count: > 0 }
            ? new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase)
            : null;
        var livePermissions = permissionEvaluator.GetEffectivePermissions(currentUser);

        foreach (var scopeName in validScopes)
        {
            if (allowedStoreScopes != null && !allowedStoreScopes.Contains(scopeName))
            {
                result.AddErrorMessage($"Scope '{scopeName}' is disabled by store MCP settings.");
                return result;
            }

            if (McpScopes.IsWriteScope(scopeName) && !runtimeSettings.Mcp.AllowWriteProposals)
            {
                result.AddErrorMessage($"Write scope '{scopeName}' cannot be granted while AI write proposals are disabled.");
                return result;
            }

            if (!McpScopes.CanUserHoldScope(scopeName, hasSection, livePermissions))
            {
                result.AddErrorMessage(
                    $"Cannot approve scope '{scopeName}' because your Umbraco user lacks the required permission(s).");
                return result;
            }
        }

        var finalScopes = validScopes.ToList();
        if (!finalScopes.Contains(McpScopes.McpRead, StringComparer.OrdinalIgnoreCase))
        {
            finalScopes.Insert(0, McpScopes.McpRead);
        }

        if (multiStoreService != null)
        {
            var (_, storeError) = await ValidateOAuthStoreAsync(stampedStoreId, currentUser, ct);
            if (storeError != null)
            {
                result.AddErrorMessage(storeError);
                return result;
            }
        }

        var now = DateTime.UtcNow;
        var rawCode = McpCryptoHelper.GenerateToken(McpCryptoHelper.AuthCodePrefix);
        var codeHash = McpCryptoHelper.ComputeSha256Hex(rawCode);
        var codeTtlSeconds = Math.Max(15, mcpOptions.CurrentValue.AuthCodeTtlSeconds);
        var userName = !string.IsNullOrWhiteSpace(currentUser.Username)
            ? currentUser.Username
            : (currentUser.Name ?? currentUser.Key.ToString("N"));

        McpOAuthAuthorizeRequest? req;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            req = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var updated = await db.McpOAuthAuthorizeRequests
                    .Where(r => r.Id == requestId && r.ConsumedAtUtc == null && r.ExpiresAtUtc > now)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConsumedAtUtc, now), ct);

                if (updated != 1)
                {
                    return null;
                }

                var loaded = await db.McpOAuthAuthorizeRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId, ct);

                if (loaded == null)
                {
                    return null;
                }

                var authCode = authCodeFactory.Create(new CreateMcpOAuthAuthorizationCodeParameters
                {
                    CodeHash = codeHash,
                    ClientId = loaded.ClientId,
                    UserKey = currentUser.Key,
                    UserName = userName,
                    RedirectUri = loaded.RedirectUri,
                    CodeChallenge = loaded.CodeChallenge,
                    CodeChallengeMethod = loaded.CodeChallengeMethod,
                    ScopesJson = SerializeAuthCodeScopesPayload(finalScopes, stampedStoreId),
                    ExpiresAtUtc = now.AddSeconds(codeTtlSeconds)
                });

                db.McpOAuthAuthorizationCodes.Add(authCode);
                await db.SaveChangesAsync(ct);
                return loaded;
            });
            scope.Complete();
        }

        if (req == null)
        {
            result.AddErrorMessage("Authorization request not found, expired, or already used.");
            return result;
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthGrant,
            EntityId = req.Id,
            EntityReference = req.ClientId,
            Action = AuditAction.AccessGranted,
            ActionDescription = "mcp.oauth.consent_approved",
            UserId = currentUser.Key,
            UserName = userName,
            ExtendedData = new Dictionary<string, object>
            {
                ["clientName"] = req.ClientName,
                ["scopes"] = string.Join(' ', finalScopes)
            }
        }, ct);

        var callbackUrl = McpUrlHelper.AppendQueryParameters(
            req.RedirectUri,
            [
                new KeyValuePair<string, string?>("code", rawCode),
                new KeyValuePair<string, string?>("state", req.State)
            ]);

        result.ResultObject = new McpOAuthConsentDecisionResultDto
        {
            RedirectUrl = callbackUrl,
            Approved = true
        };
        return result;
    }

    public async Task<CrudResult<McpOAuthConsentDecisionResultDto>> DenyAuthorizeRequestAsync(
        Guid requestId,
        IUser currentUser,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpOAuthConsentDecisionResultDto>();
        if (!mcpOptions.CurrentValue.AllowEnable)
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            result.AddErrorMessage("An active, approved Backoffice user is required.");
            return result;
        }

        if (!permissionEvaluator.HasSectionAccess(currentUser))
        {
            result.AddErrorMessage("You do not have access to the Merchello section.");
            return result;
        }

        McpOAuthAuthorizeRequest? preloadedReq;
        using (var preloadScope = efCoreScopeProvider.CreateScope())
        {
            preloadedReq = await preloadScope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthAuthorizeRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId, ct));
            preloadScope.Complete();
        }

        if (preloadedReq == null || preloadedReq.ConsumedAtUtc != null || preloadedReq.ExpiresAtUtc <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Authorization request not found, expired, or already used.");
            return result;
        }

        var (_, requestedStoreId) = ParseAuthCodeScopesPayload(preloadedReq.RequestedScopesJson);
        var effectiveStoreId = requestedStoreId ?? storeContext?.GetStampStoreId();
        var requestStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(effectiveStoreId, multiStoreService, ct);
        using var requestStoreScope = storeContext.BeginResolvedStoreScope(requestStoreScopeTarget);

        if (!await IsMcpEnabledAsync(ct))
        {
            result.AddErrorMessage("MCP server is disabled.");
            return result;
        }

        if (multiStoreService != null)
        {
            var (_, storeError) = await ValidateOAuthStoreAsync(effectiveStoreId, currentUser, ct);
            if (storeError != null)
            {
                result.AddErrorMessage(storeError);
                return result;
            }
        }

        var now = DateTime.UtcNow;
        McpOAuthAuthorizeRequest? req;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            req = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var updated = await db.McpOAuthAuthorizeRequests
                    .Where(r => r.Id == requestId && r.ConsumedAtUtc == null && r.ExpiresAtUtc > now)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConsumedAtUtc, now), ct);

                if (updated != 1)
                {
                    return null;
                }

                return await db.McpOAuthAuthorizeRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId, ct);
            });
            scope.Complete();
        }

        if (req == null)
        {
            result.AddErrorMessage("Authorization request not found, expired, or already used.");
            return result;
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthGrant,
            EntityId = req.Id,
            EntityReference = req.ClientId,
            Action = AuditAction.AccessRevoked,
            ActionDescription = "mcp.oauth.consent_denied",
            UserId = currentUser?.Key,
            UserName = currentUser?.Username ?? currentUser?.Name
        }, ct);

        var callbackUrl = McpUrlHelper.AppendQueryParameters(
            req.RedirectUri,
            [
                new KeyValuePair<string, string?>("error", "access_denied"),
                new KeyValuePair<string, string?>("error_description", "The user denied the authorization request."),
                new KeyValuePair<string, string?>("state", req.State)
            ]);

        result.ResultObject = new McpOAuthConsentDecisionResultDto
        {
            RedirectUrl = callbackUrl,
            Approved = false
        };
        return result;
    }

    public async Task<McpOAuthTokenResult> ExchangeTokenAsync(
        McpOAuthTokenRequest request,
        CancellationToken ct = default)
    {
        if (!await IsMcpEnabledAsync(ct))
        {
            return McpOAuthTokenResult.Fail("mcp_disabled", "MCP server is disabled.", 404);
        }

        if (request == null || string.IsNullOrWhiteSpace(request.GrantType))
        {
            return McpOAuthTokenResult.Fail("invalid_request", "grant_type is required.");
        }

        return request.GrantType.Trim() switch
        {
            "authorization_code" => await ExchangeAuthorizationCodeAsync(request, ct),
            "refresh_token" => await ExchangeRefreshTokenAsync(request, ct),
            _ => McpOAuthTokenResult.Fail("unsupported_grant_type", "Supported grant types are 'authorization_code' and 'refresh_token'.")
        };
    }

    public async Task<bool> RevokeTokenAsync(
        string token,
        string? clientId,
        CancellationToken ct = default)
    {
        if (!await IsMcpEnabledAsync(ct))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return true;
        }

        var tokenHash = McpCryptoHelper.ComputeSha256Hex(token.Trim());
        var now = DateTime.UtcNow;

        // Phase 1: Read-only lookup so unknown/invalid/already-revoked tokens take zero SQLite write locks
        McpOAuthGrant? matchedGrant;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            matchedGrant = await readScope.ExecuteWithContextAsync(async db =>
            {
                var direct = await db.McpOAuthGrants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        g => g.AccessTokenHash == tokenHash ||
                             g.RefreshTokenHash == tokenHash ||
                             g.PreviousRefreshTokenHash == tokenHash,
                        ct);
                if (direct != null)
                {
                    return direct;
                }

                var historicalCandidates = await db.McpOAuthGrants
                    .AsNoTracking()
                    .Where(g => g.RotatedRefreshTokenHashesJson != null &&
                                g.RotatedRefreshTokenHashesJson.Contains(tokenHash))
                    .ToListAsync(ct);

                return historicalCandidates.FirstOrDefault(g => MatchesRotatedRefreshTokenHash(g, tokenHash));
            });
            readScope.Complete();
        }

        if (matchedGrant == null)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(clientId) &&
            !string.Equals(matchedGrant.ClientId, clientId.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        if (matchedGrant.RevokedAtUtc == null)
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync(async db =>
                await db.McpOAuthGrants
                    .Where(g => g.Id == matchedGrant.Id && g.RevokedAtUtc == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(g => g.RevokedAtUtc, now)
                        .SetProperty(g => g.RevokedReason, "client_revoked")
                        .SetProperty(g => g.DateUpdatedUtc, now), ct));
            writeScope.Complete();
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthGrant,
            EntityId = matchedGrant.Id,
            EntityReference = matchedGrant.ClientId,
            Action = AuditAction.AccessRevoked,
            ActionDescription = "mcp.oauth.token_revoked"
        }, ct);

        return true;
    }

    public async Task<McpOAuthGrantListDto> ListConnectedGrantsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        List<McpOAuthGrant> entities;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            entities = await scope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthGrants
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .OrderByDescending(g => g.DateCreatedUtc)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var items = entities.Select(g => new McpOAuthGrantDto
        {
            Id = g.Id,
            ClientId = g.ClientId,
            ClientName = g.ClientName,
            UserKey = g.UserKey,
            UserName = g.UserName,
            Scopes = DeserializeStringList(g.ScopesJson),
            AccessTokenPrefix = g.AccessTokenPrefix,
            AccessTokenExpiresAtUtc = g.AccessTokenExpiresAtUtc,
            RefreshTokenExpiresAtUtc = g.RefreshTokenExpiresAtUtc,
            RateLimitPerMinute = g.RateLimitPerMinute,
            LastUsedAtUtc = g.LastUsedAtUtc,
            RevokedAtUtc = g.RevokedAtUtc,
            RevokedReason = g.RevokedReason,
            IsActive = g.RevokedAtUtc == null && g.RefreshTokenExpiresAtUtc > now,
            DateCreatedUtc = g.DateCreatedUtc
        }).ToList();

        return new McpOAuthGrantListDto
        {
            Items = items,
            TotalCount = items.Count
        };
    }

    public async Task<CrudResult<bool>> RevokeGrantAsync(
        Guid grantId,
        Guid actorUserKey,
        string actorUserName,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var now = DateTime.UtcNow;
        string? revokedClientId = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var found = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var grant = await db.McpOAuthGrants
                    .ApplyStoreScope(storeContext, g => g.StoreId)
                    .FirstOrDefaultAsync(g => g.Id == grantId, ct);
                if (grant == null)
                {
                    return false;
                }

                revokedClientId = grant.ClientId;
                if (grant.RevokedAtUtc == null)
                {
                    grant.RevokedAtUtc = now;
                    grant.RevokedByUserKey = actorUserKey;
                    grant.RevokedReason = "backoffice_revoked";
                    grant.DateUpdatedUtc = now;
                    await db.SaveChangesAsync(ct);
                }

                return true;
            });
            scope.Complete();

            if (!found)
            {
                result.AddErrorMessage("OAuth grant not found.");
                return result;
            }
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthGrant,
            EntityId = grantId,
            EntityReference = revokedClientId,
            Action = AuditAction.AccessRevoked,
            ActionDescription = "mcp.oauth.grant_revoked",
            UserId = actorUserKey,
            UserName = actorUserName
        }, ct);

        result.ResultObject = true;
        return result;
    }

    private async Task<McpOAuthTokenResult> ExchangeAuthorizationCodeAsync(
        McpOAuthTokenRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code) ||
            string.IsNullOrWhiteSpace(request.RedirectUri) ||
            string.IsNullOrWhiteSpace(request.CodeVerifier) ||
            string.IsNullOrWhiteSpace(request.ClientId))
        {
            return McpOAuthTokenResult.Fail(
                "invalid_request",
                "code, redirect_uri, code_verifier, and client_id are required.");
        }

        var codeHash = McpCryptoHelper.ComputeSha256Hex(request.Code.Trim());
        var clientId = request.ClientId.Trim();
        var redirectUri = request.RedirectUri.Trim();
        var now = DateTime.UtcNow;

        McpOAuthAuthorizationCode? authCode;
        McpOAuthClient? client;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (authCode, client) = await scope.ExecuteWithContextAsync(async db =>
            {
                var c = await db.McpOAuthAuthorizationCodes
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.CodeHash == codeHash, ct);
                var cl = await db.McpOAuthClients
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.ClientId == clientId, ct);
                return (c, cl);
            });
            scope.Complete();
        }

        if (authCode == null || client == null)
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Authorization code or client is invalid.");
        }

        if (!string.Equals(authCode.ClientId, client.ClientId, StringComparison.Ordinal) ||
            !string.Equals(authCode.RedirectUri, redirectUri, StringComparison.Ordinal))
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Client or redirect_uri does not match authorization code.");
        }

        if (!VerifyClientSecret(client, request.ClientSecret))
        {
            return McpOAuthTokenResult.Fail("invalid_client", "Client authentication failed.", 401);
        }

        if (authCode.ConsumedAtUtc != null || authCode.ExpiresAtUtc <= now)
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Authorization code has expired or already been redeemed.");
        }

        if (!string.Equals(authCode.CodeChallengeMethod, "S256", StringComparison.Ordinal) ||
            !McpCryptoHelper.VerifyPkceS256(request.CodeVerifier.Trim(), authCode.CodeChallenge))
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "PKCE code_verifier verification failed.");
        }

        var user = await userService.GetAsync(authCode.UserKey);
        if (user == null || !user.IsApproved || user.IsLockedOut || !permissionEvaluator.HasSectionAccess(user))
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Authorizing user is no longer active or permitted.");
        }

        var (authCodeScopes, authCodeStoreId) = ParseAuthCodeScopesPayload(authCode.ScopesJson);
        Guid? resolvedGrantStoreId = authCodeStoreId;
        if (multiStoreService != null)
        {
            var (consentedStore, storeError) = await ValidateOAuthStoreAsync(authCodeStoreId, user, ct);
            if (storeError != null)
            {
                return McpOAuthTokenResult.Fail("invalid_grant", storeError);
            }

            if (consentedStore != null)
            {
                resolvedGrantStoreId ??= consentedStore.Id;
            }
        }

        var exchangeStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(resolvedGrantStoreId, multiStoreService, ct);
        using (storeContext.BeginResolvedStoreScope(exchangeStoreScopeTarget))
        {
            if (!await IsMcpEnabledAsync(ct))
            {
                return McpOAuthTokenResult.Fail("invalid_grant", "MCP server is disabled for the consented store.");
            }

            var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var opts = mcpOptions.CurrentValue;
            var accessTtlMinutes = Math.Max(5, opts.AccessTokenTtlMinutes);
            var refreshTtlDays = Math.Max(1, opts.RefreshTokenTtlDays);

            var rawAccessToken = McpCryptoHelper.GenerateToken(McpCryptoHelper.AccessTokenPrefix);
            var rawRefreshToken = McpCryptoHelper.GenerateToken(McpCryptoHelper.RefreshTokenPrefix);
            var grant = grantFactory.Create(new CreateMcpOAuthGrantParameters
            {
                ClientId = client.ClientId,
                ClientName = client.ClientName,
                UserKey = authCode.UserKey,
                UserName = authCode.UserName,
                ScopesJson = JsonSerializer.Serialize(authCodeScopes),
                AccessTokenPrefix = McpCryptoHelper.ExtractPrefix(rawAccessToken, 14),
                AccessTokenHash = McpCryptoHelper.ComputeSha256Hex(rawAccessToken),
                AccessTokenExpiresAtUtc = now.AddMinutes(accessTtlMinutes),
                RefreshTokenHash = McpCryptoHelper.ComputeSha256Hex(rawRefreshToken),
                RefreshTokenExpiresAtUtc = now.AddDays(refreshTtlDays),
                RateLimitPerMinute = Math.Clamp(runtimeSettings.Mcp.DefaultRateLimitPerMinute, 1, 10_000)
            });
            grant.StoreId = resolvedGrantStoreId;

            // Atomic single-use CAS consumption of authorization code
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                var consumed = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var updated = await db.McpOAuthAuthorizationCodes
                        .Where(x => x.Id == authCode.Id && x.ConsumedAtUtc == null && x.ExpiresAtUtc > now)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConsumedAtUtc, now), ct);

                    if (updated != 1)
                    {
                        return false;
                    }

                    db.McpOAuthGrants.Add(grant);
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();

                if (!consumed)
                {
                    return McpOAuthTokenResult.Fail("invalid_grant", "Authorization code has already been redeemed.");
                }
            }

            var grantedScopes = DeserializeStringList(grant.ScopesJson);
            await auditService.RecordAsync(new RecordMcpAuditParameters
            {
                EntityType = McpAuditService.EntityTypeOAuthGrant,
                EntityId = grant.Id,
                EntityReference = grant.ClientId,
                Action = AuditAction.AccessGranted,
                ActionDescription = "mcp.oauth.grant_issued",
                UserId = grant.UserKey,
                UserName = grant.UserName,
                IpHash = _ipHasher.Hash(request.ClientIpAddress),
                ExtendedData = new Dictionary<string, object>
                {
                    ["clientName"] = grant.ClientName,
                    ["scopes"] = string.Join(' ', grantedScopes)
                }
            }, ct);

            return McpOAuthTokenResult.Ok(new McpOAuthTokenResponseDto
            {
                AccessToken = rawAccessToken,
                TokenType = "Bearer",
                ExpiresIn = accessTtlMinutes * 60,
                RefreshToken = rawRefreshToken,
                Scope = string.Join(' ', grantedScopes)
            });
        }
    }

    private async Task<McpOAuthTokenResult> ExchangeRefreshTokenAsync(
        McpOAuthTokenRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return McpOAuthTokenResult.Fail("invalid_request", "refresh_token is required.");
        }

        var refreshHash = McpCryptoHelper.ComputeSha256Hex(request.RefreshToken.Trim());
        var now = DateTime.UtcNow;
        var ipHash = _ipHasher.Hash(request.ClientIpAddress);

        // Phase 1: Read-only lookup for active grant OR replayed rotated token (zero SQLite write locks for invalid tokens)
        McpOAuthGrant? activeGrant;
        McpOAuthClient? client;
        McpOAuthGrant? replayedGrant;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (activeGrant, client, replayedGrant) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var g = await db.McpOAuthGrants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.RefreshTokenHash == refreshHash, ct);
                if (g != null)
                {
                    var cl = await db.McpOAuthClients
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.ClientId == g.ClientId, ct);
                    return (g, cl, (McpOAuthGrant?)null);
                }

                var directReused = await db.McpOAuthGrants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.PreviousRefreshTokenHash == refreshHash, ct);
                if (directReused != null)
                {
                    return ((McpOAuthGrant?)null, (McpOAuthClient?)null, directReused);
                }

                var historicalCandidates = await db.McpOAuthGrants
                    .AsNoTracking()
                    .Where(x => x.RotatedRefreshTokenHashesJson != null &&
                                x.RotatedRefreshTokenHashesJson.Contains(refreshHash))
                    .ToListAsync(ct);
                var historicalReused = historicalCandidates.FirstOrDefault(x => MatchesRotatedRefreshTokenHash(x, refreshHash));
                return ((McpOAuthGrant?)null, (McpOAuthClient?)null, historicalReused);
            });
            readScope.Complete();
        }

        // Reuse detection: if an already-rotated previous refresh token is replayed, revoke the entire grant family!
        if (replayedGrant != null)
        {
            using (var revokeScope = efCoreScopeProvider.CreateScope())
            {
                await revokeScope.ExecuteWriteWithContextAsync(async db =>
                    await db.McpOAuthGrants
                        .Where(g => g.ClientId == replayedGrant.ClientId &&
                                    g.UserKey == replayedGrant.UserKey &&
                                    g.RevokedAtUtc == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(g => g.RevokedAtUtc, now)
                            .SetProperty(g => g.RevokedReason, "refresh_token_reuse_detected")
                            .SetProperty(g => g.DateUpdatedUtc, now), ct));
                revokeScope.Complete();
            }

            await auditService.RecordAsync(new RecordMcpAuditParameters
            {
                EntityType = McpAuditService.EntityTypeOAuthGrant,
                EntityId = replayedGrant.Id,
                EntityReference = replayedGrant.ClientId,
                Action = AuditAction.AccessRevoked,
                ActionDescription = "mcp.oauth.refresh_token_reuse_detected",
                UserId = replayedGrant.UserKey,
                UserName = replayedGrant.UserName,
                IpHash = ipHash,
                ExtendedData = new Dictionary<string, object>
                {
                    ["clientName"] = replayedGrant.ClientName,
                    ["reason"] = "Rotated refresh token was replayed; revoked entire grant family."
                }
            }, ct);

            return McpOAuthTokenResult.Fail(
                "invalid_grant",
                "Refresh token reuse detected. Grant has been revoked for security.");
        }

        if (activeGrant == null ||
            activeGrant.RevokedAtUtc != null ||
            activeGrant.RefreshTokenExpiresAtUtc <= now)
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Refresh token is invalid, expired, or revoked.");
        }

        if (!string.IsNullOrWhiteSpace(request.ClientId) &&
            !string.Equals(activeGrant.ClientId, request.ClientId.Trim(), StringComparison.Ordinal))
        {
            return McpOAuthTokenResult.Fail("invalid_client", "Client mismatch.", 401);
        }

        if (client == null || !VerifyClientSecret(client, request.ClientSecret))
        {
            return McpOAuthTokenResult.Fail("invalid_client", "Client authentication failed.", 401);
        }

        var user = await userService.GetAsync(activeGrant.UserKey);
        if (user == null || !user.IsApproved || user.IsLockedOut || !permissionEvaluator.HasSectionAccess(user))
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "Authorizing user is no longer active or permitted.");
        }

        if (multiStoreService != null)
        {
            var (_, storeError) = await ValidateOAuthStoreAsync(activeGrant.StoreId, user, ct);
            if (storeError != null)
            {
                return McpOAuthTokenResult.Fail("invalid_grant", storeError);
            }
        }

        var refreshStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(activeGrant.StoreId, multiStoreService, ct);
        using var refreshStoreScope = storeContext.BeginResolvedStoreScope(refreshStoreScopeTarget);

        if (!await IsMcpEnabledAsync(ct))
        {
            return McpOAuthTokenResult.Fail("invalid_grant", "MCP server is disabled for the consented store.");
        }

        var opts = mcpOptions.CurrentValue;
        var accessTtlMinutes = Math.Max(5, opts.AccessTokenTtlMinutes);
        var refreshTtlDays = Math.Max(1, opts.RefreshTokenTtlDays);

        var newAccessToken = McpCryptoHelper.GenerateToken(McpCryptoHelper.AccessTokenPrefix);
        var newRefreshToken = McpCryptoHelper.GenerateToken(McpCryptoHelper.RefreshTokenPrefix);
        var newAccessPrefix = McpCryptoHelper.ExtractPrefix(newAccessToken, 14);
        var newAccessHash = McpCryptoHelper.ComputeSha256Hex(newAccessToken);
        var newRefreshHash = McpCryptoHelper.ComputeSha256Hex(newRefreshToken);
        var newAccessExpires = now.AddMinutes(accessTtlMinutes);
        var newRefreshExpires = now.AddDays(refreshTtlDays);
        var nextRotatedHashesJson = AppendRotatedRefreshTokenHash(
            activeGrant.RotatedRefreshTokenHashesJson,
            activeGrant.PreviousRefreshTokenHash,
            refreshHash);

        // Atomic rotation matching exact current RefreshTokenHash so concurrent refresh races cannot double-issue
        int rotated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rotated = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.McpOAuthGrants
                    .Where(g => g.Id == activeGrant.Id &&
                                g.RevokedAtUtc == null &&
                                g.RefreshTokenHash == refreshHash &&
                                g.RefreshTokenExpiresAtUtc > now)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(g => g.PreviousRefreshTokenHash, refreshHash)
                        .SetProperty(g => g.RotatedRefreshTokenHashesJson, nextRotatedHashesJson)
                        .SetProperty(g => g.AccessTokenPrefix, newAccessPrefix)
                        .SetProperty(g => g.AccessTokenHash, newAccessHash)
                        .SetProperty(g => g.AccessTokenExpiresAtUtc, newAccessExpires)
                        .SetProperty(g => g.RefreshTokenHash, newRefreshHash)
                        .SetProperty(g => g.RefreshTokenExpiresAtUtc, newRefreshExpires)
                        .SetProperty(g => g.LastUsedAtUtc, now)
                        .SetProperty(g => g.LastUsedIpHash, ipHash)
                        .SetProperty(g => g.DateUpdatedUtc, now), ct));
            scope.Complete();
        }

        if (rotated != 1)
        {
            // Concurrent replay race: if another request just rotated this exact refreshHash into PreviousRefreshTokenHash or history,
            // revoke the entire (ClientId, UserKey) grant family per OAuth 2.1 / RFC 6819 refresh-token reuse detection.
            bool concurrentReuseDetected;
            using (var reuseScope = efCoreScopeProvider.CreateScope())
            {
                concurrentReuseDetected = await reuseScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var latest = await db.McpOAuthGrants
                        .AsNoTracking()
                        .FirstOrDefaultAsync(g => g.Id == activeGrant.Id, ct);
                    if (latest == null || !MatchesRotatedRefreshTokenHash(latest, refreshHash))
                    {
                        return false;
                    }

                    await db.McpOAuthGrants
                        .Where(g => g.ClientId == activeGrant.ClientId &&
                                    g.UserKey == activeGrant.UserKey &&
                                    g.RevokedAtUtc == null)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(g => g.RevokedAtUtc, now)
                            .SetProperty(g => g.RevokedReason, "refresh_token_reuse_detected")
                            .SetProperty(g => g.DateUpdatedUtc, now), ct);
                    return true;
                });
                reuseScope.Complete();
            }

            if (concurrentReuseDetected)
            {
                await auditService.RecordAsync(new RecordMcpAuditParameters
                {
                    EntityType = McpAuditService.EntityTypeOAuthGrant,
                    EntityId = activeGrant.Id,
                    EntityReference = activeGrant.ClientId,
                    Action = AuditAction.AccessRevoked,
                    ActionDescription = "mcp.oauth.refresh_token_reuse_detected",
                    UserId = activeGrant.UserKey,
                    UserName = activeGrant.UserName,
                    IpHash = ipHash,
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["clientName"] = activeGrant.ClientName,
                        ["reason"] = "Concurrent refresh token replay detected; revoked entire grant family."
                    }
                }, ct);

                return McpOAuthTokenResult.Fail(
                    "invalid_grant",
                    "Refresh token reuse detected. Grant has been revoked for security.");
            }

            return McpOAuthTokenResult.Fail("invalid_grant", "Refresh token was already rotated or revoked.");
        }

        var grantedScopes = DeserializeStringList(activeGrant.ScopesJson);
        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeOAuthGrant,
            EntityId = activeGrant.Id,
            EntityReference = activeGrant.ClientId,
            Action = AuditAction.Updated,
            ActionDescription = "mcp.oauth.token_refreshed",
            UserId = activeGrant.UserKey,
            UserName = activeGrant.UserName,
            IpHash = ipHash
        }, ct);

        return McpOAuthTokenResult.Ok(new McpOAuthTokenResponseDto
        {
            AccessToken = newAccessToken,
            TokenType = "Bearer",
            ExpiresIn = accessTtlMinutes * 60,
            RefreshToken = newRefreshToken,
            Scope = string.Join(' ', grantedScopes)
        });
    }

    private static bool VerifyClientSecret(McpOAuthClient client, string? suppliedSecret)
    {
        if (!string.Equals(client.TokenEndpointAuthMethod, "client_secret_post", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(suppliedSecret) || string.IsNullOrWhiteSpace(client.ClientSecretHash))
        {
            return false;
        }

        var suppliedHash = McpCryptoHelper.ComputeSha256Hex(suppliedSecret.Trim());
        return McpCryptoHelper.FixedTimeEquals(suppliedHash, client.ClientSecretHash);
    }

    private static string SerializeAuthCodeScopesPayload(IReadOnlyList<string> scopes, Guid? storeId) =>
        storeId.HasValue && storeId.Value != Guid.Empty
            ? JsonSerializer.Serialize(new { scopes, storeId = storeId.Value })
            : JsonSerializer.Serialize(scopes);

    private static (List<string> Scopes, Guid? StoreId) ParseAuthCodeScopesPayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ([], null);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var list = doc.RootElement.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                return (list, null);
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var scopes = new List<string>();
                if (doc.RootElement.TryGetProperty("scopes", out var scopesEl) &&
                    scopesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in scopesEl.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                scopes.Add(s);
                            }
                        }
                    }
                }

                Guid? storeId = null;
                if (doc.RootElement.TryGetProperty("storeId", out var storeEl) &&
                    storeEl.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(storeEl.GetString(), out var parsedStoreId) &&
                    parsedStoreId != Guid.Empty)
                {
                    storeId = parsedStoreId;
                }

                return (scopes, storeId);
            }
        }
        catch (JsonException)
        {
        }

        return ([], null);
    }

    private const int MaxRotatedRefreshTokenHistory = 64;

    private async Task<(MerchelloStore? Store, string? ErrorMessage)> ValidateOAuthStoreAsync(
        Guid? storeId,
        IUser user,
        CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return (null, null);
        }

        var hasExplicitStoreId = storeId.HasValue && storeId.Value != Guid.Empty;
        var store = hasExplicitStoreId
            ? await multiStoreService.GetStoreByIdAsync(storeId!.Value, ct)
            : await multiStoreService.GetDefaultStoreAsync(ct);

        if (store == null)
        {
            if (hasExplicitStoreId)
            {
                return (null, "The consented store no longer exists.");
            }

            var existingStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            if (existingStores.Count > 0)
            {
                return (null, "The target store is unavailable or archived.");
            }

            return (null, null);
        }

        if (!store.IsActive)
        {
            return (null, $"Store '{store.DisplayName}' is archived and cannot be used for MCP OAuth.");
        }

        if (!permissionEvaluator.HasStoreAccess(user, store))
        {
            return (null, $"Authorizing user does not have access to store '{store.DisplayName}'.");
        }

        return (store, null);
    }

    private static string AppendRotatedRefreshTokenHash(
        string? existingHistoryJson,
        string? previousHash,
        string newlyRotatedHash)
    {
        var hashes = DeserializeStringList(existingHistoryJson);
        if (!string.IsNullOrWhiteSpace(previousHash) &&
            !hashes.Contains(previousHash, StringComparer.Ordinal))
        {
            hashes.Add(previousHash);
        }

        if (!string.IsNullOrWhiteSpace(newlyRotatedHash) &&
            !hashes.Contains(newlyRotatedHash, StringComparer.Ordinal))
        {
            hashes.Add(newlyRotatedHash);
        }

        if (hashes.Count > MaxRotatedRefreshTokenHistory)
        {
            hashes = hashes.Skip(hashes.Count - MaxRotatedRefreshTokenHistory).ToList();
        }

        return JsonSerializer.Serialize(hashes);
    }

    private static bool MatchesRotatedRefreshTokenHash(McpOAuthGrant grant, string candidateHash)
    {
        if (string.Equals(grant.PreviousRefreshTokenHash, candidateHash, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(grant.RotatedRefreshTokenHashesJson))
        {
            return false;
        }

        var hashes = DeserializeStringList(grant.RotatedRefreshTokenHashesJson);
        return hashes.Contains(candidateHash, StringComparer.Ordinal);
    }

    private static List<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
