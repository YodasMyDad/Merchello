using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Web.Common.Security;

namespace Merchello.Services;

/// <summary>
/// Manages signed single-use account activation invitations for migrated and unlinked customers.
/// Allows verified invite holders to create an Umbraco Member account and claim their existing
/// <see cref="Customer"/> record and order history without weakening <see cref="ICustomerService.HasCustomerHistoryAsync"/>.
/// </summary>
public class CustomerAccountActivationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMemberManager memberManager,
    IMemberSignInManager memberSignInManager,
    IMemberGroupService memberGroupService,
    ICustomerSegmentService segmentService,
    IMerchelloNotificationPublisher notificationPublisher,
    IDataProtectionProvider dataProtectionProvider,
    AuditTrailEntryFactory auditTrailEntryFactory,
    IOptions<MerchelloSettings> settings,
    ILogger<CustomerAccountActivationService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IEmailConfigurationService? emailConfigurationService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IOptions<AuditTrailOptions>? auditTrailOptions = null,
    IMemberSaveScope? memberSaveScope = null) : ICustomerAccountActivationService
{
    public const string ProtectorPurpose = "Merchello.CustomerAccountActivation.v1";
    public const int MaxExplicitCustomerBatchSize = 200;
    public const int MaxWaveBatchSize = 500;
    public const int DefaultExpiryDays = 7;
    public const int MinExpiryDays = 1;
    public const int MaxExpiryDays = 30;

    private static readonly SemaphoreSlim[] CustomerActivationLocks =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<AccountActivationSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        var nowUtc = DateTime.UtcNow;
        var (websiteUrl, hasEnabledTemplate) = await ResolveStoreEmailReadinessAsync(ct);
        var scopedCustomerIds = await ResolveRestrictedStoreCustomerIdsAsync(ct);

        List<CustomerActivationProjection> rows;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rows = await scope.ExecuteWithContextAsync(async db =>
            {
                if (scopedCustomerIds == null)
                {
                    return await db.Customers
                        .AsNoTracking()
                        .Where(c => !c.IsAnonymized)
                        .Select(c => new CustomerActivationProjection(c.Id, c.Email, c.MemberKey, c.ExtendedData))
                        .ToListAsync(ct);
                }

                if (scopedCustomerIds.Count == 0)
                {
                    return [];
                }

                var collected = new List<CustomerActivationProjection>();
                foreach (var chunk in scopedCustomerIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Customers
                        .AsNoTracking()
                        .Where(c => !c.IsAnonymized && chunkIds.Contains(c.Id))
                        .Select(c => new CustomerActivationProjection(c.Id, c.Email, c.MemberKey, c.ExtendedData))
                        .ToListAsync(ct);
                    collected.AddRange(batch);
                }

                return collected;
            });
            scope.Complete();
        }

        var linkedCount = 0;
        var eligibleCount = 0;
        var invitedPendingCount = 0;

        foreach (var row in rows)
        {
            if (row.MemberKey.HasValue)
            {
                linkedCount++;
                continue;
            }

            if (!IsInvitableEmail(row.Email, row.ExtendedData))
            {
                continue;
            }

            eligibleCount++;
            if (HasActiveUnexpiredInvite(row.ExtendedData, nowUtc))
            {
                invitedPendingCount++;
            }
        }

        return new AccountActivationSummaryDto
        {
            UnlinkedEligibleCount = eligibleCount,
            InvitedPendingCount = invitedPendingCount,
            LinkedMemberCount = linkedCount,
            HasEnabledEmailTemplate = hasEnabledTemplate,
            HasStoreWebsiteUrl = IsAbsoluteHttpUrl(websiteUrl)
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<AccountActivationInviteResultDto>> SendInvitesAsync(
        SendAccountActivationInvitesParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var crudResult = new CrudResult<AccountActivationInviteResultDto>();

        var explicitIds = (parameters.CustomerIds ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (storeContext?.IsAllStoresScope == true)
        {
            crudResult.AddErrorMessage("Select a specific store before sending customer account activation invitations.");
            return crudResult;
        }

        if (explicitIds.Count > MaxExplicitCustomerBatchSize)
        {
            crudResult.AddErrorMessage($"Account activation invites are limited to {MaxExplicitCustomerBatchSize} explicitly selected customers per request.");
            return crudResult;
        }

        var expiryDays = Math.Clamp(parameters.ExpiryDays <= 0 ? DefaultExpiryDays : parameters.ExpiryDays, MinExpiryDays, MaxExpiryDays);
        var waveCap = Math.Clamp(parameters.MaxBatchSize <= 0 ? MaxWaveBatchSize : parameters.MaxBatchSize, 1, MaxWaveBatchSize);
        var (websiteUrl, hasEnabledTemplate) = await ResolveStoreEmailReadinessAsync(ct);
        if (explicitIds.Count == 0 && !hasEnabledTemplate)
        {
            crudResult.AddErrorMessage("Enable the Customer Account Activation email template under Merchello > Emails before sending a bulk activation wave.");
            return crudResult;
        }

        var stampStoreId = storeContext?.GetStampStoreId();
        var scopedCustomerIds = await ResolveRestrictedStoreCustomerIdsAsync(ct);

        HashSet<Guid>? segmentCustomerIds = null;
        if (explicitIds.Count == 0 && parameters.SegmentId is { } segmentId && segmentId != Guid.Empty)
        {
            var segment = await segmentService.GetByIdAsync(segmentId, ct);
            if (segment == null)
            {
                crudResult.AddErrorMessage("Customer segment was not found.");
                return crudResult;
            }

            var memberIds = await segmentService.GetAllMatchingCustomerIdsAsync(segmentId, ct);
            segmentCustomerIds = memberIds.ToHashSet();
        }

        var summary = new AccountActivationInviteResultDto
        {
            HasEnabledEmailTemplate = hasEnabledTemplate,
            EmailTemplateWarning = hasEnabledTemplate
                ? null
                : "No enabled 'customer.account_activation' email configuration was found in Settings > Emails. Invitations were generated and published, but enable the Customer Account Activation email template so shoppers receive the link."
        };

        List<Customer> candidateCustomers;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            candidateCustomers = await readScope.ExecuteWithContextAsync(async db =>
            {
                if (explicitIds.Count > 0)
                {
                    var loaded = new List<Customer>();
                    foreach (var chunk in explicitIds.Chunk(500))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await db.Customers
                            .AsNoTracking()
                            .Where(c => chunkIds.Contains(c.Id))
                            .ToListAsync(ct);
                        loaded.AddRange(batch);
                    }

                    return loaded
                        .OrderBy(c => c.DateCreated)
                        .ThenBy(c => c.Id)
                        .ToList();
                }

                // Compute intersected ID filter (if segment and/or store scope restrict candidates) and chunk by 500 for SQLite parameter limits
                HashSet<Guid>? filterIds = null;
                if (segmentCustomerIds != null && scopedCustomerIds != null)
                {
                    filterIds = segmentCustomerIds.Intersect(scopedCustomerIds).ToHashSet();
                }
                else if (segmentCustomerIds != null)
                {
                    filterIds = segmentCustomerIds;
                }
                else if (scopedCustomerIds != null)
                {
                    filterIds = scopedCustomerIds;
                }

                if (filterIds != null)
                {
                    if (filterIds.Count == 0)
                    {
                        return [];
                    }

                    var loaded = new List<Customer>();
                    foreach (var chunk in filterIds.Chunk(500))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await db.Customers
                            .AsNoTracking()
                            .Where(c => !c.IsAnonymized && c.MemberKey == null && chunkIds.Contains(c.Id))
                            .ToListAsync(ct);
                        loaded.AddRange(batch);
                    }

                    return loaded
                        .OrderBy(c => c.DateCreated)
                        .ThenBy(c => c.Id)
                        .ToList();
                }

                return await db.Customers
                    .AsNoTracking()
                    .Where(c => !c.IsAnonymized && c.MemberKey == null)
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .ToListAsync(ct);
            });
            readScope.Complete();
        }

        if (explicitIds.Count > 0)
        {
            summary.TotalRequested = explicitIds.Count;
            var foundById = candidateCustomers.ToDictionary(c => c.Id);
            foreach (var missingId in explicitIds.Where(id => !foundById.ContainsKey(id)))
            {
                summary.FailedCount++;
                summary.Errors.Add($"Customer {missingId} was not found.");
            }
        }
        else
        {
            summary.TotalRequested = candidateCustomers.Count;
        }

        var nowUtc = DateTime.UtcNow;
        var eligibleToInvite = new List<Customer>();

        foreach (var customer in candidateCustomers)
        {
            if (scopedCustomerIds != null && !scopedCustomerIds.Contains(customer.Id))
            {
                summary.SkippedOutOfScopeCount++;
                continue;
            }

            if (customer.IsAnonymized)
            {
                summary.SkippedInvalidEmailCount++;
                continue;
            }

            if (customer.MemberKey.HasValue)
            {
                summary.SkippedAlreadyLinkedCount++;
                continue;
            }

            if (!IsInvitableEmail(customer.Email, customer.ExtendedData))
            {
                summary.SkippedInvalidEmailCount++;
                continue;
            }

            if (parameters.OnlyUninvited && HasActiveUnexpiredInvite(customer.ExtendedData, nowUtc))
            {
                summary.SkippedAlreadyInvitedCount++;
                continue;
            }

            // Skip if an Umbraco member already exists for this email (prevents sending unusable links)
            var existingMember = await memberManager.FindByEmailAsync(customer.Email.Trim());
            if (existingMember != null)
            {
                summary.SkippedAlreadyLinkedCount++;
                continue;
            }

            summary.EligibleCount++;
            if (eligibleToInvite.Count < waveCap)
            {
                eligibleToInvite.Add(customer);
            }
            else
            {
                summary.HasMoreEligible = true;
                // Stop scanning once we know another eligible wave exists so large catalogs avoid O(N) member lookups
                break;
            }
        }

        if (eligibleToInvite.Count == 0)
        {
            crudResult.ResultObject = summary;
            return crudResult;
        }

        var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        var expiresUtc = nowUtc.AddDays(expiryDays);
        var notificationsToPublish = new List<CustomerAccountActivationRequestedNotification>(eligibleToInvite.Count);
        var tokensByCustomerId = new Dictionary<Guid, (string NonceHash, string Token, string Url)>(eligibleToInvite.Count);

        foreach (var customer in eligibleToInvite)
        {
            var normalizedEmail = customer.Email.Trim().ToLowerInvariant();
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var nonceHash = ComputeSha256Hex(nonce);
            var payloadJson = JsonSerializer.Serialize(new ActivationTokenPayload(
                V: 1,
                Cid: customer.Id.ToString("D"),
                Em: normalizedEmail,
                N: nonce,
                Exp: expiresUtc.ToString("O", CultureInfo.InvariantCulture),
                Sid: stampStoreId?.ToString("D")));

            var signedToken = protector.Protect(payloadJson);
            var activationUrl = StoreUrlHelper.BuildStorefrontUrl(
                websiteUrl,
                $"/account/activate?token={Uri.EscapeDataString(signedToken)}");

            tokensByCustomerId[customer.Id] = (nonceHash, signedToken, activationUrl);
        }

        if (!IsAbsoluteHttpUrl(websiteUrl))
        {
            logger.LogWarning(
                "Store WebsiteUrl is blank or not an absolute HTTP(S) URL while sending {Count} account activation invite(s). Configure Store Settings > General > Website URL.",
                eligibleToInvite.Count);
        }

        // Persist NonceHash + invite timestamps BEFORE publishing email notifications so links work immediately.
        var targetIds = eligibleToInvite.Select(c => c.Id).ToList();
        var auditEnabled = auditTrailOptions?.Value.Enabled ?? true;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var trackedCustomers = new List<Customer>();
                foreach (var chunk in targetIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Customers
                        .Where(c => chunkIds.Contains(c.Id) && !c.IsAnonymized && c.MemberKey == null)
                        .ToListAsync(ct);
                    trackedCustomers.AddRange(batch);
                }

                foreach (var tracked in trackedCustomers)
                {
                    if (!tokensByCustomerId.TryGetValue(tracked.Id, out var issued))
                    {
                        continue;
                    }

                    tracked.ExtendedData[Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash] = issued.NonceHash;
                    tracked.ExtendedData[Constants.ExtendedDataKeys.CustomerAccountActivationInviteSentAtUtc] = nowUtc.ToString("O", CultureInfo.InvariantCulture);
                    tracked.ExtendedData[Constants.ExtendedDataKeys.CustomerAccountActivationInviteExpiresAtUtc] = expiresUtc.ToString("O", CultureInfo.InvariantCulture);
                    tracked.DateUpdated = nowUtc;
                    db.Entry(tracked).Property(c => c.ExtendedData).IsModified = true;

                    if (auditEnabled)
                    {
                        db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                        {
                            StoreId = stampStoreId,
                            EntityType = "Customer",
                            EntityId = tracked.Id,
                            EntityReference = tracked.Email,
                            Action = AuditAction.Updated,
                            ActionDescription = "Account activation invite sent",
                            UserId = parameters.ActorUserId,
                            UserName = parameters.ActorUserName,
                            Source = "AccountActivation",
                            ExtendedData = new Dictionary<string, object>
                            {
                                ["expiresUtc"] = expiresUtc.ToString("O", CultureInfo.InvariantCulture)
                            }
                        }));
                    }

                    notificationsToPublish.Add(new CustomerAccountActivationRequestedNotification(
                        tracked,
                        issued.Token,
                        issued.Url,
                        expiresUtc,
                        stampStoreId));
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        foreach (var notification in notificationsToPublish)
        {
            try
            {
                await notificationPublisher.PublishAsync(notification, CancellationToken.None);
                summary.SentCount++;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to publish CustomerAccountActivationRequestedNotification for customer {CustomerId}.",
                    notification.Customer.Id);
                summary.FailedCount++;
                summary.Errors.Add($"Failed to dispatch invitation for {MaskEmail(notification.Customer.Email)}.");
            }
        }

        crudResult.ResultObject = summary;
        return crudResult;
    }

    /// <inheritdoc />
    public async Task<ValidateAccountActivationTokenResult> ValidateTokenAsync(
        string token,
        CancellationToken ct = default)
    {
        var parsed = TryParseAndVerifyTokenPayload(token);
        if (!parsed.Success || parsed.Payload == null)
        {
            return new ValidateAccountActivationTokenResult
            {
                IsValid = false,
                Status = parsed.Status,
                ErrorMessage = parsed.ErrorMessage
            };
        }

        var payload = parsed.Payload;
        Customer? customer;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            customer = await scope.ExecuteWithContextAsync(async db =>
                await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == payload.CustomerId, ct));
            scope.Complete();
        }

        var stateCheck = await EvaluateCustomerActivationStateAsync(customer, payload);
        if (!stateCheck.CanActivate)
        {
            return new ValidateAccountActivationTokenResult
            {
                IsValid = false,
                Status = stateCheck.Status,
                ErrorMessage = stateCheck.ErrorMessage,
                MaskedEmail = stateCheck.MaskedEmail
            };
        }

        return new ValidateAccountActivationTokenResult
        {
            IsValid = true,
            Status = CustomerAccountActivationStatus.Valid,
            MaskedEmail = MaskEmail(customer!.Email),
            ExpiresUtc = payload.ExpiresUtc
        };
    }

    /// <inheritdoc />
    public async Task<CompleteAccountActivationResult> CompleteActivationAsync(
        CompleteAccountActivationParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var parsed = TryParseAndVerifyTokenPayload(parameters.Token);
        if (!parsed.Success || parsed.Payload == null)
        {
            return new CompleteAccountActivationResult
            {
                Success = false,
                Status = parsed.Status,
                ErrorMessage = parsed.ErrorMessage
            };
        }

        if (string.IsNullOrWhiteSpace(parameters.NewPassword))
        {
            return new CompleteAccountActivationResult
            {
                Success = false,
                Status = CustomerAccountActivationStatus.PasswordInvalid,
                ErrorMessage = "Password is required.",
                ValidationErrors = ["Password is required."]
            };
        }

        // Validate password complexity BEFORE touching customer/member state so invalid passwords never burn a token.
        var passwordValidation = await memberManager.ValidatePasswordAsync(parameters.NewPassword);
        if (!passwordValidation.Succeeded)
        {
            return new CompleteAccountActivationResult
            {
                Success = false,
                Status = CustomerAccountActivationStatus.PasswordInvalid,
                ErrorMessage = "Password does not meet requirements.",
                ValidationErrors = passwordValidation.Errors.Select(e => e.Description).ToList()
            };
        }

        var payload = parsed.Payload;
        var customerLock = GetCustomerLock(payload.CustomerId);
        await customerLock.WaitAsync(ct);

        try
        {
            // 1. Read and validate customer state before creating an Umbraco Member
            Customer? snapshot;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                snapshot = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == payload.CustomerId, ct));
                readScope.Complete();
            }

            var preCheck = await EvaluateCustomerActivationStateAsync(snapshot, payload);
            if (!preCheck.CanActivate || snapshot == null)
            {
                return new CompleteAccountActivationResult
                {
                    Success = false,
                    Status = preCheck.Status,
                    MaskedEmail = preCheck.MaskedEmail,
                    ErrorMessage = preCheck.ErrorMessage
                };
            }

            var normalizedEmail = snapshot.Email.Trim();
            var displayName = $"{snapshot.FirstName} {snapshot.LastName}".Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = normalizedEmail;
            }

            // 2. Ensure default customer member group exists and create approved Umbraco Member
            await EnsureMemberGroupExistsAsync();

            var identityUser = MemberIdentityUser.CreateNew(
                username: normalizedEmail,
                email: normalizedEmail,
                memberTypeAlias: _settings.DefaultMemberTypeAlias,
                isApproved: true,
                name: displayName);

            // The invitation was sent to this address, so only somebody who reads its mail has the link.
            identityUser.EmailConfirmed = true;

            var createMemberResult = await SaveMemberAsync(() => memberManager.CreateAsync(identityUser, parameters.NewPassword));
            if (!createMemberResult.Succeeded)
            {
                var errors = createMemberResult.Errors.Select(e => e.Description).ToList();
                var isDuplicateMember = createMemberResult.Errors.Any(e =>
                    string.Equals(e.Code, "DuplicateEmail", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.Code, "DuplicateUserName", StringComparison.OrdinalIgnoreCase));
                return new CompleteAccountActivationResult
                {
                    Success = false,
                    Status = isDuplicateMember
                        ? CustomerAccountActivationStatus.MemberAlreadyExists
                        : CustomerAccountActivationStatus.PasswordInvalid,
                    MaskedEmail = MaskEmail(normalizedEmail),
                    ErrorMessage = isDuplicateMember
                        ? "An account already exists for this email address. Please sign in or reset your password."
                        : (errors.FirstOrDefault() ?? "Unable to create member account."),
                    ValidationErrors = errors
                };
            }

            // 3. Assign default group and atomically link Customer.MemberKey; delete orphan member on ANY post-create failure
            var activatedAtUtc = DateTime.UtcNow;
            Customer? activatedCustomer = null;
            var failureStatus = CustomerAccountActivationStatus.Invalid;
            string? failureMessage = "Invalid or expired activation link.";
            var auditEnabledOnActivate = auditTrailOptions?.Value.Enabled ?? true;
            var auditStoreId = payload.StoreId ?? storeContext?.GetStampStoreId();

            var linked = false;
            try
            {
                await EnsureMemberInDefaultGroupAsync(identityUser);

                linked = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
                {
                    using var writeScope = efCoreScopeProvider.CreateScope();
                    var ok = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var tracked = await db.Customers.FirstOrDefaultAsync(c => c.Id == payload.CustomerId, ct);
                        if (tracked == null || tracked.IsAnonymized || !IsTokenValidForCurrentStore(payload))
                        {
                            failureStatus = CustomerAccountActivationStatus.Invalid;
                            failureMessage = "Invalid or expired activation link.";
                            return false;
                        }

                        if (!EmailAddressMatch.IsSame(tracked.Email, payload.Email))
                        {
                            failureStatus = CustomerAccountActivationStatus.Invalid;
                            failureMessage = "Invalid or expired activation link.";
                            return false;
                        }

                        if (tracked.MemberKey.HasValue)
                        {
                            failureStatus = CustomerAccountActivationStatus.AlreadyActivated;
                            failureMessage = "This account has already been activated. Please sign in.";
                            return false;
                        }

                        var storedHash = GetExtendedString(tracked.ExtendedData, Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
                        if (string.IsNullOrWhiteSpace(storedHash) || !FixedTimeHexEquals(storedHash, payload.NonceHash))
                        {
                            failureStatus = CustomerAccountActivationStatus.Superseded;
                            failureMessage = "This activation link is no longer valid because a newer link was issued or it has already been used.";
                            return false;
                        }

                        tracked.MemberKey = identityUser.Key;
                        tracked.ExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
                        tracked.ExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationInviteExpiresAtUtc);
                        tracked.ExtendedData[Constants.ExtendedDataKeys.CustomerAccountActivationActivatedAtUtc] =
                            activatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
                        tracked.DateUpdated = activatedAtUtc;
                        db.Entry(tracked).Property(c => c.ExtendedData).IsModified = true;

                        if (auditEnabledOnActivate)
                        {
                            db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                            {
                                StoreId = auditStoreId,
                                EntityType = "Customer",
                                EntityId = tracked.Id,
                                EntityReference = tracked.Email,
                                Action = AuditAction.Updated,
                                ActionDescription = "Customer account activated via signed invitation link",
                                Source = "AccountActivation",
                                ExtendedData = new Dictionary<string, object>
                                {
                                    ["memberKey"] = identityUser.Key.ToString("D")
                                }
                            }));
                        }

                        await db.SaveChangesAsync(ct);
                        activatedCustomer = tracked;
                        return true;
                    });

                    writeScope.Complete();
                    return ok;
                }, logger, "CustomerAccountActivationLink", ct);
            }
            catch
            {
                if (!linked)
                {
                    try
                    {
                        await memberManager.DeleteAsync(identityUser);
                    }
                    catch (Exception cleanupEx)
                    {
                        logger.LogWarning(cleanupEx, "Failed to clean up orphan member {MemberKey} after activation failure.", identityUser.Key);
                    }
                }

                throw;
            }

            if (!linked)
            {
                // Clean up the newly created orphan member AFTER writeScope is disposed to avoid nested SQLite locks.
                try
                {
                    await memberManager.DeleteAsync(identityUser);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogWarning(cleanupEx, "Failed to clean up orphan member {MemberKey} after rejected activation claim.", identityUser.Key);
                }

                return new CompleteAccountActivationResult
                {
                    Success = false,
                    Status = failureStatus,
                    MaskedEmail = MaskEmail(normalizedEmail),
                    ErrorMessage = failureMessage
                };
            }

            // 4. Sign the shopper in so they land straight in their account portal with full migrated order history
            if (parameters.SignIn)
            {
                try
                {
                    await SaveMemberAsync(async () =>
                    {
                        await memberSignInManager.SignInAsync(identityUser, isPersistent: false);
                        return true;
                    });
                }
                catch (Exception signInEx)
                {
                    logger.LogWarning(signInEx, "Account activated for customer {CustomerId}, but automatic sign-in failed.", payload.CustomerId);
                }
            }

            // 5. Publish post-commit notification (never rethrow)
            if (activatedCustomer != null)
            {
                try
                {
                    await notificationPublisher.PublishAsync(
                        new CustomerAccountActivatedNotification(activatedCustomer, identityUser.Key, activatedAtUtc),
                        CancellationToken.None);
                }
                catch (Exception notifEx)
                {
                    logger.LogWarning(notifEx, "Post-activation notification handler threw for customer {CustomerId}.", activatedCustomer.Id);
                }
            }

            logger.LogInformation(
                "Migrated customer {CustomerId} activated account and linked member {MemberKey}.",
                payload.CustomerId,
                identityUser.Key);

            return new CompleteAccountActivationResult
            {
                Success = true,
                Status = CustomerAccountActivationStatus.Activated,
                CustomerId = payload.CustomerId,
                MemberKey = identityUser.Key,
                MaskedEmail = MaskEmail(normalizedEmail)
            };
        }
        finally
        {
            customerLock.Release();
        }
    }

    private async Task<(bool CanActivate, CustomerAccountActivationStatus Status, string? ErrorMessage, string? MaskedEmail)> EvaluateCustomerActivationStateAsync(
        Customer? customer,
        ParsedActivationToken payload)
    {
        if (customer == null || customer.IsAnonymized || !IsTokenValidForCurrentStore(payload))
        {
            return (false, CustomerAccountActivationStatus.Invalid, "Invalid or expired activation link.", null);
        }

        if (!EmailAddressMatch.IsSame(customer.Email, payload.Email))
        {
            return (false, CustomerAccountActivationStatus.Invalid, "Invalid or expired activation link.", null);
        }

        var masked = MaskEmail(customer.Email);

        if (customer.MemberKey.HasValue)
        {
            return (false, CustomerAccountActivationStatus.AlreadyActivated, "This account has already been activated. Please sign in.", masked);
        }

        var storedHash = GetExtendedString(customer.ExtendedData, Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
        if (string.IsNullOrWhiteSpace(storedHash) || !FixedTimeHexEquals(storedHash, payload.NonceHash))
        {
            return (
                false,
                CustomerAccountActivationStatus.Superseded,
                "This activation link is no longer valid because a newer invitation was issued or it has already been used.",
                masked);
        }

        var existingMember = await memberManager.FindByEmailAsync(customer.Email.Trim());
        if (existingMember != null)
        {
            return (
                false,
                CustomerAccountActivationStatus.MemberAlreadyExists,
                "An account already exists for this email address. Please sign in or reset your password.",
                masked);
        }

        return (true, CustomerAccountActivationStatus.Valid, null, masked);
    }

    private bool IsTokenValidForCurrentStore(ParsedActivationToken payload)
    {
        if (storeContext == null || storeContext.IsAllStoresScope)
        {
            return true;
        }

        var currentStoreId = storeContext.CurrentStoreId;
        if (currentStoreId == Guid.Empty)
        {
            return true;
        }

        if (payload.StoreId.HasValue && payload.StoreId.Value != Guid.Empty)
        {
            return payload.StoreId.Value == currentStoreId;
        }

        return storeContext.IsDefaultStore;
    }

    private (bool Success, CustomerAccountActivationStatus Status, string? ErrorMessage, ParsedActivationToken? Payload) TryParseAndVerifyTokenPayload(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, CustomerAccountActivationStatus.MissingToken, "This activation link is missing a valid token.", null);
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
            var json = protector.Unprotect(token.Trim());
            var dto = JsonSerializer.Deserialize<ActivationTokenPayload>(json);
            if (dto == null ||
                dto.V != 1 ||
                !Guid.TryParse(dto.Cid, out var customerId) ||
                customerId == Guid.Empty ||
                string.IsNullOrWhiteSpace(dto.Em) ||
                string.IsNullOrWhiteSpace(dto.N) ||
                !DateTime.TryParse(dto.Exp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresUtc))
            {
                return (false, CustomerAccountActivationStatus.Invalid, "Invalid or expired activation link.", null);
            }

            var utcExpiry = expiresUtc.Kind == DateTimeKind.Utc ? expiresUtc : expiresUtc.ToUniversalTime();
            if (utcExpiry < DateTime.UtcNow)
            {
                return (false, CustomerAccountActivationStatus.Expired, "This activation link has expired. Please contact the store for a new invitation.", null);
            }

            Guid? storeId = Guid.TryParse(dto.Sid, out var parsedStoreId) && parsedStoreId != Guid.Empty
                ? parsedStoreId
                : null;

            return (
                true,
                CustomerAccountActivationStatus.Valid,
                null,
                new ParsedActivationToken(
                    customerId,
                    dto.Em.Trim().ToLowerInvariant(),
                    ComputeSha256Hex(dto.N),
                    utcExpiry,
                    storeId));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            logger.LogWarning("Rejected invalid customer account activation token.");
            return (false, CustomerAccountActivationStatus.Invalid, "Invalid or expired activation link.", null);
        }
    }

    private async Task<(string? WebsiteUrl, bool HasEnabledEmailTemplate)> ResolveStoreEmailReadinessAsync(CancellationToken ct)
    {
        var websiteUrl = _settings.Store?.WebsiteUrl;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            websiteUrl = runtime.Merchello.Store?.WebsiteUrl ?? websiteUrl;
        }

        var hasEnabledTemplate = false;
        if (emailConfigurationService != null)
        {
            try
            {
                var configs = await emailConfigurationService.GetEnabledByTopicAsync(
                    Constants.EmailTopics.CustomerAccountActivation,
                    ct);
                hasEnabledTemplate = configs.Count > 0;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to check enabled email configurations for customer account activation.");
            }
        }

        return (websiteUrl, hasEnabledTemplate);
    }

    private async Task<HashSet<Guid>?> ResolveRestrictedStoreCustomerIdsAsync(CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        var isRestricted = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, ct);
        if (!isRestricted)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var allowed = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoiceCustomerIds = await db.Invoices.AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Select(i => i.CustomerId)
                .Distinct()
                .ToListAsync(ct);

            var storeRunIds = db.DataSyncRuns.AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Select(r => r.Id);

            var importedCustomerIds = await db.DataSyncRunRecords.AsNoTracking()
                .Where(r => r.EntityKind == "Customer" &&
                            r.Action == DataSyncRecordAction.Created &&
                            storeRunIds.Contains(r.RunId))
                .Select(r => r.EntityId)
                .Distinct()
                .ToListAsync(ct);

            var set = new HashSet<Guid>(invoiceCustomerIds);
            foreach (var id in importedCustomerIds)
            {
                set.Add(id);
            }

            return set;
        });
        scope.Complete();
        return allowed;
    }

    private async Task EnsureMemberGroupExistsAsync()
    {
        var group = await memberGroupService.GetByNameAsync(_settings.DefaultMemberGroup);
        if (group != null)
        {
            return;
        }

        await memberGroupService.CreateAsync(new MemberGroup { Name = _settings.DefaultMemberGroup });
    }

    private async Task EnsureMemberInDefaultGroupAsync(MemberIdentityUser member)
    {
        var group = await memberGroupService.GetByNameAsync(_settings.DefaultMemberGroup);
        if (group?.Name == null)
        {
            return;
        }

        var roles = await memberManager.GetRolesAsync(member);
        if (roles.Contains(group.Name))
        {
            return;
        }

        await SaveMemberAsync(() => memberManager.AddToRolesAsync(member, [group.Name]));
    }

    private Task<T> SaveMemberAsync<T>(Func<Task<T>> save) => memberSaveScope != null ? memberSaveScope.RunAsync(save) : save();

    internal static bool IsInvitableEmail(string? email, Dictionary<string, object>? extendedData)
    {
        if (string.IsNullOrWhiteSpace(email) || !DataSyncHelpers.IsValidEmail(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        if (trimmed.EndsWith("@imported.local", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (extendedData != null &&
            extendedData.TryGetValue("DataSync:SynthesizedEmail", out var synRaw))
        {
            var unwrapped = synRaw.UnwrapJsonElement();
            if (unwrapped is true ||
                (unwrapped is string s && s.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool HasActiveUnexpiredInvite(Dictionary<string, object>? extendedData, DateTime nowUtc)
    {
        var hash = GetExtendedString(extendedData, Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var expRaw = GetExtendedString(extendedData, Constants.ExtendedDataKeys.CustomerAccountActivationInviteExpiresAtUtc);
        if (!string.IsNullOrWhiteSpace(expRaw) &&
            DateTimeOffset.TryParse(expRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiresAt))
        {
            return expiresAt.UtcDateTime > nowUtc;
        }

        return false;
    }

    internal static string MaskEmail(string email)
    {
        var trimmed = email.Trim();
        var atIdx = trimmed.IndexOf('@');
        if (atIdx <= 0 || atIdx >= trimmed.Length - 1)
        {
            return "***";
        }

        var local = trimmed[..atIdx];
        var domain = trimmed[(atIdx + 1)..];
        var prefix = local.Length <= 2 ? local[..1] : local[..2];
        return $"{prefix}***@{domain}";
    }

    private static string ComputeSha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static bool FixedTimeHexEquals(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a.Trim().ToUpperInvariant());
        var bytesB = Encoding.UTF8.GetBytes(b.Trim().ToUpperInvariant());
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private static string? GetExtendedString(Dictionary<string, object>? extendedData, string key) =>
        extendedData != null && extendedData.TryGetValue(key, out var raw)
            ? raw.UnwrapJsonElement()?.ToString()
            : null;

    private static bool IsAbsoluteHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static SemaphoreSlim GetCustomerLock(Guid customerId) =>
        CustomerActivationLocks[(customerId.GetHashCode() & int.MaxValue) % CustomerActivationLocks.Length];

    private sealed record CustomerActivationProjection(
        Guid Id,
        string Email,
        Guid? MemberKey,
        Dictionary<string, object> ExtendedData);

    private sealed record ActivationTokenPayload(
        int V,
        string Cid,
        string Em,
        string N,
        string Exp,
        string? Sid);

    private sealed record ParsedActivationToken(
        Guid CustomerId,
        string Email,
        string NonceHash,
        DateTime ExpiresUtc,
        Guid? StoreId);
}
