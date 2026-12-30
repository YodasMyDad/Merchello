using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Service for previewing and executing atomic customer merges.
/// </summary>
public class CustomerMergeService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    DownloadLinkFactory downloadLinkFactory,
    AuditTrailEntryFactory auditTrailEntryFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<CustomerMergeService> logger,
    ICustomLineItemFileService? customLineItemFileService = null,
    IStoreContext? storeContext = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null) : ICustomerMergeService
{
    internal const string MergedFromExtendedDataKey = "MergedFromCustomerIds";
    internal const string MergedFromEmailsExtendedDataKey = "MergedFromEmails";
    private const int MaxNotesLength = 2000;

    /// <summary>
    /// How many other customers were merged into the customer with this data.
    /// </summary>
    internal static int CountMergedCustomers(Dictionary<string, object> extendedData) =>
        ExtractStringList(extendedData, MergedFromExtendedDataKey).Count;

    private Task<bool> IsRestrictedToSomeStoresAsync(CancellationToken ct) =>
        CrossStoreCustomerAccess.IsRefusedAsync(storeContext, permissionEvaluator, backOfficeSecurityAccessor, multiStoreService, ct);

    /// <inheritdoc />
    public async Task<CrudResult<CustomerMergePreviewDto>> PreviewMergeAsync(
        Guid sourceCustomerId,
        Guid targetCustomerId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerMergePreviewDto>();

        if (await IsRestrictedToSomeStoresAsync(ct))
        {
            result.AddErrorMessage("Cross-store customer merge operations require Administrator access or access to all active stores.");
            return result;
        }

        if (sourceCustomerId == Guid.Empty || targetCustomerId == Guid.Empty)
        {
            result.AddErrorMessage("Both source and target customer IDs are required.");
            return result;
        }

        if (sourceCustomerId == targetCustomerId)
        {
            result.AddErrorMessage("Source and target customer cannot be the same.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var preview = await scope.ExecuteWithContextAsync(async db =>
        {
            var source = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == sourceCustomerId, ct);
            if (source == null)
            {
                result.AddErrorMessage("Source customer not found.");
                return null;
            }

            var target = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == targetCustomerId, ct);
            if (target == null)
            {
                result.AddErrorMessage("Target customer not found.");
                return null;
            }

            if (source.IsAnonymized || target.IsAnonymized)
            {
                result.AddErrorMessage("Cannot merge an anonymized customer.");
                return null;
            }

            var sourceOrderCount = await db.Invoices.AsNoTracking()
                .CountAsync(i => i.CustomerId == sourceCustomerId && !i.IsDeleted && !i.IsCancelled, ct);
            var targetOrderCount = await db.Invoices.AsNoTracking()
                .CountAsync(i => i.CustomerId == targetCustomerId && !i.IsDeleted && !i.IsCancelled, ct);

            var invoicesToTransfer = await db.Invoices.AsNoTracking()
                .CountAsync(i => i.CustomerId == sourceCustomerId, ct);

            var hasTargetInvoices = await db.Invoices.AsNoTracking().AnyAsync(i => i.CustomerId == targetCustomerId, ct);

            // Address deduplication preview
            var sourceAddresses = await db.CustomerAddresses.AsNoTracking()
                .Where(a => a.CustomerId == sourceCustomerId)
                .ToListAsync(ct);
            var targetAddressKeys = (await db.CustomerAddresses.AsNoTracking()
                    .Where(a => a.CustomerId == targetCustomerId)
                    .ToListAsync(ct))
                .Select(BuildAddressDedupKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var addressesToTransfer = 0;
            var duplicateAddresses = 0;
            foreach (var addr in sourceAddresses)
            {
                var key = BuildAddressDedupKey(addr);
                if (targetAddressKeys.Add(key))
                {
                    addressesToTransfer++;
                }
                else
                {
                    duplicateAddresses++;
                }
            }

            // Saved payment method deduplication preview (UQ: StoreId, CustomerId, ProviderAlias, ProviderMethodId)
            var sourceMethods = await db.SavedPaymentMethods.AsNoTracking()
                .Where(m => m.CustomerId == sourceCustomerId)
                .Select(m => new { m.StoreId, m.ProviderAlias, m.ProviderMethodId })
                .ToListAsync(ct);
            var targetMethodKeys = (await db.SavedPaymentMethods.AsNoTracking()
                    .Where(m => m.CustomerId == targetCustomerId)
                    .Select(m => new { m.StoreId, m.ProviderAlias, m.ProviderMethodId })
                    .ToListAsync(ct))
                .Select(m => BuildPaymentMethodDedupKey(m.StoreId, m.ProviderAlias, m.ProviderMethodId))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var methodsToTransfer = 0;
            var duplicateMethods = 0;
            foreach (var m in sourceMethods)
            {
                if (targetMethodKeys.Add(BuildPaymentMethodDedupKey(m.StoreId, m.ProviderAlias, m.ProviderMethodId)))
                {
                    methodsToTransfer++;
                }
                else
                {
                    duplicateMethods++;
                }
            }

            // Segment membership deduplication preview (UQ: SegmentId, CustomerId)
            var sourceSegments = await db.CustomerSegmentMembers.AsNoTracking()
                .Where(m => m.CustomerId == sourceCustomerId)
                .Select(m => m.SegmentId)
                .ToListAsync(ct);
            var targetSegments = (await db.CustomerSegmentMembers.AsNoTracking()
                    .Where(m => m.CustomerId == targetCustomerId)
                    .Select(m => m.SegmentId)
                    .ToListAsync(ct))
                .ToHashSet();

            var segmentsToTransfer = sourceSegments.Count(s => !targetSegments.Contains(s));
            var duplicateSegments = sourceSegments.Count - segmentsToTransfer;

            var sourceBasketCount = await db.Baskets.AsNoTracking()
                .CountAsync(b => b.CustomerId == sourceCustomerId, ct);
            var targetCartStoreIds = (await GetCartStoreIdsAsync(db, targetCustomerId, ct)).ToHashSet();
            var cartsToRemove = (await GetCartStoreIdsAsync(db, sourceCustomerId, ct)).Count(storeId => !targetCartStoreIds.Add(storeId));
            var basketsToTransfer = sourceBasketCount - cartsToRemove;

            var normalizedSourceEmail = source.Email.Trim().ToLowerInvariant();
            var abandonedToTransfer = await db.AbandonedCheckouts.AsNoTracking()
                .CountAsync(a => a.CustomerId == sourceCustomerId ||
                                 (a.CustomerId == null && a.Email != null && a.Email.ToLower() == normalizedSourceEmail), ct);
            var downloadLinksCount = await db.DownloadLinks.AsNoTracking()
                .CountAsync(d => d.CustomerId == sourceCustomerId, ct);
            var discountUsagesCount = await db.DiscountUsages.AsNoTracking()
                .CountAsync(d => d.CustomerId == sourceCustomerId, ct);
            var upsellEventsCount = await db.UpsellEvents.AsNoTracking()
                .CountAsync(u => u.CustomerId == sourceCustomerId, ct);
            var returnsCount = await db.Returns.AsNoTracking()
                .CountAsync(r => r.CustomerId == sourceCustomerId, ct);
            var subscriptionsCount = await db.Subscriptions.AsNoTracking()
                .CountAsync(s => s.CustomerId == sourceCustomerId, ct);
            var giftCardsCount = await db.GiftCards.AsNoTracking()
                .CountAsync(g => g.PurchasedByCustomerId == sourceCustomerId || g.IssuedToCustomerId == sourceCustomerId, ct);
            var draftOrdersCount = await db.DraftOrders.AsNoTracking()
                .CountAsync(d => d.CustomerId == sourceCustomerId ||
                                 (d.CustomerId == null && d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedSourceEmail), ct);

            var eligibilityRulesToUpdate = await CountEligibilityRulesContainingCustomerAsync(db, sourceCustomerId, ct);

            var conflicts = BuildConflicts(source, target);
            var warnings = BuildWarnings(
                downloadLinksCount,
                subscriptionsCount,
                cartsToRemove,
                showsOrdersInAccount:
                    (invoicesToTransfer > 0 && (source.MemberKey ?? target.MemberKey) != null) ||
                    (hasTargetInvoices && source.MemberKey != null && source.MemberKey != target.MemberKey));

            return new CustomerMergePreviewDto
            {
                SourceCustomer = MapToListItemDto(source, sourceOrderCount),
                TargetCustomer = MapToListItemDto(target, targetOrderCount),
                InvoicesToTransfer = invoicesToTransfer,
                AddressesToTransfer = addressesToTransfer,
                DuplicateAddressesToSkip = duplicateAddresses,
                SavedPaymentMethodsToTransfer = methodsToTransfer,
                DuplicatePaymentMethodsToSkip = duplicateMethods,
                SegmentMembershipsToTransfer = segmentsToTransfer,
                DuplicateSegmentMembershipsToSkip = duplicateSegments,
                BasketsToTransfer = basketsToTransfer,
                AbandonedCheckoutsToTransfer = abandonedToTransfer,
                DownloadLinksToTransfer = downloadLinksCount,
                DownloadLinksToReSignCount = downloadLinksCount,
                DiscountUsagesToTransfer = discountUsagesCount,
                UpsellEventsToTransfer = upsellEventsCount,
                ReturnsToTransfer = returnsCount,
                SubscriptionsToTransfer = subscriptionsCount,
                GiftCardsToTransfer = giftCardsCount,
                DraftOrdersToTransfer = draftOrdersCount,
                EligibilityRulesToUpdate = eligibilityRulesToUpdate,
                Conflicts = conflicts,
                Warnings = warnings,
                CanMerge = true
            };
        });
        scope.Complete();

        if (preview != null)
        {
            result.ResultObject = preview;
        }

        return result;
    }

    /// <inheritdoc />
    [CrossStoreQuery("Customers are shared: a merge moves the email deliveries of every store. CustomersApiController.MergeCustomers refuses users and API keys limited to some stores, and no delivery is returned.")]
    public async Task<CrudResult<CustomerMergeResultDto>> MergeAsync(
        MergeCustomersParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerMergeResultDto>();

        if (await IsRestrictedToSomeStoresAsync(ct))
        {
            result.AddErrorMessage("Cross-store customer merge operations require Administrator access or access to all active stores.");
            return result;
        }

        if (parameters.SourceCustomerId == Guid.Empty || parameters.TargetCustomerId == Guid.Empty)
        {
            result.AddErrorMessage("Both source and target customer IDs are required.");
            return result;
        }

        if (parameters.SourceCustomerId == parameters.TargetCustomerId)
        {
            result.AddErrorMessage("Source and target customer cannot be the same.");
            return result;
        }

        // Pre-read for validation and cancelable notification
        Customer? sourcePreview;
        Customer? targetPreview;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (sourcePreview, targetPreview) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var src = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == parameters.SourceCustomerId, ct);
                var tgt = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == parameters.TargetCustomerId, ct);
                return (src, tgt);
            });
            readScope.Complete();
        }

        if (sourcePreview == null)
        {
            result.AddErrorMessage("Source customer not found.");
            return result;
        }

        if (targetPreview == null)
        {
            result.AddErrorMessage("Target customer not found.");
            return result;
        }

        if (sourcePreview.IsAnonymized || targetPreview.IsAnonymized)
        {
            result.AddErrorMessage("Cannot merge an anonymized customer.");
            return result;
        }

        if (HasDistinctMemberKeys(sourcePreview, targetPreview) && !parameters.MemberKeyStrategy.HasValue)
        {
            result.AddErrorMessage(
                "Conflict: Both customers are linked to different Umbraco Member accounts. Explicitly specify a MemberKeyStrategy (KeepTarget, TakeSource, or Clear).");
            return result;
        }

        // Cancelable pre-merge notification
        var mergingNotification = new CustomersMergingNotification(sourcePreview, targetPreview, parameters);
        if (await notificationPublisher.PublishCancelableAsync(mergingNotification, ct))
        {
            result.AddErrorMessage(mergingNotification.CancelReason ?? "Customer merge cancelled.");
            return result;
        }

        Customer? survivingTarget = null;
        CustomerMergeResultDto? mergeResult = null;
        HashSet<string> customUploadTokensToDelete = new(StringComparer.OrdinalIgnoreCase);
        var mergedAtUtc = DateTime.UtcNow;

        bool txSucceeded;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            txSucceeded = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var source = await db.Customers.FirstOrDefaultAsync(c => c.Id == parameters.SourceCustomerId, ct);
            var target = await db.Customers.FirstOrDefaultAsync(c => c.Id == parameters.TargetCustomerId, ct);

            if (source == null || target == null)
            {
                result.AddErrorMessage("Source or target customer no longer exists.");
                return false;
            }

            if (source.IsAnonymized || target.IsAnonymized)
            {
                result.AddErrorMessage("Cannot merge an anonymized customer.");
                return false;
            }

            if (HasDistinctMemberKeys(source, target) && !parameters.MemberKeyStrategy.HasValue)
            {
                result.AddErrorMessage(
                    "Conflict: Both customers are linked to different Umbraco Member accounts. Explicitly specify a MemberKeyStrategy (KeepTarget, TakeSource, or Clear).");
                return false;
            }

            // 1. Merge profile fields on target
            var targetAcceptedMarketing = target.AcceptsMarketing;
            var targetOptInLevel = target.MarketingOptInLevel;
            var targetMemberKeyBeforeMerge = target.MemberKey;
            MergeCustomerProfiles(source, target, parameters, mergedAtUtc);
            if (target.AcceptsMarketing != targetAcceptedMarketing || target.MarketingOptInLevel != targetOptInLevel)
            {
                db.AuditTrailEntries.Add(CreateMarketingConsentAuditEntry(source, target, targetAcceptedMarketing, targetOptInLevel, parameters));
            }

            if ((targetAcceptedMarketing || source.AcceptsMarketing) && MarketingConsentMerge.IsOptOut(target))
            {
                await CustomerService.PropagateOptOutToAbandonedCheckoutsAsync(db, target.Id, target.Email, mergedAtUtc, ct);
                await CustomerService.PropagateOptOutToAbandonedCheckoutsAsync(db, source.Id, source.Email, mergedAtUtc, ct);
            }

            // Release source.MemberKey in the database before flushing target.MemberKey so the filtered
            // unique index on merchelloCustomers(MemberKey) never collides prior to deleting source.
            if (source.MemberKey.HasValue && target.MemberKey == source.MemberKey)
            {
                await db.Customers
                    .Where(c => c.Id == source.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.MemberKey, (Guid?)null), ct);
                source.MemberKey = null;
                var memberKeyEntry = db.Entry(source).Property(c => c.MemberKey);
                memberKeyEntry.OriginalValue = null;
                memberKeyEntry.IsModified = false;
            }

            // 2. Reassign Invoices (historical invoice addresses preserved untouched for tax law)
            var hasTargetInvoices = await db.Invoices.AnyAsync(i => i.CustomerId == target.Id, ct);
            var invoices = await db.Invoices
                .Where(i => i.CustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var invoice in invoices)
            {
                invoice.CustomerId = target.Id;
                invoice.DateUpdated = mergedAtUtc;
                OrderPlacedWithoutAccount.AssignOnMerge(invoice, source.Email);
            }

            // 3. Merge CustomerAddresses (deduplicated)
            var sourceAddresses = await db.CustomerAddresses
                .Where(a => a.CustomerId == source.Id)
                .ToListAsync(ct);
            var targetAddresses = await db.CustomerAddresses
                .Where(a => a.CustomerId == target.Id)
                .ToListAsync(ct);

            var targetAddressKeys = targetAddresses
                .Select(BuildAddressDedupKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targetHasDefaultBilling = targetAddresses.Any(a => a.IsDefault && a.AddressType is AddressType.Billing or AddressType.Both);
            var targetHasDefaultShipping = targetAddresses.Any(a => a.IsDefault && a.AddressType is AddressType.Shipping or AddressType.Both);

            var addressesTransferred = 0;
            var duplicateAddressesSkipped = 0;
            foreach (var addr in sourceAddresses)
            {
                var key = BuildAddressDedupKey(addr);
                if (targetAddressKeys.Add(key))
                {
                    addr.CustomerId = target.Id;
                    if (addr.IsDefault)
                    {
                        var conflictsWithTargetDefault = addr.AddressType switch
                        {
                            AddressType.Billing => targetHasDefaultBilling,
                            AddressType.Shipping => targetHasDefaultShipping,
                            AddressType.Both => targetHasDefaultBilling || targetHasDefaultShipping,
                            _ => false
                        };

                        if (conflictsWithTargetDefault)
                        {
                            addr.IsDefault = false;
                        }
                        else
                        {
                            if (addr.AddressType is AddressType.Billing or AddressType.Both) targetHasDefaultBilling = true;
                            if (addr.AddressType is AddressType.Shipping or AddressType.Both) targetHasDefaultShipping = true;
                        }
                    }

                    addr.DateUpdated = mergedAtUtc;
                    addressesTransferred++;
                }
                else
                {
                    db.CustomerAddresses.Remove(addr);
                    duplicateAddressesSkipped++;
                }
            }

            // 4. Merge SavedPaymentMethods (honor UQ(StoreId, CustomerId, ProviderAlias, ProviderMethodId); never revoke shared token)
            var sourceMethods = await db.SavedPaymentMethods
                .Where(m => m.CustomerId == source.Id)
                .ToListAsync(ct);
            var targetMethods = await db.SavedPaymentMethods
                .Where(m => m.CustomerId == target.Id)
                .ToListAsync(ct);

            var targetMethodsByKey = targetMethods
                .GroupBy(m => BuildPaymentMethodDedupKey(m.StoreId, m.ProviderAlias, m.ProviderMethodId), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            var duplicateMethodIdMap = new Dictionary<Guid, Guid>();
            var targetDefaultStores = targetMethods
                .Where(m => m.IsDefault)
                .Select(m => m.StoreId)
                .ToHashSet();

            var methodsTransferred = 0;
            var duplicateMethodsSkipped = 0;
            foreach (var method in sourceMethods)
            {
                var key = BuildPaymentMethodDedupKey(method.StoreId, method.ProviderAlias, method.ProviderMethodId);
                if (!targetMethodsByKey.TryGetValue(key, out var survivingTargetMethodId))
                {
                    targetMethodsByKey[key] = method.Id;
                    method.CustomerId = target.Id;
                    if (method.IsDefault && targetDefaultStores.Contains(method.StoreId))
                    {
                        method.IsDefault = false;
                    }
                    else if (method.IsDefault)
                    {
                        targetDefaultStores.Add(method.StoreId);
                    }

                    method.DateUpdated = mergedAtUtc;
                    methodsTransferred++;
                }
                else
                {
                    // Track mapping so subscriptions pointing at the removed duplicate repoint cleanly to the surviving method
                    duplicateMethodIdMap[method.Id] = survivingTargetMethodId;
                    // Local duplicate only — do NOT call provider revoke because target still holds this vaulted token.
                    db.SavedPaymentMethods.Remove(method);
                    duplicateMethodsSkipped++;
                }
            }

            // 5. Merge CustomerSegmentMembers (honor UQ(SegmentId, CustomerId))
            var sourceSegments = await db.CustomerSegmentMembers
                .Where(m => m.CustomerId == source.Id)
                .ToListAsync(ct);
            var targetSegmentIds = (await db.CustomerSegmentMembers
                    .AsNoTracking()
                    .Where(m => m.CustomerId == target.Id)
                    .Select(m => m.SegmentId)
                    .ToListAsync(ct))
                .ToHashSet();

            var segmentsTransferred = 0;
            foreach (var membership in sourceSegments)
            {
                if (targetSegmentIds.Add(membership.SegmentId))
                {
                    membership.CustomerId = target.Id;
                    segmentsTransferred++;
                }
                else
                {
                    db.CustomerSegmentMembers.Remove(membership);
                }
            }

            // 6. Merge Baskets & AbandonedCheckouts (including guest abandoned checkouts matching source email)
            var normalizedSourceEmail = source.Email.Trim().ToLowerInvariant();
            var sourceAbandonedCheckouts = await db.AbandonedCheckouts
                .Where(a => a.CustomerId == source.Id ||
                            (a.CustomerId == null && a.Email != null && a.Email.ToLower() == normalizedSourceEmail))
                .ToListAsync(ct);
            foreach (var abandoned in sourceAbandonedCheckouts.Where(a => a.CustomerId == source.Id || EmailAddressMatch.IsSame(a.Email, source.Email)))
            {
                abandoned.CustomerId = target.Id;
            }

            var sourceBaskets = await db.Baskets
                .Where(b => b.CustomerId == source.Id)
                .OrderByDescending(b => b.DateUpdated)
                .ToListAsync(ct);
            var targetCartStoreIds = (await GetCartStoreIdsAsync(db, target.Id, ct)).ToHashSet();

            List<Guid> basketsToDeleteIds = [];
            foreach (var basket in sourceBaskets)
            {
                // A customer has one cart per store. A quote is not a cart: staff made it, and its payment link must keep working.
                if (QuotedBasket.IsQuote(basket) || targetCartStoreIds.Add(basket.StoreId))
                {
                    basket.CustomerId = target.Id;
                    basket.DateUpdated = mergedAtUtc;
                }
                else
                {
                    basketsToDeleteIds.Add(basket.Id);
                    if (customLineItemFileService != null)
                    {
                        CollectUploadTokens(basket.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                        foreach (var li in basket.LineItems ?? [])
                        {
                            CollectUploadTokens(li.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                        }
                    }
                }
            }

            if (basketsToDeleteIds.Count > 0)
            {
                var linkedAbandoned = await db.AbandonedCheckouts
                    .Where(a => a.BasketId.HasValue && basketsToDeleteIds.Contains(a.BasketId.Value))
                    .ToListAsync(ct);
                foreach (var abandoned in linkedAbandoned)
                {
                    abandoned.BasketId = null;
                    if (abandoned.Status is not AbandonedCheckoutStatus.Converted and not AbandonedCheckoutStatus.Expired)
                    {
                        abandoned.Status = AbandonedCheckoutStatus.Expired;
                        abandoned.DateExpired ??= mergedAtUtc;
                        abandoned.RecoveryToken = null;
                        abandoned.RecoveryTokenExpiresUtc = null;
                    }
                }

                var orphanedProtocolSessions = await db.ProtocolSessions
                    .Where(ps => ps.LinkedCartId.HasValue && basketsToDeleteIds.Contains(ps.LinkedCartId.Value))
                    .ToListAsync(ct);
                if (orphanedProtocolSessions.Count > 0)
                {
                    db.ProtocolSessions.RemoveRange(orphanedProtocolSessions);
                }

                var deletedBasketDeliveries = await db.OutboundDeliveries
                    .Where(d => d.EntityType == "Basket" &&
                                d.EntityId.HasValue &&
                                basketsToDeleteIds.Contains(d.EntityId.Value))
                    .ToListAsync(ct);
                foreach (var delivery in deletedBasketDeliveries)
                {
                    delivery.EntityType = "Customer";
                    delivery.EntityId = target.Id;
                }

                var basketsToDelete = sourceBaskets.Where(b => basketsToDeleteIds.Contains(b.Id)).ToList();
                db.Baskets.RemoveRange(basketsToDelete);
            }

            // 7. Reassign DownloadLinks & re-sign HMAC tokens so migrated links remain valid
            var downloadLinks = await db.DownloadLinks
                .Where(d => d.CustomerId == source.Id)
                .ToListAsync(ct);
            var reSignedCount = 0;
            foreach (var link in downloadLinks)
            {
                link.CustomerId = target.Id;
                if (parameters.ReSignDownloadLinks)
                {
                    try
                    {
                        link.Token = downloadLinkFactory.ReSignToken(link, target.Id);
                        reSignedCount++;
                    }
                    catch (InvalidOperationException ex)
                    {
                        result.AddErrorMessage($"Failed to re-sign migrated download link '{link.Id}': {ex.Message}");
                        return false;
                    }
                }
            }

            // 8. Reassign remaining customer-owned tables
            var discountUsages = await db.DiscountUsages
                .Where(d => d.CustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var usage in discountUsages)
            {
                usage.CustomerId = target.Id;
            }

            var redeemedCouponCodes = await db.DiscountCouponCodes
                .Where(c => c.RedeemedByCustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var coupon in redeemedCouponCodes)
            {
                coupon.RedeemedByCustomerId = target.Id;
            }

            var upsellEvents = await db.UpsellEvents
                .Where(u => u.CustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var evt in upsellEvents)
            {
                evt.CustomerId = target.Id;
            }

            var returns = await db.Returns
                .Where(r => r.CustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var ret in returns)
            {
                ret.CustomerId = target.Id;
                ret.DateUpdated = mergedAtUtc;
            }

            var subscriptions = await db.Subscriptions
                .Where(s => s.CustomerId == source.Id)
                .ToListAsync(ct);
            foreach (var sub in subscriptions)
            {
                sub.CustomerId = target.Id;
                if (sub.SavedPaymentMethodId.HasValue &&
                    duplicateMethodIdMap.TryGetValue(sub.SavedPaymentMethodId.Value, out var replacementMethodId))
                {
                    sub.SavedPaymentMethodId = replacementMethodId;
                }
                sub.DateUpdated = mergedAtUtc;
            }

            var giftCards = await db.GiftCards
                .Where(g => g.PurchasedByCustomerId == source.Id ||
                            g.IssuedToCustomerId == source.Id ||
                            (g.IssuedToCustomerId == null && g.RecipientEmail != null && g.RecipientEmail.ToLower() == normalizedSourceEmail))
                .ToListAsync(ct);
            giftCards.RemoveAll(g =>
                g.PurchasedByCustomerId != source.Id &&
                g.IssuedToCustomerId != source.Id &&
                !EmailAddressMatch.IsSame(g.RecipientEmail, source.Email));
            foreach (var card in giftCards)
            {
                if (card.PurchasedByCustomerId == source.Id)
                {
                    card.PurchasedByCustomerId = target.Id;
                }

                if (card.IssuedToCustomerId == source.Id ||
                    (card.IssuedToCustomerId == null && EmailAddressMatch.IsSame(card.RecipientEmail, source.Email)))
                {
                    card.IssuedToCustomerId = target.Id;
                }

                card.DateUpdated = mergedAtUtc;
            }

            var draftOrders = await db.DraftOrders
                .Where(d => d.CustomerId == source.Id ||
                            (d.CustomerId == null &&
                             ((d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedSourceEmail) ||
                              (d.BillingAddress.Email != null && d.BillingAddress.Email.ToLower() == normalizedSourceEmail))))
                .ToListAsync(ct);
            draftOrders.RemoveAll(d =>
                d.CustomerId != source.Id &&
                !EmailAddressMatch.IsSame(d.CustomerEmail, source.Email) &&
                !EmailAddressMatch.IsSame(d.BillingAddress.Email, source.Email));
            foreach (var draft in draftOrders)
            {
                draft.CustomerId = target.Id;
                if (EmailAddressMatch.IsSame(draft.CustomerEmail, source.Email))
                {
                    draft.CustomerEmail = target.Email;
                }

                draft.DateUpdated = mergedAtUtc;
            }

            var targetReviewKeys = (await db.ProductReviews
                .AsNoTracking()
                .Where(r => r.CustomerId == target.Id)
                .Select(r => new { r.StoreId, r.ProductRootId })
                .ToListAsync(ct))
                .Select(k => (k.StoreId, k.ProductRootId))
                .ToHashSet();

            var productReviews = await db.ProductReviews
                .Where(r => r.CustomerId == source.Id ||
                            (r.CustomerId == null && r.AuthorEmail != null && r.AuthorEmail.ToLower() == normalizedSourceEmail))
                .ToListAsync(ct);
            foreach (var review in productReviews.Where(r => r.CustomerId == source.Id || EmailAddressMatch.IsSame(r.AuthorEmail, source.Email)))
            {
                if (targetReviewKeys.Add((review.StoreId, review.ProductRootId)))
                {
                    review.CustomerId = target.Id;
                }
                else
                {
                    review.CustomerId = null;
                }

                review.DateUpdatedUtc = mergedAtUtc;
            }

            var reviewInvitations = await db.ReviewInvitations
                .Where(i => i.CustomerId == source.Id ||
                            (i.CustomerId == null && i.CustomerEmail.ToLower() == normalizedSourceEmail))
                .ToListAsync(ct);
            foreach (var invitation in reviewInvitations.Where(i => i.CustomerId == source.Id || EmailAddressMatch.IsSame(i.CustomerEmail, source.Email)))
            {
                invitation.CustomerId = target.Id;
            }

            var normalizedTargetEmail = (target.Email ?? string.Empty).Trim().ToLowerInvariant();
            var targetActiveWaitlistKeys = await db.BackInStockSubscriptions
                .AsNoTracking()
                .Where(b => b.Status == BackInStock.Models.BackInStockSubscriptionStatus.Active &&
                            (b.CustomerId == target.Id ||
                             (!string.IsNullOrEmpty(normalizedTargetEmail) && b.NormalizedEmail == normalizedTargetEmail)))
                .Select(b => new { b.StoreId, b.ProductId })
                .ToListAsync(ct);
            var activeWaitlistKeySet = targetActiveWaitlistKeys
                .Select(k => (k.StoreId, k.ProductId))
                .ToHashSet();

            var backInStockSubscriptions = await db.BackInStockSubscriptions
                .Where(b => b.CustomerId == source.Id ||
                            (b.CustomerId == null && b.NormalizedEmail == normalizedSourceEmail))
                .ToListAsync(ct);
            foreach (var bis in backInStockSubscriptions.Where(b => b.CustomerId == source.Id || EmailAddressMatch.IsSame(b.Email, source.Email)))
            {
                if (bis.Status == BackInStock.Models.BackInStockSubscriptionStatus.Active)
                {
                    var dedupKey = (bis.StoreId, bis.ProductId);
                    if (!activeWaitlistKeySet.Add(dedupKey))
                    {
                        db.BackInStockSubscriptions.Remove(bis);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(target.Email))
                    {
                        bis.Email = target.Email.Trim();
                        bis.NormalizedEmail = normalizedTargetEmail;
                    }
                }

                bis.CustomerId = target.Id;
            }

            var sourceAuditEntries = await db.AuditTrailEntries
                .Where(e => (e.EntityType == "Customer" && e.EntityId == source.Id) ||
                            (e.ParentEntityType == "Customer" && e.ParentEntityId == source.Id))
                .ToListAsync(ct);
            foreach (var sourceAudit in sourceAuditEntries)
            {
                if (sourceAudit.EntityType == "Customer" && sourceAudit.EntityId == source.Id)
                {
                    sourceAudit.EntityId = target.Id;
                }

                if (sourceAudit.ParentEntityType == "Customer" && sourceAudit.ParentEntityId == source.Id)
                {
                    sourceAudit.ParentEntityId = target.Id;
                }
            }

            var syncRecords = await db.DataSyncRunRecords
                .Where(r => r.EntityKind == "Customer" && r.EntityId == source.Id)
                .ToListAsync(ct);
            var runsThatCreatedTarget = await db.DataSyncRunRecords
                .Where(r => r.EntityKind == "Customer" && r.EntityId == target.Id && r.Action == DataSyncRecordAction.Created)
                .Select(r => r.RunId)
                .ToListAsync(ct);
            foreach (var record in syncRecords)
            {
                record.EntityId = target.Id;
                if (record.Action == DataSyncRecordAction.Created && !runsThatCreatedTarget.Contains(record.RunId))
                {
                    // Reverting an import deletes what it created. The customer that stays was there before this import.
                    record.Action = DataSyncRecordAction.Updated;
                }
            }

            var outboundDeliveries = await db.OutboundDeliveries
                .Where(d => d.EntityType == "Customer" && d.EntityId == source.Id)
                .ToListAsync(ct);
            foreach (var delivery in outboundDeliveries)
            {
                delivery.EntityId = target.Id;
            }

            // Reassign any legacy email deliveries that targeted source's email without a Customer/Invoice/AbandonedCheckout entity link
            if (!string.IsNullOrWhiteSpace(normalizedSourceEmail))
            {
                var unlinkedEmailDeliveries = await db.OutboundDeliveries
                    .Where(d => d.EntityId == null &&
                                d.EmailRecipients != null &&
                                d.EmailRecipients.ToLower().Contains(normalizedSourceEmail))
                    .ToListAsync(ct);
                foreach (var delivery in unlinkedEmailDeliveries)
                {
                    if (CustomerPrivacyService.ContainsExactEmailAddress(delivery.EmailRecipients, normalizedSourceEmail))
                    {
                        delivery.EntityType = "Customer";
                        delivery.EntityId = target.Id;
                    }
                }
            }

            // 9. Rewrite SpecificCustomers arrays in Discount & UpsellRule EligibilityRulesJson
            var eligibilityRulesUpdated = await CustomerEligibilityRuleHelper.ReassignCustomerInEligibilityRulesAsync(
                db,
                source.Id,
                target.Id,
                ct);

            // 10. Write compliance AuditTrailEntry and delete absorbed source customer
            var auditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
            {
                StoreId = storeContext?.GetStampStoreId(),
                EntityType = "Customer",
                EntityId = target.Id,
                EntityReference = target.Email,
                Action = AuditAction.Updated,
                ActionDescription = $"Merged customer {source.Id} ({source.Email}) into {target.Id} ({target.Email}).",
                UserId = parameters.ActorUserId,
                UserName = parameters.ActorUserName,
                UserEmail = parameters.ActorUserEmail,
                Source = "CustomerMerge",
                ExtendedData = new Dictionary<string, object>
                {
                    ["sourceCustomerId"] = source.Id.ToString("D"),
                    ["targetCustomerId"] = target.Id.ToString("D"),
                    ["invoicesTransferred"] = invoices.Count,
                    ["reSignedDownloadLinks"] = reSignedCount
                }
            });
            db.AuditTrailEntries.Add(auditEntry);

            // Flush all FK reassignments (especially Restrict FKs on Invoices/Subscriptions) before removing source
            await db.SaveChangesAsync(ct);

            db.Customers.Remove(source);
            await db.SaveChangesAsync(ct);

            var updatedOrderCount = await db.Invoices.AsNoTracking()
                .CountAsync(i => i.CustomerId == target.Id && !i.IsDeleted && !i.IsCancelled, ct);

            var warnings = BuildWarnings(
                downloadLinks.Count,
                subscriptions.Count,
                basketsToDeleteIds.Count,
                showsOrdersInAccount:
                    target.MemberKey != null &&
                    (invoices.Count > 0 || (hasTargetInvoices && target.MemberKey != targetMemberKeyBeforeMerge)));

            survivingTarget = target;
            mergeResult = new CustomerMergeResultDto
            {
                SourceCustomerId = source.Id,
                TargetCustomerId = target.Id,
                TargetCustomer = MapToListItemDto(target, updatedOrderCount),
                InvoicesTransferred = invoices.Count,
                AddressesTransferred = addressesTransferred,
                DuplicateAddressesSkipped = duplicateAddressesSkipped,
                SavedPaymentMethodsTransferred = methodsTransferred,
                DuplicatePaymentMethodsSkipped = duplicateMethodsSkipped,
                SegmentMembershipsTransferred = segmentsTransferred,
                DownloadLinksTransferred = downloadLinks.Count,
                ReSignedDownloadLinkCount = reSignedCount,
                DiscountUsagesTransferred = discountUsages.Count,
                UpsellEventsTransferred = upsellEvents.Count,
                ReturnsTransferred = returns.Count,
                SubscriptionsTransferred = subscriptions.Count,
                GiftCardsTransferred = giftCards.Count,
                DraftOrdersTransferred = draftOrders.Count,
                EligibilityRulesUpdated = eligibilityRulesUpdated,
                MergedAtUtc = mergedAtUtc,
                Warnings = warnings
            };

            return true;
            });
            scope.Complete();
        }

        if (!txSucceeded || mergeResult == null || survivingTarget == null)
        {
            return result;
        }

        if (customLineItemFileService != null && customUploadTokensToDelete.Count > 0)
        {
            foreach (var token in customUploadTokensToDelete)
            {
                try
                {
                    await customLineItemFileService.DeleteUploadAsync(token, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete custom upload {Token} while merging customer {SourceId}", token, parameters.SourceCustomerId);
                }
            }
        }

        await notificationPublisher.PublishAsync(
            new CustomersMergedNotification(survivingTarget, parameters.SourceCustomerId, mergeResult),
            ct);

        result.ResultObject = mergeResult;
        result.AddSuccessMessage("Customers merged successfully.");

        logger.LogInformation(
            "Merged customer {SourceCustomerId} into {TargetCustomerId} (Invoices={Invoices}, ReSignedDownloads={ReSignedDownloads})",
            parameters.SourceCustomerId,
            parameters.TargetCustomerId,
            mergeResult.InvoicesTransferred,
            mergeResult.ReSignedDownloadLinkCount);

        return result;
    }

    private static void CollectUploadTokens(
        string? customPropertiesJson,
        ICustomLineItemFileService fileService,
        HashSet<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(customPropertiesJson))
        {
            return;
        }

        var dict = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(customPropertiesJson);
        foreach (var val in dict.Values)
        {
            if (fileService.IsValidToken(val))
            {
                tokens.Add(val.Trim());
            }
        }
    }

    private AuditTrailEntry CreateMarketingConsentAuditEntry(
        Customer source,
        Customer target,
        bool previousAcceptsMarketing,
        MarketingOptInLevel previousOptInLevel,
        MergeCustomersParameters parameters) =>
        auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Customer",
            EntityId = target.Id,
            EntityReference = target.Email,
            Action = AuditAction.Updated,
            ActionDescription = $"Marketing preference taken over from merged customer {source.Id}.",
            UserId = parameters.ActorUserId,
            UserName = parameters.ActorUserName,
            UserEmail = parameters.ActorUserEmail,
            Source = "MarketingConsent",
            ExtendedData = new Dictionary<string, object>
            {
                ["previousAcceptsMarketing"] = previousAcceptsMarketing,
                ["newAcceptsMarketing"] = target.AcceptsMarketing,
                ["previousOptInLevel"] = previousOptInLevel.ToString(),
                ["newOptInLevel"] = target.MarketingOptInLevel.ToString(),
                ["consentSource"] = target.MarketingConsentSource ?? string.Empty
            }
        });

    private static void MergeCustomerProfiles(
        Customer source,
        Customer target,
        MergeCustomersParameters parameters,
        DateTime mergedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(target.FirstName) && !string.IsNullOrWhiteSpace(source.FirstName))
        {
            target.FirstName = source.FirstName;
        }

        if (string.IsNullOrWhiteSpace(target.LastName) && !string.IsNullOrWhiteSpace(source.LastName))
        {
            target.LastName = source.LastName;
        }

        if (string.IsNullOrWhiteSpace(target.Phone) && !string.IsNullOrWhiteSpace(source.Phone))
        {
            target.Phone = source.Phone;
        }

        if (string.IsNullOrWhiteSpace(target.PreferredCulture) && !string.IsNullOrWhiteSpace(source.PreferredCulture))
        {
            target.PreferredCulture = source.PreferredCulture;
        }

        // MemberKey resolution
        switch (parameters.MemberKeyStrategy)
        {
            case MergeMemberKeyStrategy.TakeSource:
                target.MemberKey = source.MemberKey;
                break;
            case MergeMemberKeyStrategy.Clear:
                target.MemberKey = null;
                break;
            case MergeMemberKeyStrategy.KeepTarget:
            case null:
                if (!target.MemberKey.HasValue && source.MemberKey.HasValue)
                {
                    target.MemberKey = source.MemberKey;
                }

                break;
        }

        // Marketing preference resolution (preserve consent audit trail consistently)
        var priorTargetAcceptsMarketing = target.AcceptsMarketing;
        var priorTargetOptInLevel = target.MarketingOptInLevel;
        switch (parameters.MarketingStrategy)
        {
            case MergeMarketingStrategy.TakeSource:
                target.AcceptsMarketing = source.AcceptsMarketing;
                target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc
                    ?? (source.AcceptsMarketing != priorTargetAcceptsMarketing ? mergedAtUtc : target.AcceptsMarketingUpdatedAtUtc);
                target.MarketingConsentSource = source.MarketingConsentSource
                    ?? (source.AcceptsMarketing != priorTargetAcceptsMarketing ? Constants.MarketingConsentSources.Merge : target.MarketingConsentSource);
                target.MarketingOptInLevel = source.MarketingOptInLevel;
                break;

            case MergeMarketingStrategy.OptInIfEither:
                if (MarketingConsentMerge.TryKeepLatestOptOut(source, target))
                {
                    break;
                }

                if (!target.AcceptsMarketing && source.AcceptsMarketing)
                {
                    target.AcceptsMarketing = true;
                    target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc ?? mergedAtUtc;
                    target.MarketingConsentSource = source.MarketingConsentSource ?? Constants.MarketingConsentSources.Merge;
                    target.MarketingOptInLevel = source.MarketingOptInLevel != MarketingOptInLevel.Unknown
                        ? source.MarketingOptInLevel
                        : MarketingOptInLevel.SingleOptIn;
                }
                else if (target.AcceptsMarketing && source.AcceptsMarketing)
                {
                    if (source.MarketingOptInLevel == MarketingOptInLevel.ConfirmedOptIn &&
                        target.MarketingOptInLevel != MarketingOptInLevel.ConfirmedOptIn)
                    {
                        target.MarketingOptInLevel = MarketingOptInLevel.ConfirmedOptIn;
                        target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc ?? target.AcceptsMarketingUpdatedAtUtc ?? mergedAtUtc;
                        target.MarketingConsentSource = source.MarketingConsentSource ?? target.MarketingConsentSource;
                    }
                    else if (!target.AcceptsMarketingUpdatedAtUtc.HasValue && source.AcceptsMarketingUpdatedAtUtc.HasValue)
                    {
                        target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc;
                        target.MarketingConsentSource ??= source.MarketingConsentSource;
                    }
                }
                else if (!target.AcceptsMarketing &&
                         !source.AcceptsMarketing &&
                         priorTargetOptInLevel == MarketingOptInLevel.Unknown &&
                         source.MarketingOptInLevel == MarketingOptInLevel.PendingConfirmation)
                {
                    target.MarketingOptInLevel = MarketingOptInLevel.PendingConfirmation;
                    target.AcceptsMarketingUpdatedAtUtc = source.AcceptsMarketingUpdatedAtUtc ?? mergedAtUtc;
                    target.MarketingConsentSource = source.MarketingConsentSource ?? Constants.MarketingConsentSources.Merge;
                }
                break;

            default:
                // KeepTarget: preserve target's existing marketing preference and audit fields
                break;
        }

        // Account terms & tax exemption resolution
        if (parameters.AccountTermsStrategy == MergeAccountTermsStrategy.TakeSource)
        {
            target.HasAccountTerms = source.HasAccountTerms;
            target.PaymentTermsDays = source.PaymentTermsDays;
            target.CreditLimit = source.CreditLimit;
            target.TaxExempt = source.TaxExempt;
            target.TaxExemptionNumber = source.TaxExemptionNumber;
        }
        else if (target.TaxExempt &&
                 string.IsNullOrWhiteSpace(target.TaxExemptionNumber) &&
                 !string.IsNullOrWhiteSpace(source.TaxExemptionNumber))
        {
            target.TaxExemptionNumber = source.TaxExemptionNumber;
        }

        // Notes resolution
        target.Notes = ResolveNotes(target.Notes, source.Notes, source.Email, parameters.NotesStrategy);

        // Preserve flagged status if either customer was flagged
        target.IsFlagged = target.IsFlagged || source.IsFlagged;

        // Union tags case-insensitively
        var mergedTags = target.Tags
            .Concat(source.Tags)
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        target.SetTags(mergedTags);

        // Merge ExtendedData (assign a fresh dictionary so EF value-converter change detection picks it up)
        // Union transitive merge lineage (IDs and emails) BEFORE merging keys so chained merges never drop history.
        var targetMergedIds = ExtractStringList(target.ExtendedData, MergedFromExtendedDataKey);
        var sourceMergedIds = ExtractStringList(source.ExtendedData, MergedFromExtendedDataKey);
        var targetMergedEmails = ExtractStringList(target.ExtendedData, MergedFromEmailsExtendedDataKey);
        var sourceMergedEmails = ExtractStringList(source.ExtendedData, MergedFromEmailsExtendedDataKey);

        var mergedExtendedData = new Dictionary<string, object>(target.ExtendedData, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in source.ExtendedData)
        {
            // Never copy source customer's AccountActivation tokens/invites onto target (bound to source.Id).
            if (kvp.Key.StartsWith("AccountActivation:", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(kvp.Key, Constants.ExtendedDataKeys.CustomerAccountActivationActivatedAtUtc, StringComparison.OrdinalIgnoreCase) &&
                    parameters.MemberKeyStrategy == MergeMemberKeyStrategy.TakeSource)
                {
                    mergedExtendedData[kvp.Key] = kvp.Value;
                }

                continue;
            }

            mergedExtendedData.TryAdd(kvp.Key, kvp.Value);
        }

        // If MemberKey is now linked on the surviving target customer, invalidate any stale pending activation invite keys.
        if (target.MemberKey.HasValue)
        {
            mergedExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
            mergedExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationInviteExpiresAtUtc);
        }

        var mergedFromIds = targetMergedIds
            .Concat(sourceMergedIds)
            .Append(source.Id.ToString("D"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        mergedExtendedData[MergedFromExtendedDataKey] = mergedFromIds;

        var mergedFromEmails = targetMergedEmails
            .Concat(sourceMergedEmails)
            .Append(source.Email?.Trim() ?? string.Empty)
            .Where(e => !string.IsNullOrWhiteSpace(e) && !e.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (mergedFromEmails.Count > 0)
        {
            mergedExtendedData[MergedFromEmailsExtendedDataKey] = mergedFromEmails;
        }

        target.ExtendedData = mergedExtendedData;
        target.DateUpdated = mergedAtUtc;
    }

    private static string? ResolveNotes(
        string? targetNotes,
        string? sourceNotes,
        string sourceEmail,
        MergeNotesStrategy strategy)
    {
        var result = strategy switch
        {
            MergeNotesStrategy.KeepTarget => targetNotes,
            MergeNotesStrategy.TakeSource => sourceNotes,
            _ => CombineNotes(targetNotes, sourceNotes, sourceEmail)
        };

        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        return result.Length > MaxNotesLength ? result[..MaxNotesLength] : result;
    }

    private static string? CombineNotes(string? targetNotes, string? sourceNotes, string sourceEmail)
    {
        if (string.IsNullOrWhiteSpace(sourceNotes))
        {
            return targetNotes;
        }

        if (string.IsNullOrWhiteSpace(targetNotes))
        {
            return sourceNotes;
        }

        return $"{targetNotes.TrimEnd()}\n\n--- Merged from {sourceEmail} ---\n{sourceNotes.Trim()}";
    }

    private static List<string> ExtractStringList(Dictionary<string, object> extendedData, string key)
    {
        List<string> values = [];
        if (!extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return values;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is IEnumerable<string> stringList)
        {
            values.AddRange(stringList.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        else if (unwrapped is IEnumerable<object> objectList)
        {
            foreach (var item in objectList)
            {
                var str = item?.UnwrapJsonElement()?.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    values.Add(str);
                }
            }
        }
        else if (unwrapped is string jsonOrSingle)
        {
            if (jsonOrSingle.StartsWith('['))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string>>(jsonOrSingle);
                    if (parsed != null)
                    {
                        values.AddRange(parsed.Where(s => !string.IsNullOrWhiteSpace(s)));
                    }
                }
                catch (JsonException)
                {
                    values.Add(jsonOrSingle);
                }
            }
            else if (!string.IsNullOrWhiteSpace(jsonOrSingle))
            {
                values.Add(jsonOrSingle);
            }
        }

        return values;
    }

    private static bool HasDistinctMemberKeys(Customer source, Customer target) =>
        source.MemberKey.HasValue &&
        target.MemberKey.HasValue &&
        source.MemberKey.Value != target.MemberKey.Value;

    private static List<CustomerMergeConflictDto> BuildConflicts(Customer source, Customer target)
    {
        List<CustomerMergeConflictDto> conflicts = [];

        if (HasDistinctMemberKeys(source, target))
        {
            conflicts.Add(new CustomerMergeConflictDto
            {
                Field = "memberKey",
                Description = "Both customers are linked to different Umbraco Member accounts. You must choose which member link to keep or clear it.",
                SourceValue = source.MemberKey!.Value.ToString("D"),
                TargetValue = target.MemberKey!.Value.ToString("D"),
                RequiresExplicitResolution = true
            });
        }

        if (source.AcceptsMarketing != target.AcceptsMarketing)
        {
            conflicts.Add(new CustomerMergeConflictDto
            {
                Field = "acceptsMarketing",
                Description = "Marketing opt-in preferences differ between the two accounts.",
                SourceValue = source.AcceptsMarketing ? "Opted in" : "Not opted in",
                TargetValue = target.AcceptsMarketing ? "Opted in" : "Not opted in",
                RequiresExplicitResolution = false
            });
        }

        if (source.HasAccountTerms != target.HasAccountTerms ||
            source.PaymentTermsDays != target.PaymentTermsDays ||
            source.CreditLimit != target.CreditLimit ||
            source.TaxExempt != target.TaxExempt ||
            !string.Equals(source.TaxExemptionNumber, target.TaxExemptionNumber, StringComparison.OrdinalIgnoreCase))
        {
            conflicts.Add(new CustomerMergeConflictDto
            {
                Field = "accountTerms",
                Description = "B2B account terms, credit limit, or tax exemption settings differ.",
                SourceValue = FormatTermsSummary(source),
                TargetValue = FormatTermsSummary(target),
                RequiresExplicitResolution = false
            });
        }

        if (!string.IsNullOrWhiteSpace(source.Notes) && !string.IsNullOrWhiteSpace(target.Notes))
        {
            conflicts.Add(new CustomerMergeConflictDto
            {
                Field = "notes",
                Description = "Both customers have internal notes.",
                SourceValue = source.Notes,
                TargetValue = target.Notes,
                RequiresExplicitResolution = false
            });
        }

        return conflicts;
    }

    /// <summary>The store of each cart of the customer. Quotes are not carts.</summary>
    private static Task<List<Guid?>> GetCartStoreIdsAsync(MerchelloDbContext db, Guid customerId, CancellationToken ct) =>
        db.Baskets.AsNoTracking()
            .Where(b => b.CustomerId == customerId)
            .Where(QuotedBasket.IsOrdinary)
            .Select(b => b.StoreId)
            .ToListAsync(ct);

    private static List<string> BuildWarnings(
        int downloadLinksCount,
        int subscriptionsCount,
        int removedCartCount,
        bool showsOrdersInAccount)
    {
        List<string> warnings = [];

        if (showsOrdersInAccount)
        {
            warnings.Add(
                "The orders of both customers appear in the account that stays linked, also when its holder has not confirmed the email address. Merge only when you know that both are the same person.");
        }

        if (downloadLinksCount > 0)
        {
            warnings.Add(
                $"{downloadLinksCount} digital download link(s) will be reassigned and re-signed with new HMAC tokens for the target customer. Previously emailed download URLs will no longer validate.");
        }

        if (subscriptionsCount > 0)
        {
            warnings.Add(
                $"{subscriptionsCount} subscription(s) will be reassigned to the target customer. Verify external payment provider customer mappings if both accounts used different provider profiles.");
        }

        if (removedCartCount > 0)
        {
            warnings.Add(
                $"The target customer already has an active basket; {removedCartCount} source basket(s) will be removed during merge.");
        }

        return warnings;
    }

    private static string FormatTermsSummary(Customer customer)
    {
        List<string> parts = [];
        if (customer.HasAccountTerms)
        {
            parts.Add(customer.PaymentTermsDays.HasValue ? $"Net {customer.PaymentTermsDays.Value}" : "Account terms enabled");
        }

        if (customer.CreditLimit.HasValue)
        {
            parts.Add($"Credit limit {customer.CreditLimit.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        }

        if (customer.TaxExempt)
        {
            parts.Add(string.IsNullOrWhiteSpace(customer.TaxExemptionNumber)
                ? "Tax exempt"
                : $"Tax exempt ({customer.TaxExemptionNumber})");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "Standard";
    }

    private static async Task<int> CountEligibilityRulesContainingCustomerAsync(
        MerchelloDbContext db,
        Guid customerId,
        CancellationToken ct)
    {
        var count = 0;
        var idLower = customerId.ToString("D");
        var idUpper = idLower.ToUpperInvariant();

        var discounts = await db.Discounts.AsNoTracking()
            .Where(d => d.EligibilityRulesJson != null &&
                        (d.EligibilityRulesJson.Contains(idLower) || d.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);
        foreach (var discount in discounts)
        {
            if (discount.EligibilityRules.Any(r =>
                    r.EligibilityType == DiscountEligibilityType.SpecificCustomers &&
                    r.GetEligibilityIdsList().Contains(customerId)))
            {
                count++;
            }
        }

        var upsells = await db.UpsellRules.AsNoTracking()
            .Where(u => u.EligibilityRulesJson != null &&
                        (u.EligibilityRulesJson.Contains(idLower) || u.EligibilityRulesJson.Contains(idUpper)))
            .ToListAsync(ct);
        foreach (var upsell in upsells)
        {
            if (upsell.EligibilityRules.Any(r =>
                    r.EligibilityType == UpsellEligibilityType.SpecificCustomers &&
                    r.GetEligibilityIdsList().Contains(customerId)))
            {
                count++;
            }
        }

        return count;
    }

    private static string BuildAddressDedupKey(CustomerAddress address) =>
        $"{address.AddressType}|{address.AddressOne?.Trim().ToLowerInvariant()}|{address.AddressTwo?.Trim().ToLowerInvariant()}|{address.TownCity?.Trim().ToLowerInvariant()}|{address.CountyStateCode?.Trim().ToLowerInvariant()}|{address.PostalCode?.Trim().ToLowerInvariant()}|{address.CountryCode?.Trim().ToLowerInvariant()}";

    private static string BuildPaymentMethodDedupKey(Guid? storeId, string providerAlias, string providerMethodId) =>
        $"{(storeId.HasValue ? storeId.Value.ToString("N") : "global")}|{providerAlias.Trim().ToLowerInvariant()}|{providerMethodId.Trim()}";

    private static CustomerListItemDto MapToListItemDto(Customer customer, int orderCount) => new()
    {
        Id = customer.Id,
        Email = customer.Email,
        FirstName = customer.FirstName,
        LastName = customer.LastName,
        Phone = customer.Phone,
        Notes = customer.Notes,
        TaxExempt = customer.TaxExempt,
        TaxExemptionNumber = customer.TaxExemptionNumber,
        MemberKey = customer.MemberKey,
        DateCreated = customer.DateCreated,
        OrderCount = orderCount,
        Tags = customer.Tags,
        IsFlagged = customer.IsFlagged,
        AcceptsMarketing = customer.AcceptsMarketing,
        AcceptsMarketingUpdatedAtUtc = customer.AcceptsMarketingUpdatedAtUtc,
        MarketingConsentSource = customer.MarketingConsentSource,
        MarketingOptInLevel = customer.MarketingOptInLevel,
        HasAccountTerms = customer.HasAccountTerms,
        PaymentTermsDays = customer.PaymentTermsDays,
        CreditLimit = customer.CreditLimit,
        IsAnonymized = customer.IsAnonymized,
        DateAnonymizedUtc = customer.DateAnonymizedUtc
    };
}
