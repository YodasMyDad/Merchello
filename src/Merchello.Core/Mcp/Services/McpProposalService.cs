using System.Text.Json;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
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
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<McpActionKind, IMcpProposalHandler> _handlersByKind =
        handlers.ToDictionary(h => h.ActionKind);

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
        var isCopilot = string.Equals(context.CredentialKind, "copilot", StringComparison.OrdinalIgnoreCase);

        // Layer 9: Double kill-switch check
        if (!opts.AllowEnable || (!isCopilot && (!runtime.Mcp.Enabled || !runtime.Mcp.AllowWriteProposals)))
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

        var stageResult = await handler.StageAsync(context, arguments, ct);
        if (!stageResult.Success || stageResult.ResultObject == null)
        {
            foreach (var msg in stageResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to stage action proposal.");
            }

            return result;
        }

        var staged = stageResult.ResultObject;
        var affectedCount = Math.Max(0, staged.Preview.AffectedCount);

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
            : (requiresTypedConfirm ? handler.BuildConfirmationPhrase(staged.Preview)?.Trim().ToUpperInvariant() : null);

        var ttlMinutes = Math.Max(1, opts.ProposalTtlMinutes);
        var now = DateTime.UtcNow;
        var previewJson = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(staged.Preview, JsonOptions));

        var proposal = proposalFactory.Create(new CreateMcpActionProposalParameters
        {
            StoreId = storeContext?.GetStampStoreId(),
            ActionKind = actionKind,
            Mode = staged.Mode,
            Title = staged.Title.Trim(),
            Summary = staged.Summary.Trim(),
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

        result.ResultObject = MapToDetailDto(proposal, now);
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

        var targetStore = await ResolveProposalStoreAsync(proposal.StoreId, ct);
        if (targetStore != null && !permissionEvaluator.HasStoreAccess(currentUser, targetStore))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                $"Your Umbraco user group does not have access to store '{targetStore.DisplayName}'.");
        }

        // Enter the proposal's owning store scope BEFORE evaluating per-store kill-switches and handlers
        using var proposalStoreScope = targetStore != null && storeContext != null
            ? storeContext.BeginScope(targetStore.Id, targetStore.StoreKey, targetStore.IsDefault)
            : null;

        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var isCopilot = string.Equals(proposal.CredentialKind, "copilot", StringComparison.OrdinalIgnoreCase);

        // Layer 9: Kill-switch takes effect immediately even for pending proposals
        if (!opts.AllowEnable || (!isCopilot && (!runtime.Mcp.Enabled || !runtime.Mcp.AllowWriteProposals)))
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

        // Layer 8: Live Backoffice RBAC re-check for EVERY required permission + store access
        var requiredPermissions = DeserializeStringList(proposal.RequiredPermissionsJson);
        if (!permissionEvaluator.HasSectionAccess(currentUser) ||
            (requiredPermissions.Count > 0 && !permissionEvaluator.HasAllPermissions(currentUser, requiredPermissions)))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                "Your Umbraco user group lacks one or more required Merchello permissions to apply this proposal.");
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

        // Layer 9: Velocity & daily blast-radius caps
        var capError = await CheckVelocityCapsAsync(proposal.AffectedCount, opts, now, ct);
        if (capError != null)
        {
            return capError;
        }

        if (!_handlersByKind.TryGetValue(proposal.ActionKind, out var handler))
        {
            return McpProposalExecutionResult.Fail(400, "unsupported_action", $"No handler registered for '{proposal.ActionKind}'.");
        }

        // Layer 6: Recompute SnapshotHash for optimistic concurrency
        var targetIds = DeserializeStringList(proposal.TargetIdsJson);
        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
        var currentSnapshotHash = await handler.ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);
        if (!McpCryptoHelper.FixedTimeEquals(currentSnapshotHash, proposal.SnapshotHash))
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_stale",
                "Store data changed after this proposal was staged. Ask your AI assistant for a fresh preview.",
                MapToDetailDto(proposal, now));
        }

        // Layer 7: Atomic CAS transition Pending -> Executing (identical on SQLite & SQL Server)
        var userName = !string.IsNullOrWhiteSpace(currentUser.Username)
            ? currentUser.Username
            : (currentUser.Name ?? currentUser.Key.ToString("N"));

        var acquired = await TryTransitionPendingToExecutingAsync(proposalId, currentUser.Key, userName, now, ct);
        if (!acquired)
        {
            return McpProposalExecutionResult.Fail(
                409,
                "proposal_not_pending",
                "Proposal was already executed, cancelled, or expired by another request.");
        }

        var execContext = new McpProposalExecuteContext
        {
            UserKey = currentUser.Key,
            UserName = userName,
            BaseUrl = baseUrl,
            CurrentUser = currentUser
        };

        try
        {
            var execResult = await handler.ExecuteAsync(proposal, execContext, ct);
            var completedAt = DateTime.UtcNow;

            if (!execResult.Success)
            {
                var errorMessage = execResult.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? "Proposal execution failed.";
                var redactedErrorJson = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(new { error = errorMessage }, JsonOptions));

                await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, redactedErrorJson, "execution_failed", completedAt, CancellationToken.None);
                await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Custom, "mcp.proposal.failed", errorMessage, CancellationToken.None);

                var failedDto = await GetProposalAsync(proposalId, CancellationToken.None);
                return McpProposalExecutionResult.Fail(400, "execution_failed", errorMessage, failedDto);
            }

            var resultJson = McpOutputFilter.RedactSecrets(
                JsonSerializer.Serialize(execResult.ResultObject ?? new { applied = true }, JsonOptions));

            await FinalizeProposalAsync(proposalId, McpProposalStatus.Executed, completedAt, resultJson, null, completedAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Completed, "mcp.proposal.executed", null, CancellationToken.None);

            var executedDto = await GetProposalAsync(proposalId, CancellationToken.None);
            return McpProposalExecutionResult.Ok(executedDto!, execResult.ResultObject);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("MCP proposal {ProposalId} ({ActionKind}) execution was cancelled before completion.", proposalId, proposal.ActionKind);
            var cancelledAt = DateTime.UtcNow;
            var cancelledJson = JsonSerializer.Serialize(new { error = "Proposal execution was cancelled." }, JsonOptions);
            await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, cancelledJson, "execution_cancelled", cancelledAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Custom, "mcp.proposal.cancelled", "Execution cancelled.", CancellationToken.None);

            var cancelledDto = await GetProposalAsync(proposalId, CancellationToken.None);
            return McpProposalExecutionResult.Fail(409, "execution_cancelled", "Proposal execution was cancelled before completion.", cancelledDto);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure executing MCP proposal {ProposalId} ({ActionKind}).", proposalId, proposal.ActionKind);
            var failedAt = DateTime.UtcNow;
            var redactedErr = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions));
            await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, redactedErr, "execution_exception", failedAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Custom, "mcp.proposal.failed", ex.Message, CancellationToken.None);

            var failedDto = await GetProposalAsync(proposalId, CancellationToken.None);
            return McpProposalExecutionResult.Fail(500, "execution_exception", "An unexpected error occurred while applying the proposal.", failedDto);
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

        var cancelStore = await ResolveProposalStoreAsync(proposal.StoreId, ct);
        if (cancelStore != null && !permissionEvaluator.HasStoreAccess(currentUser, cancelStore))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                $"Your Umbraco user group does not have access to store '{cancelStore.DisplayName}'.");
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

        var handoffStore = await ResolveProposalStoreAsync(proposal.StoreId, ct);
        if (handoffStore != null && !permissionEvaluator.HasStoreAccess(currentUser, handoffStore))
        {
            return McpProposalExecutionResult.Fail(
                403,
                "forbidden",
                $"Your Umbraco user group does not have access to store '{handoffStore.DisplayName}'.");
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
        var isCopilot = string.Equals(proposal.CredentialKind, "copilot", StringComparison.OrdinalIgnoreCase);
        if (!opts.AllowEnable || (!isCopilot && (!runtime.Mcp.Enabled || !runtime.Mcp.AllowWriteProposals)))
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

        // Layer 9: Velocity & daily blast-radius caps (also enforced for provider handoffs)
        var capError = await CheckVelocityCapsAsync(proposal.AffectedCount, opts, now, ct);
        if (capError != null)
        {
            return capError;
        }

        if (!_handlersByKind.TryGetValue(McpActionKind.ProviderHandoff, out var handler) ||
            handler is not IMcpProviderHandoffCompleter completer)
        {
            return McpProposalExecutionResult.Fail(400, "handler_unavailable", "Provider handoff completer is not registered.");
        }

        var targetIds = DeserializeStringList(proposal.TargetIdsJson);
        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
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

        var acquired = await TryTransitionPendingToExecutingAsync(proposalId, currentUser.Key, userName, now, ct);
        if (!acquired)
        {
            return McpProposalExecutionResult.Fail(409, "proposal_not_pending", "Provider handoff was already completed or cancelled.");
        }

        var execContext = new McpProposalExecuteContext
        {
            UserKey = currentUser.Key,
            UserName = userName,
            BaseUrl = baseUrl,
            CurrentUser = currentUser
        };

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
                var err = saveResult.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? "Failed to save provider configuration.";
                var redactedErr = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(new { error = err }, JsonOptions));
                await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, redactedErr, "handoff_failed", completedAt, CancellationToken.None);
                await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Custom, "mcp.proposal.handoff_failed", err, CancellationToken.None);
                return McpProposalExecutionResult.Fail(400, "handoff_failed", err, await GetProposalAsync(proposalId, CancellationToken.None));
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
            var cancelledAt = DateTime.UtcNow;
            var cancelledJson = JsonSerializer.Serialize(new { error = "Provider handoff was cancelled." }, JsonOptions);
            await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, cancelledJson, "handoff_cancelled", cancelledAt, CancellationToken.None);
            await RecordLifecycleAuditAsync(proposal, currentUser.Key, userName, AuditAction.Custom, "mcp.proposal.handoff_cancelled", "Handoff cancelled.", CancellationToken.None);
            return McpProposalExecutionResult.Fail(409, "handoff_cancelled", "Provider handoff was cancelled before completion.", await GetProposalAsync(proposalId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure completing provider handoff proposal {ProposalId}.", proposalId);
            var failedAt = DateTime.UtcNow;
            var safeErr = McpOutputFilter.RedactSecrets(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions));
            await FinalizeProposalAsync(proposalId, McpProposalStatus.Failed, null, safeErr, "handoff_exception", failedAt, CancellationToken.None);
            return McpProposalExecutionResult.Fail(500, "handoff_exception", "An unexpected error occurred saving provider credentials.", await GetProposalAsync(proposalId, CancellationToken.None));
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

        return MapToDetailDto(entity, DateTime.UtcNow);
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
        // cross-store ?mcpProposal= deep links open cleanly for authorized users while blocking unauthorized stores.
        var targetStore = await ResolveProposalStoreAsync(entity.StoreId, ct);
        if (targetStore != null)
        {
            if (!permissionEvaluator.HasStoreAccess(currentUser, targetStore))
            {
                return null;
            }
        }
        else if (!entity.StoreId.MatchesStoreScope(storeContext))
        {
            return null;
        }

        if (!CanUserReadProposalPermissions(entity.RequiredPermissionsJson, currentUser))
        {
            return null;
        }

        return MapToDetailDto(entity, DateTime.UtcNow);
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

    private async Task<bool> TryTransitionPendingToExecutingAsync(
        Guid proposalId,
        Guid userKey,
        string userName,
        DateTime now,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var rows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.McpActionProposals
                .Where(p => p.Id == proposalId && p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, McpProposalStatus.Executing)
                    .SetProperty(p => p.ConfirmedByUserKey, userKey)
                    .SetProperty(p => p.ConfirmedByUserName, userName)
                    .SetProperty(p => p.ConfirmedAtUtc, now)
                    .SetProperty(p => p.DateUpdatedUtc, now), ct));
        scope.Complete();
        return rows == 1;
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

    private async Task<McpProposalExecutionResult?> CheckVelocityCapsAsync(
        int proposalAffectedCount,
        McpOptions opts,
        DateTime now,
        CancellationToken ct)
    {
        var oneHourAgo = now.AddHours(-1);
        var oneDayAgo = now.AddHours(-24);
        var maxExecutionsPerHour = Math.Max(1, opts.MaxExecutionsPerHour);
        var maxAffectedPerDay = Math.Max(1, opts.MaxAffectedRecordsPerDay);

        using var scope = efCoreScopeProvider.CreateScope();
        var (hourlyExecutions, dailyAffected) = await scope.ExecuteWithContextAsync(async db =>
        {
            var storeProposals = db.McpActionProposals
                .AsNoTracking()
                .ApplyStoreScope(storeContext, p => p.StoreId);

            var hourly = await storeProposals
                .CountAsync(p => (p.Status == McpProposalStatus.Executed &&
                                  p.ExecutedAtUtc != null &&
                                  p.ExecutedAtUtc >= oneHourAgo) ||
                                 (p.Status == McpProposalStatus.Executing &&
                                  (p.ConfirmedAtUtc ?? p.DateUpdatedUtc) >= oneHourAgo), ct);

            var dailyRows = await storeProposals
                .Where(p => (p.Status == McpProposalStatus.Executed &&
                             p.ExecutedAtUtc != null &&
                             p.ExecutedAtUtc >= oneDayAgo) ||
                            (p.Status == McpProposalStatus.Executing &&
                             (p.ConfirmedAtUtc ?? p.DateUpdatedUtc) >= oneDayAgo))
                .Select(p => p.AffectedCount)
                .ToListAsync(ct);

            return (hourly, dailyRows.Sum());
        });
        scope.Complete();

        if (hourlyExecutions >= maxExecutionsPerHour)
        {
            return McpProposalExecutionResult.Fail(
                429,
                "velocity_cap_exceeded",
                $"Hourly proposal execution cap ({maxExecutionsPerHour}/hour) reached. Try again later.");
        }

        if (dailyAffected + Math.Max(0, proposalAffectedCount) > maxAffectedPerDay)
        {
            return McpProposalExecutionResult.Fail(
                429,
                "blast_radius_cap_exceeded",
                $"Executing this proposal would exceed the daily affected-record safety cap ({maxAffectedPerDay}/day).");
        }

        return null;
    }

    private Task RecordLifecycleAuditAsync(
        McpActionProposal proposal,
        Guid userKey,
        string userName,
        AuditAction action,
        string description,
        string? errorMessage,
        CancellationToken ct)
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

        return auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = proposal.Id,
            EntityReference = proposal.ActionKind.ToString(),
            Action = action,
            ActionDescription = description,
            UserId = userKey,
            UserName = userName,
            ExtendedData = extended
        }, ct);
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

    private static McpProposalDetailDto MapToDetailDto(McpActionProposal entity, DateTime now)
    {
        var baseItem = MapToListItemDto(entity, now);
        McpProposalPreview? preview = null;
        if (!string.IsNullOrWhiteSpace(entity.PreviewJson))
        {
            try
            {
                preview = JsonSerializer.Deserialize<McpProposalPreview>(entity.PreviewJson, JsonOptions);
            }
            catch (JsonException)
            {
                preview = null;
            }
        }

        return new McpProposalDetailDto
        {
            Id = baseItem.Id,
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
