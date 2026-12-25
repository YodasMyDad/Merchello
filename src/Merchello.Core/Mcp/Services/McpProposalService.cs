using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

/// <summary>
/// Implements the 10-layer Guarded Write Proposal Engine:
/// architectural separation (stage-only in MCP, Backoffice-only execute), closed allow-list,
/// zero-secret enforcement, deterministic previews, typed confirmations, snapshot-hash optimistic
/// concurrency, expiry, atomic CAS idempotency, live Umbraco RBAC re-check, velocity caps, and audit trail.
/// </summary>
public class McpProposalService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    McpActionProposalFactory proposalFactory,
    IEnumerable<IMcpProposalHandler> handlers,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IMcpAuditService auditService,
    IOptionsMonitor<McpOptions> mcpOptions,
    ILogger<McpProposalService> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IUserService? userService = null,
    IEntityService? entityService = null) : IMcpProposalService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> StoreExecutionLocks = new();

    // Lengths of the columns
    private const int MaxTitleLength = 300;
    private const int MaxSummaryLength = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<McpActionKind, IMcpProposalHandler> _handlersByKind =
        handlers.ToDictionary(h => h.ActionKind);

    public static bool IsWriteProposalAllowed(
        McpOptions opts,
        MerchelloStoreRuntimeSettings runtime,
        string? credentialKind)
    {
        if (!opts.AllowEnable)
        {
            return false;
        }

        var isCopilot = string.Equals(credentialKind, "copilot", StringComparison.OrdinalIgnoreCase);
        if (isCopilot && opts.AllowCopilotWriteProposals)
        {
            return true;
        }

        return runtime.Mcp.Enabled && runtime.Mcp.AllowWriteProposals;
    }

    public async Task<CrudResult<McpProposalDetailDto>> StageAsync(
        McpActionKind actionKind,
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpProposalDetailDto>();
        ArgumentNullException.ThrowIfNull(context);

        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);

        // Layer 9: Double kill-switch & Copilot write-policy check
        if (!IsWriteProposalAllowed(opts, runtime, context.CredentialKind))
        {
            result.AddErrorMessage("AI write proposals are currently disabled.");
            return result;
        }

        // Layer 3: Reject any sensitive key name or secret token pattern anywhere in staged arguments
        var rawArgsText = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText();
        if (McpOutputFilter.ContainsSensitiveKeyOrSecret(arguments) || McpOutputFilter.ContainsSecretPattern(rawArgsText))
        {
            result.AddErrorMessage(
                "Never pass API keys, passwords, private keys, or secrets through chat. Omit sensitive fields — Merchello will generate a secure Backoffice handoff link where the merchant enters them directly.");
            return result;
        }

        // Layer 2: Strictly closed allow-list handler lookup
        if (!_handlersByKind.TryGetValue(actionKind, out var handler))
        {
            result.AddErrorMessage($"Action kind '{actionKind}' is not registered or supported.");
            return result;
        }

        // Layer 8: Enforce Administrator and Multi-Store global-resource gates before staging
        var requiresAdmin = handler.RequiresAdministrator;
        var requiresGlobal = handler.RequiresGlobalResourceAuthorization(arguments, storeContext);
        if (requiresAdmin || requiresGlobal)
        {
            var canEvaluateStageUser = context.CurrentUser != null || userService != null || multiStoreService != null;
            if (canEvaluateStageUser)
            {
                var stagingUser = context.CurrentUser;
                if (stagingUser == null && context.UserKey.HasValue && userService != null)
                {
                    stagingUser = await userService.GetAsync(context.UserKey.Value);
                }

                if (stagingUser == null)
                {
                    result.AddErrorMessage("Unable to verify acting user privileges for this privileged/global action.");
                    return result;
                }

                if (requiresAdmin && !permissionEvaluator.IsAdministrator(stagingUser))
                {
                    result.AddErrorMessage("An Umbraco Administrator session is required to stage this action.");
                    return result;
                }

                if (requiresGlobal && !await CanUserMutateGlobalResourceAsync(stagingUser, ct))
                {
                    result.AddErrorMessage(
                        "Modifying global cross-store resources or shared global provider configurations requires Administrator privileges or access to all active stores.");
                    return result;
                }
            }
        }

        var stageResult = await handler.StageAsync(context, arguments, ct);
        if (!stageResult.Success || stageResult.ResultObject == null)
        {
            // A message can repeat a value of the assistant
            foreach (var msg in stageResult.Messages)
            {
                msg.Message = McpProposalText.OneLine(msg.Message, McpProposalText.MaxMessageLength);
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to stage action proposal.");
            }

            return result;
        }

        var staged = stageResult.ResultObject;

        // Layer 4: The change list a person reviews is built here, from the payload that will be applied.
        // A handler cannot write its own list, so it cannot leave anything out.
        var (preview, previewError) = await BuildReviewedPreviewAsync(handler, staged, ct);
        if (preview == null)
        {
            result.AddErrorMessage(previewError ?? "Failed to stage action proposal.");
            return result;
        }

        var affectedCount = Math.Max(0, preview.AffectedCount);

        // Layer 9: Preview blast-radius cap
        var maxRecordsPerDay = Math.Max(1, opts.MaxAffectedRecordsPerDay);
        if (staged.Mode == McpProposalMode.DirectExecute && affectedCount > maxRecordsPerDay)
        {
            result.AddErrorMessage(
                $"Proposal affects {affectedCount} records, exceeding the daily safety cap of {maxRecordsPerDay} records. Use DataSync staging for larger batch imports.");
            return result;
        }

        // Defense-in-depth: ensure staged payload & preview contain zero secrets
        if (McpOutputFilter.ContainsSecretPattern(staged.PayloadJson))
        {
            result.AddErrorMessage("Staged proposal payload contained a detected secret pattern and was rejected.");
            return result;
        }

        var requiredPerms = (staged.RequiredPermissions.Count > 0 ? staged.RequiredPermissions : handler.RequiredPermissions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var requiresTypedConfirm = staged.RequiresTypedConfirm || handler.RequiresTypedConfirm;
        var confirmationPhrase = !string.IsNullOrWhiteSpace(staged.ConfirmationPhrase)
            ? staged.ConfirmationPhrase.Trim().ToUpperInvariant()
            : (requiresTypedConfirm ? handler.BuildConfirmationPhrase(preview)?.Trim().ToUpperInvariant() : null);

        var ttlMinutes = Math.Max(1, opts.ProposalTtlMinutes);
        var now = DateTime.UtcNow;
        var previewJson = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(preview, JsonOptions));

        var proposal = proposalFactory.Create(new CreateMcpActionProposalParameters
        {
            StoreId = storeContext?.GetStampStoreId(),
            ActionKind = actionKind,
            Mode = staged.Mode,
            Title = McpProposalText.OneLine(staged.Title, MaxTitleLength),
            Summary = McpProposalText.OneLine(staged.Summary, MaxSummaryLength),
            PayloadJson = staged.PayloadJson,
            PreviewJson = previewJson,
            TargetIdsJson = JsonSerializer.Serialize(staged.TargetIds, JsonOptions),
            AffectedCount = affectedCount,
            SnapshotHash = staged.SnapshotHash,
            ConfirmationPhrase = confirmationPhrase,
            RequiresTypedConfirm = requiresTypedConfirm && !string.IsNullOrWhiteSpace(confirmationPhrase),
            RequiredPermissionsJson = JsonSerializer.Serialize(requiredPerms, JsonOptions),
            ReviewPath = staged.ReviewPath,
            CredentialKind = context.CredentialKind,
            CredentialId = context.CredentialId,
            CreatedByUserKey = context.UserKey,
            CreatedByUserName = context.UserName,
            ExpiresAtUtc = now.AddMinutes(ttlMinutes)
        });

        proposal.ReviewPath = proposal.ReviewPath.Replace("{proposalId}", proposal.Id.ToString("D"), StringComparison.OrdinalIgnoreCase);
        if (storeContext != null &&
            !storeContext.IsDefaultStore &&
            !storeContext.IsAllStoresScope &&
            !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey) &&
            !proposal.ReviewPath.Contains("storeId=", StringComparison.OrdinalIgnoreCase))
        {
            var separator = proposal.ReviewPath.Contains('?') ? "&" : "?";
            proposal.ReviewPath = $"{proposal.ReviewPath}{separator}storeId={Uri.EscapeDataString(storeContext.CurrentStoreKey)}";
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.McpActionProposals.Add(proposal);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = proposal.Id,
            EntityReference = proposal.ActionKind.ToString(),
            Action = AuditAction.Created,
            ActionDescription = "mcp.proposal.staged",
            UserId = context.UserKey,
            UserName = context.UserName,
            ExtendedData = new Dictionary<string, object>
            {
                ["actionKind"] = proposal.ActionKind.ToString(),
                ["mode"] = proposal.Mode.ToString(),
                ["affectedCount"] = proposal.AffectedCount,
                ["credentialKind"] = proposal.CredentialKind,
                ["credentialId"] = proposal.CredentialId
            }
        }, ct);

        var stagedStore = await ResolveProposalStoreAsync(proposal.StoreId, ct);
        result.ResultObject = MapToDetailDto(proposal, now, stagedStore);
        return result;
    }

    public async Task<McpProposalExecutionResult> ExecuteAsync(
        Guid proposalId,
        string? typedConfirmation,
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default)
    {
        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            return McpProposalExecutionResult.Fail(401, "unauthorized", "An active Backoffice user is required.");
        }

        var proposal = await LoadProposalNoTrackingAsync(proposalId, ct);
        if (proposal == null)
        {
            return McpProposalExecutionResult.Fail(404, "proposal_not_found", "Proposal not found.");
        }

        var (targetStore, storeError) = await ValidateProposalStoreAsync(proposal.StoreId, currentUser, requireActive: true, ct);
        if (storeError != null)
        {
            return storeError;
        }

        // Enter the proposal's owning store scope BEFORE evaluating per-store kill-switches, baseUrl, and handlers
        using var proposalStoreScope = targetStore != null && storeContext != null
            ? storeContext.BeginScope(targetStore.Id, targetStore.StoreKey, targetStore.IsDefault)
            : null;

        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var effectiveBaseUrl = ResolveEffectiveBaseUrl(runtime, baseUrl);

        // Layer 9: Kill-switch & Copilot write-policy take effect immediately even for pending proposals
        if (!IsWriteProposalAllowed(opts, runtime, proposal.CredentialKind))
        {
            return McpProposalExecutionResult.Fail(409, "mcp_disabled", "AI write proposals are currently disabled.");
        }

        if (proposal.Mode == McpProposalMode.ProviderSecretHandoff)
        {
            return McpProposalExecutionResult.Fail(
                400,
                "use_provider_handoff_endpoint",
                "Provider secret handoff proposals must be completed using the secure provider handoff endpoint.");
        }

        if (proposal.Mode == McpProposalMode.DataSyncReview)
        {
            return McpProposalExecutionResult.Fail(
                400,
                "use_datasync_commit",
                "DataSync import proposals must be committed from the Import & Export Backoffice UI.");
        }

        var now = DateTime.UtcNow;
        if (proposal.Status != McpProposalStatus.Pending)
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_not_pending",
                $"Proposal is in '{proposal.Status}' state and cannot be executed.",
                MapToDetailDto(proposal, now));
        }

        if (proposal.ExpiresAtUtc <= now)
        {
            await MarkExpiredIfPendingAsync(proposalId, now, ct);
            proposal.Status = McpProposalStatus.Expired;
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_expired",
                "This proposal has expired. Ask your AI assistant to stage a fresh preview.",
                MapToDetailDto(proposal, now));
        }

        if (!_handlersByKind.TryGetValue(proposal.ActionKind, out var handler))
        {
            return McpProposalExecutionResult.Fail(400, "unsupported_action", $"No handler registered for '{proposal.ActionKind}'.");
        }

        // Layer 8: Live Backoffice RBAC re-check for EVERY required permission, Administrator & Global-Resource scope.
        // A proposal staged before an upgrade does not have the permissions that its action needs since then.
        var requiredPermissions = DeserializeStringList(proposal.RequiredPermissionsJson)
            .Union(handler.RequiredPermissions, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!permissionEvaluator.HasSectionAccess(currentUser) ||
            (requiredPermissions.Count > 0 && !permissionEvaluator.HasAllPermissions(currentUser, requiredPermissions)))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "Your Umbraco user group lacks one or more required Merchello permissions to apply this proposal.");
        }

        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
        if (handler.RequiresAdministrator && !permissionEvaluator.IsAdministrator(currentUser))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "An Umbraco Administrator session is required to execute this proposal.");
        }

        if (handler.RequiresGlobalResourceAuthorization(payloadDoc.RootElement, storeContext) &&
            !await CanUserMutateGlobalResourceAsync(currentUser, ct))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "Modifying global cross-store resources requires Administrator privileges or access to all active stores.");
        }

        // Layer 4: A preview from an earlier release did not list every change, so nobody can have reviewed them
        if (RequiresRestaging(proposal))
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_outdated",
                OutdatedFormatMessage,
                MapToDetailDto(proposal, now, targetStore));
        }

        // Layer 5: Server-verified typed confirmation
        if (proposal.RequiresTypedConfirm && !string.IsNullOrWhiteSpace(proposal.ConfirmationPhrase))
        {
            var normalizedProvided = (typedConfirmation ?? string.Empty).Trim().ToUpperInvariant();
            var normalizedExpected = proposal.ConfirmationPhrase.Trim().ToUpperInvariant();
            if (!McpCryptoHelper.FixedTimeEquals(normalizedProvided, normalizedExpected))
            {
                return McpProposalExecutionResult.Fail(
                    400,
                    "confirmation_mismatch",
                    $"Typed confirmation must exactly match '{normalizedExpected}'.");
            }
        }

        // Layer 6: The reviewed list must still be exactly what applying the payload does
        var (checkedState, staleMessage) = await FindStaleChangeAsync(handler, proposal, payloadDoc.RootElement, ct);
        if (staleMessage != null)
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_stale",
                staleMessage,
                MapToDetailDto(proposal, now, targetStore));
        }

        // Layer 6: Recompute SnapshotHash for optimistic concurrency
        var targetIds = DeserializeStringList(proposal.TargetIdsJson);
        var currentSnapshotHash = await handler.ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);
        if (!McpCryptoHelper.FixedTimeEquals(currentSnapshotHash, proposal.SnapshotHash))
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_stale",
                "Store data changed after this proposal was staged. Ask your AI assistant for a fresh preview.",
                MapToDetailDto(proposal, now, targetStore));
        }

        // Layer 7 + Layer 9: Serialized per-store velocity/blast-radius check + atomic CAS transition Pending -> Executing
        var userName = !string.IsNullOrWhiteSpace(currentUser.Username)
            ? currentUser.Username
            : (currentUser.Name ?? currentUser.Key.ToString("N"));

        var lockKey = targetStore?.Id ?? proposal.StoreId ?? Guid.Empty;
        var claimFailure = await TryCheckVelocityCapsAndClaimExecutingAsync(
            lockKey,
            proposalId,
            proposal.AffectedCount,
            opts,
            currentUser.Key,
            userName,
            now,
            "Proposal was already executed, cancelled, or expired by another request.",
            ct);
        if (claimFailure != null)
        {
            return claimFailure;
        }

        var execContext = new McpProposalExecuteContext
        {
            UserKey = currentUser.Key,
            UserName = userName,
            BaseUrl = effectiveBaseUrl,
            CurrentUser = currentUser,
            CheckedState = checkedState
        };

        var startFailure = await RecordStartOrFailAsync(proposal, currentUser.Key, userName, "mcp.proposal.execution_started");
        if (startFailure != null)
        {
            return startFailure;
        }

        try
        {
            var execResult = await handler.ExecuteAsync(proposal, execContext, ct);
            var completedAt = DateTime.UtcNow;

            if (!execResult.Success)
            {
                return await FailApplyingAsync(
                    proposal,
                    execContext,
                    400,
                    execContext.Progress.MayBePartlySaved ? McpProposalErrorCodes.ExecutionPartlySaved : McpProposalErrorCodes.ExecutionFailed,
                    "mcp.proposal.failed",
                    JoinErrors(execResult.Messages, "Proposal execution failed."),
                    isCertain: true);
            }

            var resultJson = McpOutputFilter.RedactSecrets(
                JsonSerializer.Serialize(execResult.ResultObject ?? new { applied = true }, JsonOptions));

            await FinalizeProposalAsync(proposalId, McpProposalStatus.Executed, completedAt, resultJson, null, completedAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Completed, "mcp.proposal.executed", null, CancellationToken.None);

            var executedDto = await GetProposalAsync(proposalId, CancellationToken.None);
            return McpProposalExecutionResult.Ok(executedDto!, execResult.ResultObject);
        }
        // SQL Server can report a cancelled query as a database error
        catch (Exception ex) when (execContext.Progress.IsNothingStarted && (ex is OperationCanceledException || ct.IsCancellationRequested))
        {
            return await ReturnToPendingAsync(proposal, execContext);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("MCP proposal {ProposalId} ({ActionKind}) execution was cancelled before completion.", proposalId, proposal.ActionKind);
            return await FailApplyingAsync(
                proposal,
                execContext,
                409,
                McpProposalErrorCodes.ExecutionCancelled,
                "mcp.proposal.cancelled",
                "Proposal execution was cancelled before completion.",
                isCertain: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure executing MCP proposal {ProposalId} ({ActionKind}).", proposalId, proposal.ActionKind);
            return await FailApplyingAsync(
                proposal,
                execContext,
                500,
                McpProposalErrorCodes.ExecutionException,
                "mcp.proposal.failed",
                "An unexpected error occurred while applying the proposal.",
                isCertain: false,
                ex.Message);
        }
    }

    public async Task<McpProposalExecutionResult> CancelAsync(
        Guid proposalId,
        IUser currentUser,
        CancellationToken ct = default)
    {
        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            return McpProposalExecutionResult.Fail(401, "unauthorized", "An active Backoffice user is required.");
        }

        if (!permissionEvaluator.HasSectionAccess(currentUser))
        {
            return McpProposalExecutionResult.Fail(403, "forbidden", "You do not have access to the Merchello section.");
        }

        var proposal = await LoadProposalNoTrackingAsync(proposalId, ct);
        if (proposal == null)
        {
            return McpProposalExecutionResult.Fail(404, "proposal_not_found", "Proposal not found.");
        }

        var (cancelStore, cancelStoreError) = await ValidateProposalStoreAsync(proposal.StoreId, currentUser, requireActive: true, ct);
        if (cancelStoreError != null)
        {
            return cancelStoreError;
        }

        var requiredPermissions = DeserializeStringList(proposal.RequiredPermissionsJson);
        if (requiredPermissions.Count > 0 && !permissionEvaluator.HasAllPermissions(currentUser, requiredPermissions))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "You do not have the required Merchello permission(s) to cancel this proposal.");
        }

        using var cancelStoreScope = cancelStore != null && storeContext != null
            ? storeContext.BeginScope(cancelStore.Id, cancelStore.StoreKey, cancelStore.IsDefault)
            : null;

        var now = DateTime.UtcNow;
        var userName = !string.IsNullOrWhiteSpace(currentUser.Username)
            ? currentUser.Username
            : (currentUser.Name ?? currentUser.Key.ToString("N"));

        int updated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.McpActionProposals
                    .Where(p => p.Id == proposalId && p.Status == McpProposalStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Status, McpProposalStatus.Cancelled)
                        .SetProperty(p => p.ConfirmedByUserKey, currentUser.Key)
                        .SetProperty(p => p.ConfirmedByUserName, userName)
                        .SetProperty(p => p.ConfirmedAtUtc, now)
                        .SetProperty(p => p.DateUpdatedUtc, now), ct));
            scope.Complete();
        }

        if (updated != 1)
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_not_pending",
                "Proposal is no longer pending and cannot be cancelled.");
        }

        await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Cancelled, "mcp.proposal.cancelled", null, ct);
        var dto = await GetProposalAsync(proposalId, ct);
        return McpProposalExecutionResult.Ok(dto!);
    }

    public async Task<McpProposalExecutionResult> CompleteProviderHandoffAsync(
        Guid proposalId,
        CompleteProviderHandoffDto request,
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default)
    {
        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut)
        {
            return McpProposalExecutionResult.Fail(401, "unauthorized", "An active Backoffice user is required.");
        }

        if (!permissionEvaluator.HasSectionAccess(currentUser) ||
            !permissionEvaluator.HasPermission(currentUser, MerchelloPermissions.Providers.Manage))
        {
            return McpProposalExecutionResult.Fail(403, "forbidden", "Merchello.Providers.Manage permission is required.");
        }

        var proposal = await LoadProposalNoTrackingAsync(proposalId, ct);
        if (proposal == null)
        {
            return McpProposalExecutionResult.Fail(404, "proposal_not_found", "Proposal not found.");
        }

        var (handoffStore, handoffStoreError) = await ValidateProposalStoreAsync(proposal.StoreId, currentUser, requireActive: true, ct);
        if (handoffStoreError != null)
        {
            return handoffStoreError;
        }

        if (proposal.Mode != McpProposalMode.ProviderSecretHandoff || proposal.ActionKind != McpActionKind.ProviderHandoff)
        {
            return McpProposalExecutionResult.Fail(400, "invalid_proposal_mode", "Proposal is not a provider secret handoff.");
        }

        using var handoffStoreScope = handoffStore != null && storeContext != null
            ? storeContext.BeginScope(handoffStore.Id, handoffStore.StoreKey, handoffStore.IsDefault)
            : null;

        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var effectiveBaseUrl = ResolveEffectiveBaseUrl(runtime, baseUrl);
        if (!IsWriteProposalAllowed(opts, runtime, proposal.CredentialKind))
        {
            return McpProposalExecutionResult.Fail(409, "mcp_disabled", "AI write proposals are currently disabled.");
        }

        var now = DateTime.UtcNow;
        if (proposal.Status != McpProposalStatus.Pending)
        {
            return McpProposalExecutionResult.Fail(409, "proposal_not_pending", $"Proposal is in '{proposal.Status}' state.");
        }

        if (proposal.ExpiresAtUtc <= now)
        {
            await MarkExpiredIfPendingAsync(proposalId, now, ct);
            return McpProposalExecutionResult.Fail(409, "proposal_expired", "Provider handoff link has expired. Ask your AI assistant to stage a fresh handoff.");
        }

        if (!_handlersByKind.TryGetValue(McpActionKind.ProviderHandoff, out var handler) ||
            handler is not IMcpProviderHandoffCompleter completer)
        {
            return McpProposalExecutionResult.Fail(400, "handler_unavailable", "Provider handoff completer is not registered.");
        }

        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
        if (handler.RequiresAdministrator && !permissionEvaluator.IsAdministrator(currentUser))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "An Umbraco Administrator session is required to complete this provider handoff.");
        }

        var targetsGlobalProvider = handoffStore != null && storeContext == null
            ? handoffStore.IsDefault
            : handler.RequiresGlobalResourceAuthorization(payloadDoc.RootElement, storeContext);
        if (targetsGlobalProvider && !await CanUserMutateGlobalResourceAsync(currentUser, ct))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "Modifying shared Global provider credentials requires Administrator privileges or access to all active stores.");
        }

        if (RequiresRestaging(proposal))
        {
            return McpProposalExecutionResult.Fail(409, "proposal_outdated", OutdatedFormatMessage);
        }

        if (proposal.RequiresTypedConfirm && !string.IsNullOrWhiteSpace(proposal.ConfirmationPhrase))
        {
            var normalizedProvided = (request?.TypedConfirmation ?? string.Empty).Trim().ToUpperInvariant();
            var normalizedExpected = proposal.ConfirmationPhrase.Trim().ToUpperInvariant();
            if (!McpCryptoHelper.FixedTimeEquals(normalizedProvided, normalizedExpected))
            {
                return McpProposalExecutionResult.Fail(
                    400,
                    "confirmation_mismatch",
                    $"Typed confirmation must exactly match '{normalizedExpected}'.");
            }
        }

        var (checkedState, staleMessage) = await FindStaleChangeAsync(handler, proposal, payloadDoc.RootElement, ct);
        if (staleMessage != null)
        {
            return McpProposalExecutionResult.Fail(409, "proposal_stale", staleMessage);
        }

        var targetIds = DeserializeStringList(proposal.TargetIdsJson);
        var currentSnapshotHash = await handler.ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);
        if (!McpCryptoHelper.FixedTimeEquals(currentSnapshotHash, proposal.SnapshotHash))
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_stale",
                "Provider configuration changed since this handoff was staged. Stage a fresh handoff.");
        }

        var userName = !string.IsNullOrWhiteSpace(currentUser.Username)
            ? currentUser.Username
            : (currentUser.Name ?? currentUser.Key.ToString("N"));

        // Layer 7 + Layer 9: Serialized per-store velocity/blast-radius check + atomic CAS transition Pending -> Executing
        var lockKey = handoffStore?.Id ?? proposal.StoreId ?? Guid.Empty;
        var claimFailure = await TryCheckVelocityCapsAndClaimExecutingAsync(
            lockKey,
            proposalId,
            proposal.AffectedCount,
            opts,
            currentUser.Key,
            userName,
            now,
            "Provider handoff was already completed or cancelled.",
            ct);
        if (claimFailure != null)
        {
            return claimFailure;
        }

        var execContext = new McpProposalExecuteContext
        {
            UserKey = currentUser.Key,
            UserName = userName,
            BaseUrl = effectiveBaseUrl,
            CurrentUser = currentUser,
            CheckedState = checkedState
        };

        // The entry exists before any credential is saved, so a crash halfway leaves a trace
        var startFailure = await RecordStartOrFailAsync(proposal, currentUser.Key, userName, "mcp.proposal.handoff_started");
        if (startFailure != null)
        {
            return startFailure;
        }

        try
        {
            var secretFields = request?.SecretFields ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var saveResult = await completer.CompleteHandoffAsync(
                proposal,
                secretFields,
                request?.EnableAfterSave,
                request?.IsTestMode,
                execContext,
                ct);

            var completedAt = DateTime.UtcNow;
            if (!saveResult.Success)
            {
                return await FailApplyingAsync(
                    proposal,
                    execContext,
                    400,
                    execContext.Progress.MayBePartlySaved ? McpProposalErrorCodes.HandoffPartlySaved : McpProposalErrorCodes.HandoffFailed,
                    "mcp.proposal.handoff_failed",
                    JoinErrors(saveResult.Messages, "Failed to save provider configuration."),
                    isCertain: true);
            }

            // NEVER persist any secret values in ResultJson or AuditTrailEntries
            var safeResultJson = McpOutputFilter.RedactSecrets(
                JsonSerializer.Serialize(saveResult.ResultObject ?? new { saved = true }, JsonOptions));

            await FinalizeProposalAsync(proposalId, McpProposalStatus.Executed, completedAt, safeResultJson, null, completedAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Completed, "mcp.proposal.handoff_completed", null, CancellationToken.None);

            var dto = await GetProposalAsync(proposalId, CancellationToken.None);
            return McpProposalExecutionResult.Ok(dto!, saveResult.ResultObject);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Provider handoff proposal {ProposalId} was cancelled before completion.", proposalId);
            return await FailApplyingAsync(
                proposal,
                execContext,
                409,
                McpProposalErrorCodes.HandoffCancelled,
                "mcp.proposal.handoff_cancelled",
                "Provider handoff was cancelled before completion.",
                isCertain: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure completing provider handoff proposal {ProposalId}.", proposalId);
            return await FailApplyingAsync(
                proposal,
                execContext,
                500,
                McpProposalErrorCodes.HandoffException,
                "mcp.proposal.handoff_failed",
                "An unexpected error occurred saving provider credentials.",
                isCertain: false,
                ex.Message);
        }
    }

    public async Task<McpProposalPageDto> QueryProposalsAsync(
        McpProposalQueryParameters parameters,
        CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters?.Page ?? 1);
        var pageSize = Math.Clamp(parameters?.PageSize ?? 25, 1, 100);
        var now = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var (items, totalCount) = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.McpActionProposals.AsNoTracking().ApplyStoreScope(storeContext, p => p.StoreId);

            if (parameters?.Status.HasValue == true)
            {
                var status = parameters.Status.Value;
                if (status == McpProposalStatus.Pending)
                {
                    query = query.Where(p => p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc > now);
                }
                else if (status == McpProposalStatus.Expired)
                {
                    query = query.Where(p =>
                        p.Status == McpProposalStatus.Expired ||
                        (p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc <= now));
                }
                else
                {
                    query = query.Where(p => p.Status == status);
                }
            }

            if (parameters?.ActionKind.HasValue == true)
            {
                var kind = parameters.ActionKind.Value;
                query = query.Where(p => p.ActionKind == kind);
            }

            if (parameters?.AllowedActionKinds != null)
            {
                var allowedKinds = parameters.AllowedActionKinds.Distinct().ToList();
                if (allowedKinds.Count == 0)
                {
                    return (new List<McpActionProposal>(), 0);
                }

                query = query.Where(p => allowedKinds.Contains(p.ActionKind));
            }

            if (parameters?.CurrentUser != null)
            {
                var currentUser = parameters.CurrentUser;
                if (!currentUser.IsApproved || currentUser.IsLockedOut || !permissionEvaluator.HasSectionAccess(currentUser))
                {
                    return (new List<McpActionProposal>(), 0);
                }

                var distinctPermJsons = await query
                    .Select(p => p.RequiredPermissionsJson)
                    .Distinct()
                    .ToListAsync(ct);

                var includeNull = distinctPermJsons.Any(j => j == null);
                var allowedJsons = distinctPermJsons
                    .Where(j => j != null && CanUserReadProposalPermissions(j, currentUser))
                    .Cast<string>()
                    .ToList();

                if (!includeNull && allowedJsons.Count == 0)
                {
                    return (new List<McpActionProposal>(), 0);
                }

                if (includeNull && allowedJsons.Count > 0)
                {
                    query = query.Where(p => p.RequiredPermissionsJson == null || allowedJsons.Contains(p.RequiredPermissionsJson));
                }
                else if (includeNull)
                {
                    query = query.Where(p => p.RequiredPermissionsJson == null);
                }
                else
                {
                    query = query.Where(p => p.RequiredPermissionsJson != null && allowedJsons.Contains(p.RequiredPermissionsJson));
                }
            }

            if (parameters?.AuthorizedContext != null)
            {
                var authCtx = parameters.AuthorizedContext;
                var distinctPermJsons = await query
                    .Select(p => p.RequiredPermissionsJson)
                    .Distinct()
                    .ToListAsync(ct);

                var includeNull = distinctPermJsons.Any(j => j == null && McpProposalAccessHelper.CanReadProposalJson(null, authCtx));
                var allowedJsons = distinctPermJsons
                    .Where(j => j != null && McpProposalAccessHelper.CanReadProposalJson(j, authCtx))
                    .Cast<string>()
                    .ToList();

                if (!includeNull && allowedJsons.Count == 0)
                {
                    return (new List<McpActionProposal>(), 0);
                }

                if (includeNull && allowedJsons.Count > 0)
                {
                    query = query.Where(p => p.RequiredPermissionsJson == null || allowedJsons.Contains(p.RequiredPermissionsJson));
                }
                else if (includeNull)
                {
                    query = query.Where(p => p.RequiredPermissionsJson == null);
                }
                else
                {
                    query = query.Where(p => p.RequiredPermissionsJson != null && allowedJsons.Contains(p.RequiredPermissionsJson));
                }
            }

            var total = await query.CountAsync(ct);
            var rows = await query
                .OrderByDescending(p => p.DateCreatedUtc)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return (rows, total);
        });
        scope.Complete();

        return new McpProposalPageDto
        {
            Items = items.Select(p => MapToListItemDto(p, now)).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalItems = totalCount,
            TotalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize)
        };
    }

    public async Task<McpProposalDetailDto?> GetProposalAsync(Guid proposalId, CancellationToken ct = default)
    {
        var entity = await LoadProposalNoTrackingAsync(proposalId, ct);
        if (entity == null || !entity.StoreId.MatchesStoreScope(storeContext))
        {
            return null;
        }

        var targetStore = await ResolveProposalStoreAsync(entity.StoreId, ct);
        return MapToDetailDto(entity, DateTime.UtcNow, targetStore);
    }

    public async Task<McpProposalDetailDto?> GetProposalForUserAsync(
        Guid proposalId,
        IUser currentUser,
        CancellationToken ct = default)
    {
        if (currentUser == null || !currentUser.IsApproved || currentUser.IsLockedOut || !permissionEvaluator.HasSectionAccess(currentUser))
        {
            return null;
        }

        var entity = await LoadProposalNoTrackingAsync(proposalId, ct);
        if (entity == null)
        {
            return null;
        }

        // Authorize directly against proposal.StoreId (matching ExecuteAsync/CancelAsync) so
        // cross-store ?mcpProposal= deep links open cleanly for authorized users while blocking unauthorized or archived stores.
        var (targetStore, storeError) = await ValidateProposalStoreAsync(entity.StoreId, currentUser, requireActive: true, ct);
        if (storeError != null)
        {
            return null;
        }

        if (targetStore == null && !entity.StoreId.MatchesStoreScope(storeContext))
        {
            return null;
        }

        if (!CanUserReadProposalPermissions(entity.RequiredPermissionsJson, currentUser))
        {
            return null;
        }

        return MapToDetailDto(entity, DateTime.UtcNow, targetStore);
    }

    private async Task<bool> CanUserMutateGlobalResourceAsync(IUser currentUser, CancellationToken ct)
    {
        if (permissionEvaluator.IsAdministrator(currentUser))
        {
            return true;
        }

        if (multiStoreService == null)
        {
            return false;
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        if (allStores.Count <= 1)
        {
            return true;
        }

        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
        return accessible.Count >= allStores.Count;
    }

    private bool CanUserReadProposalPermissions(string? requiredPermissionsJson, IUser currentUser)
    {
        var requiredPermissions = DeserializeStringList(requiredPermissionsJson);
        return requiredPermissions.Count == 0 || permissionEvaluator.HasAllPermissions(currentUser, requiredPermissions);
    }

    private async Task<McpActionProposal?> LoadProposalNoTrackingAsync(Guid proposalId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var entity = await scope.ExecuteWithContextAsync(async db =>
            await db.McpActionProposals.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proposalId, ct));
        scope.Complete();
        return entity;
    }

    private async Task<(MerchelloStore? Store, McpProposalExecutionResult? Error)> ValidateProposalStoreAsync(
        Guid? proposalStoreId,
        IUser currentUser,
        bool requireActive,
        CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return (null, null);
        }

        var hasExplicitStoreId = proposalStoreId.HasValue && proposalStoreId.Value != Guid.Empty;
        var targetStore = await ResolveProposalStoreAsync(proposalStoreId, ct);
        if (targetStore == null)
        {
            if (hasExplicitStoreId)
            {
                return (null, McpProposalExecutionResult.Fail(404, "store_not_found", "The target store for this proposal no longer exists."));
            }

            var anyStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            if (anyStores.Count > 0)
            {
                return (null, McpProposalExecutionResult.Fail(404, "store_not_found", "The target store for this proposal no longer exists."));
            }

            return (null, null);
        }

        if (requireActive && !targetStore.IsActive)
        {
            return (null, McpProposalExecutionResult.Fail(
                409,
                "store_archived",
                $"Store '{targetStore.DisplayName}' is archived. Proposals cannot be executed against an archived store."));
        }

        if (!permissionEvaluator.HasStoreAccess(currentUser, targetStore))
        {
            return (null, McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                $"Your Umbraco user group does not have access to store '{targetStore.DisplayName}'."));
        }

        return (targetStore, null);
    }

    private static string ResolveEffectiveBaseUrl(MerchelloStoreRuntimeSettings runtime, string? fallbackBaseUrl)
    {
        string? scheme = null;
        string? host = null;
        string? pathBase = null;
        if (!string.IsNullOrWhiteSpace(fallbackBaseUrl) &&
            Uri.TryCreate(fallbackBaseUrl.Trim(), UriKind.Absolute, out var fallbackUri) &&
            !string.IsNullOrWhiteSpace(fallbackUri.Host))
        {
            scheme = fallbackUri.Scheme;
            host = fallbackUri.IsDefaultPort ? fallbackUri.Host : $"{fallbackUri.Host}:{fallbackUri.Port}";
            pathBase = fallbackUri.AbsolutePath == "/" ? null : fallbackUri.AbsolutePath;
        }

        return McpUrlHelper.ResolveBaseUrl(runtime, scheme, host, pathBase);
    }

    private async Task<McpProposalExecutionResult?> TryCheckVelocityCapsAndClaimExecutingAsync(
        Guid lockKey,
        Guid proposalId,
        int proposalAffectedCount,
        McpOptions opts,
        Guid userKey,
        string userName,
        DateTime now,
        string notPendingMessage,
        CancellationToken ct)
    {
        var oneHourAgo = now.AddHours(-1);
        var oneDayAgo = now.AddHours(-24);
        var maxExecutionsPerHour = Math.Max(1, opts.MaxExecutionsPerHour);
        var maxAffectedPerDay = Math.Max(1, opts.MaxAffectedRecordsPerDay);
        var semaphore = StoreExecutionLocks.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));

        await semaphore.WaitAsync(ct);
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var failure = await scope.ExecuteWriteWithContextAsync<McpProposalExecutionResult?>(async db =>
            {
                var storeProposals = db.McpActionProposals
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.StoreId);

                var hourlyExecutions = await storeProposals
                    .CountAsync(p => (p.Status == McpProposalStatus.Executed &&
                                      p.ExecutedAtUtc != null &&
                                      p.ExecutedAtUtc >= oneHourAgo) ||
                                     (p.Status == McpProposalStatus.Executing &&
                                      (p.ConfirmedAtUtc ?? p.DateUpdatedUtc) >= oneHourAgo), ct);

                if (hourlyExecutions >= maxExecutionsPerHour)
                {
                    return McpProposalExecutionResult.Fail(
                        429,
                        "velocity_cap_exceeded",
                        $"Hourly proposal execution cap ({maxExecutionsPerHour}/hour) reached. Try again later.");
                }

                var dailyRows = await storeProposals
                    .Where(p => (p.Status == McpProposalStatus.Executed &&
                                 p.ExecutedAtUtc != null &&
                                 p.ExecutedAtUtc >= oneDayAgo) ||
                                (p.Status == McpProposalStatus.Executing &&
                                 (p.ConfirmedAtUtc ?? p.DateUpdatedUtc) >= oneDayAgo))
                    .Select(p => p.AffectedCount)
                    .ToListAsync(ct);

                if (dailyRows.Sum() + Math.Max(0, proposalAffectedCount) > maxAffectedPerDay)
                {
                    return McpProposalExecutionResult.Fail(
                        429,
                        "blast_radius_cap_exceeded",
                        $"Executing this proposal would exceed the daily affected-record safety cap ({maxAffectedPerDay}/day).");
                }

                var rows = await db.McpActionProposals
                    .Where(p => p.Id == proposalId && p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc > now)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Status, McpProposalStatus.Executing)
                        .SetProperty(p => p.ConfirmedByUserKey, userKey)
                        .SetProperty(p => p.ConfirmedByUserName, userName)
                        .SetProperty(p => p.ConfirmedAtUtc, now)
                        .SetProperty(p => p.DateUpdatedUtc, now), ct);

                if (rows != 1)
                {
                    return McpProposalExecutionResult.Fail(409, "proposal_not_pending", notPendingMessage);
                }

                return null;
            });
            scope.Complete();
            return failure;
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<MerchelloStore?> ResolveProposalStoreAsync(Guid? proposalStoreId, CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return null;
        }

        if (proposalStoreId.HasValue && proposalStoreId.Value != Guid.Empty)
        {
            return await multiStoreService.GetStoreByIdAsync(proposalStoreId.Value, ct);
        }

        // Legacy / default-store proposals (StoreId == null) ALWAYS belong to the default store,
        // never to whichever store the caller happens to have selected in ambient storeContext.
        return await multiStoreService.GetDefaultStoreAsync(ct);
    }

    private async Task MarkExpiredIfPendingAsync(Guid proposalId, DateTime now, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
            await db.McpActionProposals
                .Where(p => p.Id == proposalId && p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, McpProposalStatus.Expired)
                    .SetProperty(p => p.DateUpdatedUtc, now), ct));
        scope.Complete();
    }

    private async Task FinalizeProposalAsync(
        Guid proposalId,
        McpProposalStatus finalStatus,
        DateTime? executedAtUtc,
        string? resultJson,
        string? errorCode,
        DateTime updatedAtUtc,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
            await db.McpActionProposals
                .Where(p => p.Id == proposalId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, finalStatus)
                    .SetProperty(p => p.ExecutedAtUtc, executedAtUtc)
                    .SetProperty(p => p.ResultJson, resultJson)
                    .SetProperty(p => p.ErrorCode, errorCode)
                    .SetProperty(p => p.DateUpdatedUtc, updatedAtUtc), ct));
        scope.Complete();
    }

    /// <summary>
    /// Puts the change list built from the payload in place of whatever the handler wrote.
    /// </summary>
    private async Task<(McpProposalPreview? Preview, string? Error)> BuildReviewedPreviewAsync(
        IMcpProposalHandler handler,
        McpStagedProposalData staged,
        CancellationToken ct)
    {
        using var payload = JsonDocument.Parse(staged.PayloadJson);
        var state = await handler.ReadCurrentStateAsync(payload.RootElement, ct);
        if (state == null)
        {
            return (null, $"Action kind '{handler.ActionKind}' cannot list its changes for review, so it cannot be staged.");
        }

        var (changes, problem) = await BuildChangesAsync(handler.ActionKind, payload.RootElement, state, ct);
        if (problem != null)
        {
            return (null, problem);
        }

        if (changes.Count == 0)
        {
            return (null, "Nothing would change: every value sent is already the current value.");
        }

        var hidden = changes.FirstOrDefault(c => McpOutputFilter.RedactSecrets(c.NewValue) != (c.NewValue ?? string.Empty));
        if (hidden != null)
        {
            return (null, $"The new value of {hidden.Field} looks like a secret. It would be hidden from the reviewer, so it cannot be staged.");
        }

        var preview = new McpProposalPreview
        {
            FormatVersion = McpProposalPreview.CurrentFormatVersion,
            Changes = changes,
            Warnings = [.. staged.Preview.Warnings],
            Skipped = staged.Preview.Skipped,
            AffectedCount = staged.Preview.AffectedCount,
            Metadata = staged.Preview.Metadata
        };
        if (await FindEarlierAttemptAsync(preview, ct) is { } earlierAttempt)
        {
            preview.Warnings.Insert(0, earlierAttempt);
        }

        return (preview, null);
    }

    /// <summary>
    /// Builds the change list again and returns a message when it differs from the one that was reviewed, or else the
    /// current values it was checked against.
    /// </summary>
    private async Task<(McpProposalState? State, string? Message)> FindStaleChangeAsync(
        IMcpProposalHandler handler,
        McpActionProposal proposal,
        JsonElement payload,
        CancellationToken ct)
    {
        const string freshPreview = "Ask your AI assistant for a fresh preview.";
        var state = await handler.ReadCurrentStateAsync(payload, ct);
        if (state == null)
        {
            return (null, $"Store data changed after this proposal was staged. {freshPreview}");
        }

        var (fresh, problem) = await BuildChangesAsync(handler.ActionKind, payload, state, ct);
        if (problem != null)
        {
            return (null, $"{problem} Nothing was applied. {freshPreview}");
        }

        var freshPreviewJson = McpOutputFilter.RedactSecrets(
            JsonSerializer.Serialize(new McpProposalPreview { Changes = fresh }, JsonOptions));
        var comparable = DeserializePreview(freshPreviewJson)?.Changes ?? [];
        var shown = DeserializePreview(proposal.PreviewJson)?.Changes ?? [];

        var outdated = McpProposalChangeListBuilder.FindOutdated(shown, comparable);
        if (outdated.Count == 0)
        {
            return (state, null);
        }

        var fields = string.Join(", ", outdated.Take(5).Select(c => $"{McpProposalText.OneLine(c.Entity, McpProposalText.MaxQuoteLength)}: {McpProposalText.OneLine(c.Field, McpProposalText.MaxQuoteLength)}"));
        var more = outdated.Count > 5 ? $" and {outdated.Count - 5} more" : string.Empty;
        return (null,
            $"Store data changed after this proposal was staged, so the preview is no longer right ({fields}{more}). " +
            $"Nothing was applied. {freshPreview}");
    }

    /// <summary>
    /// The complete list of changes, or what is wrong when the proposal names a record that cannot be used or has a
    /// value that cannot be stored as it is shown.
    /// </summary>
    private async Task<(List<McpProposalChangeItem> Changes, string? Problem)> BuildChangesAsync(
        McpActionKind actionKind,
        JsonElement payload,
        McpProposalState state,
        CancellationToken ct)
    {
        var values = JsonObject.Create(payload) ?? [];
        var records = await new McpProposalRecordFinder(efCoreScopeProvider, storeContext, multiStoreService, entityService)
            .FindAsync([values, state.Current], ct);
        var problem = McpProposalReferenceChecker.FindProblem(values, state, records, umbracoAvailable: entityService != null)
                      ?? McpProposalValueChecker.FindProblem(actionKind, values, state, await ReadModelAsync());
        if (problem != null)
        {
            return ([], problem);
        }

        var names = records
            .Where(r => !string.IsNullOrWhiteSpace(r.Value.Name))
            .ToDictionary(r => r.Key.ToString("D"), r => r.Value.Name!, StringComparer.OrdinalIgnoreCase);
        return (McpProposalChangeListBuilder.Build(values, state, names), null);
    }

    private async Task<IModel> ReadModelAsync()
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var model = await scope.ExecuteWithContextAsync(db => Task.FromResult(db.Model));
        scope.Complete();
        return model;
    }

    private const string OutdatedFormatMessage =
        "This proposal was staged by an earlier Merchello version, whose preview did not list every change. " +
        "Nothing was applied. Ask your AI assistant for a fresh preview.";

    private static bool RequiresRestaging(McpActionProposal proposal) =>
        proposal.Status == McpProposalStatus.Pending &&
        (DeserializePreview(proposal.PreviewJson)?.FormatVersion ?? 0) != McpProposalPreview.CurrentFormatVersion;

    private static McpProposalPreview? DeserializePreview(string? previewJson)
    {
        if (string.IsNullOrWhiteSpace(previewJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<McpProposalPreview>(previewJson, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the "started" audit entry. When that fails nothing is applied and the proposal ends as failed.
    /// </summary>
    private async Task<McpProposalExecutionResult?> RecordStartOrFailAsync(
        McpActionProposal proposal,
        Guid userKey,
        string userName,
        string description)
    {
        var recorded = await auditService.TryRecordAsync(
            CreateLifecycleAudit(proposal, userKey, userName, AuditAction.Custom, description, null),
            CancellationToken.None);
        if (recorded)
        {
            return null;
        }

        const string message = "The audit entry could not be saved, so nothing was applied. Ask your AI assistant for a fresh preview and try again.";
        await FinalizeProposalAsync(
            proposal.Id,
            McpProposalStatus.Failed,
            null,
            JsonSerializer.Serialize(new { error = message }, JsonOptions),
            "audit_unavailable",
            DateTime.UtcNow,
            CancellationToken.None);
        return McpProposalExecutionResult.Fail(
            500,
            "audit_unavailable",
            message,
            await GetProposalAsync(proposal.Id, CancellationToken.None));
    }

    /// <summary>
    /// Ends a proposal that failed while it was applied. The person, the proposal and the audit entry all get every
    /// error, and what was saved and what was not.
    /// </summary>
    private async Task<McpProposalExecutionResult> FailApplyingAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        int statusCode,
        string errorCode,
        string auditDescription,
        string message,
        bool isCertain,
        string? exceptionMessage = null)
    {
        var progress = context.Progress.Describe(isCertain);
        var recorded = $"{exceptionMessage ?? message}\n{progress}";
        await FinalizeProposalAsync(
            proposal.Id,
            McpProposalStatus.Failed,
            null,
            McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(new { error = recorded }, JsonOptions)),
            errorCode,
            DateTime.UtcNow,
            CancellationToken.None);
        await RecordLifecycleAuditAsync(proposal, context.UserKey, context.UserName, AuditAction.Custom, auditDescription, recorded, CancellationToken.None);
        return McpProposalExecutionResult.Fail(
            statusCode,
            errorCode,
            $"{message}\n{progress}",
            await GetProposalAsync(proposal.Id, CancellationToken.None));
    }

    /// <summary>
    /// The request was cancelled before the handler started anything, so the proposal can be approved again.
    /// </summary>
    private async Task<McpProposalExecutionResult> ReturnToPendingAsync(McpActionProposal proposal, McpProposalExecuteContext context)
    {
        var message = $"The request was cancelled before anything started. {context.Progress.NothingSavedText} The proposal can be approved again.";
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
                await db.McpActionProposals
                    .Where(p => p.Id == proposal.Id && p.Status == McpProposalStatus.Executing)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Status, McpProposalStatus.Pending)
                        .SetProperty(p => p.ConfirmedByUserKey, (Guid?)null)
                        .SetProperty(p => p.ConfirmedByUserName, (string?)null)
                        .SetProperty(p => p.ConfirmedAtUtc, (DateTime?)null)
                        .SetProperty(p => p.DateUpdatedUtc, DateTime.UtcNow), CancellationToken.None));
            scope.Complete();
        }

        await RecordLifecycleAuditAsync(proposal, context.UserKey, context.UserName, AuditAction.Custom, "mcp.proposal.returned_to_pending", message, CancellationToken.None);
        return McpProposalExecutionResult.Fail(
            409,
            McpProposalErrorCodes.ExecutionCancelled,
            message,
            await GetProposalAsync(proposal.Id, CancellationToken.None));
    }

    private static string JoinErrors(IEnumerable<ResultMessage> messages, string fallback)
    {
        var errors = messages
            .Where(m => m.ResultMessageType == ResultMessageType.Error && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => McpProposalText.OneLine(m.Message, McpProposalText.MaxMessageLength))
            .Distinct()
            .ToList();
        return errors.Count > 0 ? string.Join('\n', errors) : fallback;
    }

    /// <summary>
    /// Warns when an earlier proposal that would create the same records stopped halfway: they may already exist.
    /// </summary>
    private async Task<string?> FindEarlierAttemptAsync(McpProposalPreview preview, CancellationToken ct)
    {
        const int maxProposals = 50;
        var newRecords = CreatedRecords(preview);
        if (newRecords.Count == 0)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var attempts = await scope.ExecuteWithContextAsync(async db =>
            await db.McpActionProposals
                .AsNoTracking()
                .ApplyStoreScope(storeContext, p => p.StoreId)
                .Where(p => p.Status == McpProposalStatus.Executing ||
                            (p.Status == McpProposalStatus.Failed && McpProposalErrorCodes.MayBePartlySaved.Contains(p.ErrorCode!)))
                .OrderByDescending(p => p.DateCreatedUtc)
                .Take(maxProposals)
                .Select(p => new { p.Title, p.PreviewJson, Date = p.ConfirmedAtUtc ?? p.DateUpdatedUtc })
                .ToListAsync(ct));
        scope.Complete();

        foreach (var attempt in attempts)
        {
            var same = CreatedRecords(DeserializePreview(attempt.PreviewJson));
            same.IntersectWith(newRecords);
            if (same.Count > 0)
            {
                return $"An earlier proposal of {attempt.Date:yyyy-MM-dd HH:mm} UTC, called {McpProposalText.Quote(attempt.Title)}, stopped halfway and may already have created: " +
                       $"{McpProposalText.QuoteAll(same, 5)}. " +
                       "Applying this one could create the same records a second time. Check first whether they exist.";
            }
        }

        return null;
    }

    private static HashSet<string> CreatedRecords(McpProposalPreview? preview) =>
        (preview?.Changes ?? [])
        .Where(c => c.Operation == "create" && !string.IsNullOrWhiteSpace(c.Entity))
        .Select(c => c.Entity)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private Task RecordLifecycleAuditAsync(
        McpActionProposal proposal,
        Guid userKey,
        string userName,
        AuditAction action,
        string description,
        string? errorMessage,
        CancellationToken ct) =>
        auditService.RecordAsync(
            CreateLifecycleAudit(proposal, userKey, userName, action, description, errorMessage),
            ct);

    private static RecordMcpAuditParameters CreateLifecycleAudit(
        McpActionProposal proposal,
        Guid userKey,
        string userName,
        AuditAction action,
        string description,
        string? errorMessage)
    {
        var extended = new Dictionary<string, object>
        {
            ["actionKind"] = proposal.ActionKind.ToString(),
            ["mode"] = proposal.Mode.ToString(),
            ["affectedCount"] = proposal.AffectedCount
        };
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            extended["error"] = McpOutputFilter.RedactSecrets(errorMessage);
        }

        return new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = proposal.Id,
            EntityReference = proposal.ActionKind.ToString(),
            Action = action,
            ActionDescription = description,
            UserId = userKey,
            UserName = userName,
            ExtendedData = extended
        };
    }

    private static McpProposalListItemDto MapToListItemDto(McpActionProposal entity, DateTime now)
    {
        var effectiveStatus = entity.Status == McpProposalStatus.Pending && entity.ExpiresAtUtc <= now
            ? McpProposalStatus.Expired
            : entity.Status;

        var (label, cssClass) = GetStatusPresentation(effectiveStatus);

        return new McpProposalListItemDto
        {
            Id = entity.Id,
            ActionKind = entity.ActionKind.ToString(),
            Mode = entity.Mode.ToString(),
            Status = effectiveStatus.ToString(),
            StatusLabel = label,
            StatusCssClass = cssClass,
            Title = entity.Title,
            Summary = entity.Summary,
            AffectedCount = entity.AffectedCount,
            RequiresTypedConfirm = entity.RequiresTypedConfirm,
            ConfirmationPhrase = entity.ConfirmationPhrase,
            ReviewPath = entity.ReviewPath,
            CredentialKind = entity.CredentialKind,
            CreatedByUserName = entity.CreatedByUserName,
            ConfirmedByUserName = entity.ConfirmedByUserName,
            ExpiresAtUtc = entity.ExpiresAtUtc,
            IsExpired = effectiveStatus == McpProposalStatus.Expired,
            DateCreatedUtc = entity.DateCreatedUtc,
            ExecutedAtUtc = entity.ExecutedAtUtc,
            RequiredPermissions = DeserializeStringList(entity.RequiredPermissionsJson)
        };
    }

    private static McpProposalDetailDto MapToDetailDto(
        McpActionProposal entity,
        DateTime now,
        MerchelloStore? targetStore = null)
    {
        var baseItem = MapToListItemDto(entity, now);
        var preview = DeserializePreview(entity.PreviewJson);

        return new McpProposalDetailDto
        {
            Id = baseItem.Id,
            StoreId = targetStore?.Id ?? entity.StoreId,
            StoreKey = targetStore?.StoreKey,
            StoreDisplayName = targetStore?.DisplayName,
            ActionKind = baseItem.ActionKind,
            Mode = baseItem.Mode,
            Status = baseItem.Status,
            StatusLabel = baseItem.StatusLabel,
            StatusCssClass = baseItem.StatusCssClass,
            Title = baseItem.Title,
            Summary = baseItem.Summary,
            AffectedCount = baseItem.AffectedCount,
            RequiresTypedConfirm = baseItem.RequiresTypedConfirm,
            ConfirmationPhrase = baseItem.ConfirmationPhrase,
            ReviewPath = baseItem.ReviewPath,
            CredentialKind = baseItem.CredentialKind,
            CreatedByUserName = baseItem.CreatedByUserName,
            ConfirmedByUserName = baseItem.ConfirmedByUserName,
            ExpiresAtUtc = baseItem.ExpiresAtUtc,
            IsExpired = baseItem.IsExpired,
            DateCreatedUtc = baseItem.DateCreatedUtc,
            ExecutedAtUtc = baseItem.ExecutedAtUtc,
            Preview = preview,
            RequiresRestaging = RequiresRestaging(entity),
            TargetIds = DeserializeStringList(entity.TargetIdsJson),
            RequiredPermissions = DeserializeStringList(entity.RequiredPermissionsJson),
            ResultJson = entity.ResultJson,
            ErrorCode = entity.ErrorCode,
            ConfirmedAtUtc = entity.ConfirmedAtUtc,
            DateUpdatedUtc = entity.DateUpdatedUtc
        };
    }

    private static (string Label, string CssClass) GetStatusPresentation(McpProposalStatus status) =>
        status switch
        {
            McpProposalStatus.Pending => ("Pending review", "warning"),
            McpProposalStatus.Executing => ("Applying", "default"),
            McpProposalStatus.Executed => ("Applied", "positive"),
            McpProposalStatus.Cancelled => ("Cancelled", "default"),
            McpProposalStatus.Expired => ("Expired", "default"),
            McpProposalStatus.Failed => ("Failed", "danger"),
            _ => (status.ToString(), "default")
        };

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
