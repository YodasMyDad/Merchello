using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// GDPR / Privacy compliance service for DSAR data exports and right-to-erasure PII anonymization.
/// </summary>
public class CustomerPrivacyService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    AddressFactory addressFactory,
    AuditTrailEntryFactory auditTrailEntryFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<CustomerPrivacyService> logger,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    IEmailAttachmentStorageService? emailAttachmentStorageService = null,
    ICustomerMemberPrivacyService? memberPrivacyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IEnumerable<IDsarExportContributor>? dsarContributors = null,
    ICustomLineItemFileService? customLineItemFileService = null,
    IDraftOrderService? draftOrderService = null,
    IDataSyncArtifactService? dataSyncArtifactService = null,
    IReviewPhotoService? reviewPhotoService = null,
    IStoreContext? storeContext = null) : ICustomerPrivacyService
{
    private const string AnonymizedNamePlaceholder = "Anonymized";
    private const string RedactedPlaceholder = "[Redacted]";
    private const string GdprRedactedNotePlaceholder = "[Redacted for GDPR erasure]";

    /// <summary>Fulfilment references shorter than this are too ambiguous to locate in webhook payloads.</summary>
    private const int MinFulfilmentReferenceMatchLength = 4;

    private static readonly HashSet<string> SensitiveExtendedDataSubstrings =
        ["secret", "token", "password", "hash", "key"];

    private static readonly HashSet<string> InvoicePiiExtendedDataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaxExemptionNumber",
        "PaymentLinkUrl",
        "PaymentLinkCreatedBy"
    };

    private static readonly HashSet<string> LineItemAndOrderPiiExtendedDataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "RecipientEmail",
        "RecipientName",
        "PersonalMessage",
        "GiftCardRecipientEmail",
        "GiftCardRecipientName",
        "GiftCardPersonalMessage",
        "CustomerEmail",
        "CustomerName",
        "CustomerPhone",
        "BillingEmail",
        "ShippingEmail",
        "IpAddress",
        "UserAgent"
    };

    private static readonly HashSet<string> OutboundDeliveryPiiKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "cc",
        "bcc",
        "replyTo",
        "attachments",
        "attachmentNames",
        "listUnsubscribeUrl"
    };

    private bool IsRestrictedStoreSubsetScope() =>
        storeContext?.GetScopeFilter() is { IsAllStores: true, AllowedStoreIds: not null };

    /// <inheritdoc />
    public async Task<CrudResult<CustomerPrivacySummaryDto>> GetPrivacySummaryAsync(
        Guid customerId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerPrivacySummaryDto>();

        if (IsRestrictedStoreSubsetScope())
        {
            result.AddErrorMessage("Cross-store customer privacy operations require Administrator access or access to all active stores.");
            return result;
        }

        Customer? customer;
        CustomerPrivacySummaryDto? summary;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customer, summary) = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Customers.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (found == null)
                {
                    return ((Customer?)null, (CustomerPrivacySummaryDto?)null);
                }

                var normalizedEmail = found.Email.Trim().ToLowerInvariant();

                var invoices = await db.Invoices.AsNoTracking()
                    .Where(i => i.CustomerId == customerId)
                    .Select(i => new { i.Id, i.InvoiceNumber, i.IsDeleted, i.IsCancelled })
                    .ToListAsync(ct);

                var invoiceIds = invoices.Select(i => i.Id).ToList();
                var activeInvoiceIds = invoices
                    .Where(i => !i.IsDeleted && !i.IsCancelled)
                    .Select(i => i.Id)
                    .ToList();

                var openOrderInvoiceIds = new List<Guid>();
                foreach (var chunk in activeInvoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Orders.AsNoTracking()
                        .Where(o => chunkIds.Contains(o.InvoiceId) &&
                                    o.Status != OrderStatus.Completed &&
                                    o.Status != OrderStatus.Cancelled)
                        .Select(o => o.InvoiceId)
                        .ToListAsync(ct);
                    openOrderInvoiceIds.AddRange(batch);
                }

                var invoiceNumberLookup = invoices.ToDictionary(i => i.Id, i => i.InvoiceNumber);
                var openOrderInvoiceNumbers = openOrderInvoiceIds
                    .Distinct()
                    .Select(id => invoiceNumberLookup.GetValueOrDefault(id) ?? id.ToString("D"))
                    .ToList();

                var orderIds = new List<Guid>();
                foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Orders.AsNoTracking()
                        .Where(o => chunkIds.Contains(o.InvoiceId))
                        .Select(o => o.Id)
                        .ToListAsync(ct);
                    orderIds.AddRange(batch);
                }

                var shipmentIds = new List<Guid>();
                foreach (var chunk in orderIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Shipments.AsNoTracking()
                        .Where(s => chunkIds.Contains(s.OrderId))
                        .Select(s => s.Id)
                        .ToListAsync(ct);
                    shipmentIds.AddRange(batch);
                }

                var paymentIds = new List<Guid>();
                foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Payments.AsNoTracking()
                        .Where(p => chunkIds.Contains(p.InvoiceId))
                        .Select(p => p.Id)
                        .ToListAsync(ct);
                    paymentIds.AddRange(batch);
                }

                var addressCount = await db.CustomerAddresses.AsNoTracking()
                    .CountAsync(a => a.CustomerId == customerId, ct);
                var savedPaymentMethodCount = await db.SavedPaymentMethods.AsNoTracking()
                    .CountAsync(m => m.CustomerId == customerId, ct);
                var segmentCount = await db.CustomerSegmentMembers.AsNoTracking()
                    .CountAsync(m => m.CustomerId == customerId, ct);
                var basketIds = await db.Baskets.AsNoTracking()
                    .Where(b => b.CustomerId == customerId)
                    .Select(b => b.Id)
                    .ToListAsync(ct);
                var basketCount = basketIds.Count;
                var abandonedCheckoutIds = await db.AbandonedCheckouts.AsNoTracking()
                    .Where(a => a.CustomerId == customerId ||
                                (a.Email != null && a.Email.ToLower() == normalizedEmail))
                    .Select(a => a.Id)
                    .ToListAsync(ct);
                var abandonedCount = abandonedCheckoutIds.Count;
                var downloadLinkIds = (await db.DownloadLinks.AsNoTracking()
                        .Where(d => d.CustomerId == customerId)
                        .Select(d => d.Id)
                        .ToListAsync(ct))
                    .ToHashSet();
                foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.DownloadLinks.AsNoTracking()
                        .Where(d => chunkIds.Contains(d.InvoiceId))
                        .Select(d => d.Id)
                        .ToListAsync(ct);
                    foreach (var id in batch)
                    {
                        downloadLinkIds.Add(id);
                    }
                }
                var downloadLinkCount = downloadLinkIds.Count;
                var returnIds = await db.Returns.AsNoTracking()
                    .Where(r => r.CustomerId == customerId)
                    .Select(r => r.Id)
                    .ToListAsync(ct);
                var returnCount = returnIds.Count;

                var subscriptions = await db.Subscriptions.AsNoTracking()
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => new { s.Id, s.Status })
                    .ToListAsync(ct);
                var subscriptionIds = subscriptions.Select(s => s.Id).ToList();
                var activeSubscriptionCount = subscriptions.Count(s => IsActiveSubscriptionStatus(s.Status));

                var giftCards = await db.GiftCards.AsNoTracking()
                    .Where(gc => gc.PurchasedByCustomerId == customerId ||
                                 gc.IssuedToCustomerId == customerId ||
                                 (gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedEmail))
                    .Select(gc => new { gc.Id, gc.PurchasedByCustomerId, gc.IssuedToCustomerId, gc.CurrentBalance })
                    .ToListAsync(ct);
                var giftCardIds = giftCards.Select(gc => gc.Id).ToList();
                var activeBalanceGiftCards = giftCards.Count(gc =>
                    (gc.PurchasedByCustomerId == customerId || gc.IssuedToCustomerId == customerId) &&
                    gc.CurrentBalance > 0m);

                var draftOrderRows = await db.DraftOrders.AsNoTracking()
                    .Where(d => d.CustomerId == customerId ||
                                (d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail) ||
                                (d.BillingAddress.Email != null && d.BillingAddress.Email.ToLower() == normalizedEmail) ||
                                (d.ShippingAddress.Email != null && d.ShippingAddress.Email.ToLower() == normalizedEmail))
                    .Select(d => new { d.Id, d.Status })
                    .ToListAsync(ct);
                var draftOrderIds = draftOrderRows.Select(d => d.Id).ToList();
                var openDraftOrderCount = draftOrderRows.Count(d =>
                    d.Status is DraftOrderStatus.Open or DraftOrderStatus.LinkSent);

                var discountUsageCount = await db.DiscountUsages.AsNoTracking()
                    .CountAsync(du => du.CustomerId == customerId, ct);

                var backInStockIds = await db.BackInStockSubscriptions.AsNoTracking()
                    .Where(b => b.CustomerId == customerId ||
                                (!string.IsNullOrEmpty(normalizedEmail) && b.NormalizedEmail == normalizedEmail))
                    .Select(b => b.Id)
                    .ToListAsync(ct);

                var matchingOutboundIds = await GetMatchingOutboundDeliveryIdsAsync(
                    db,
                    customerId,
                    invoiceIds,
                    orderIds,
                    shipmentIds,
                    paymentIds,
                    abandonedCheckoutIds,
                    basketIds,
                    string.IsNullOrWhiteSpace(normalizedEmail) ? [] : [normalizedEmail],
                    emailOnly: true,
                    ct,
                    draftOrderIds,
                    giftCardIds,
                    subscriptionIds,
                    returnIds: returnIds,
                    backInStockSubscriptionIds: backInStockIds);
                var outboundCount = matchingOutboundIds.Count;

                List<string> hardDeleteBlockers = [];
                if (invoices.Count > 0) hardDeleteBlockers.Add($"{invoices.Count} invoice(s)");
                if (subscriptions.Count > 0) hardDeleteBlockers.Add($"{subscriptions.Count} subscription(s)");
                if (returnCount > 0) hardDeleteBlockers.Add($"{returnCount} return(s)");
                if (activeBalanceGiftCards > 0) hardDeleteBlockers.Add($"{activeBalanceGiftCards} active gift card(s) with balance");
                if (openDraftOrderCount > 0) hardDeleteBlockers.Add($"{openDraftOrderCount} open draft order(s)");

                List<string> erasureBlockers = [];
                if (found.IsAnonymized)
                {
                    erasureBlockers.Add("Customer has already been anonymized.");
                }

                if (activeSubscriptionCount > 0)
                {
                    erasureBlockers.Add($"{activeSubscriptionCount} active subscription(s) must be cancelled or ended before erasure.");
                }

                var fullName = $"{found.FirstName} {found.LastName}".Trim();

                var dto = new CustomerPrivacySummaryDto
                {
                    CustomerId = found.Id,
                    Email = found.Email,
                    FullName = string.IsNullOrWhiteSpace(fullName) ? null : fullName,
                    IsAnonymized = found.IsAnonymized,
                    DateAnonymizedUtc = found.DateAnonymizedUtc,
                    AnonymizedBy = found.AnonymizedBy,
                    InvoiceCount = invoices.Count,
                    OpenOrderCount = openOrderInvoiceIds.Count,
                    OpenOrderInvoiceNumbers = openOrderInvoiceNumbers,
                    AddressCount = addressCount,
                    SavedPaymentMethodCount = savedPaymentMethodCount,
                    SegmentMembershipCount = segmentCount,
                    BasketCount = basketCount,
                    AbandonedCheckoutCount = abandonedCount,
                    DownloadLinkCount = downloadLinkCount,
                    ReturnCount = returnCount,
                    SubscriptionCount = subscriptions.Count,
                    ActiveSubscriptionCount = activeSubscriptionCount,
                    GiftCardCount = giftCards.Count,
                    ActiveBalanceGiftCardCount = activeBalanceGiftCards,
                    DiscountUsageCount = discountUsageCount,
                    DraftOrderCount = draftOrderRows.Count,
                    OutboundCommunicationCount = outboundCount,
                    HasLinkedMember = found.MemberKey.HasValue,
                    LinkedMemberKey = found.MemberKey,
                    CanHardDelete = hardDeleteBlockers.Count == 0,
                    HardDeleteBlockers = hardDeleteBlockers,
                    CanErase = erasureBlockers.Count == 0,
                    ErasureBlockers = erasureBlockers
                };

                return (found, dto);
            });
            scope.Complete();
        }

        if (customer == null || summary == null)
        {
            result.AddErrorMessage("Customer not found.");
            return result;
        }

        if (customer.MemberKey.HasValue && memberPrivacyService != null)
        {
            summary.LinkedMember = await memberPrivacyService.GetMemberSummaryAsync(customer.MemberKey.Value, ct);
        }

        result.ResultObject = summary;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomerDsarExportDto>> ExportCustomerDataAsync(
        ExportCustomerDataParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerDsarExportDto>();

        if (IsRestrictedStoreSubsetScope())
        {
            result.AddErrorMessage("Cross-store customer DSAR exports require Administrator access or access to all active stores.");
            return result;
        }

        Customer? customer;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            customer = await readScope.ExecuteWithContextAsync(async db =>
                await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == parameters.CustomerId, ct));
            readScope.Complete();
        }

        if (customer == null)
        {
            result.AddErrorMessage("Customer not found.");
            return result;
        }

        var exportingNotification = new CustomerDataExportingNotification(customer, parameters);
        if (await notificationPublisher.PublishCancelableAsync(exportingNotification, ct))
        {
            result.AddErrorMessage(exportingNotification.CancelReason ?? "Customer data export cancelled.");
            return result;
        }

        var exportedAtUtc = DateTime.UtcNow;
        var storeName = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store?.Name
            : null;

        CustomerDsarExportDto exportPackage;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            exportPackage = await scope.ExecuteWithContextAsync(async db =>
            {
                var normalizedEmail = customer.Email.Trim().ToLowerInvariant();
                var mergedFromCustomerIds = ExtractMergedFromCustomerIds(customer.ExtendedData);
                var allCustomerAuditIds = mergedFromCustomerIds.Append(customer.Id).Distinct().ToList();
                var dsarHistoricalEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(customer.Email))
                {
                    dsarHistoricalEmails.Add(customer.Email.Trim());
                }
                foreach (var mergedEmail in ExtractMergedFromEmails(customer.ExtendedData))
                {
                    if (!string.IsNullOrWhiteSpace(mergedEmail))
                    {
                        dsarHistoricalEmails.Add(mergedEmail.Trim());
                    }
                }
                await HarvestCustomerOwnedHistoricalEmailsAsync(db, customer.Id, allCustomerAuditIds, dsarHistoricalEmails, ct);

                List<ExternalProcessorChecklistItemDto> externalSystems = [];
                var seenExternalRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var addresses = await db.CustomerAddresses.AsNoTracking()
                    .Where(a => a.CustomerId == customer.Id)
                    .OrderByDescending(a => a.IsDefault)
                    .ThenBy(a => a.DateCreated)
                    .Select(a => new CustomerAddressDto
                    {
                        Id = a.Id,
                        CustomerId = a.CustomerId,
                        Label = a.Label,
                        AddressType = a.AddressType,
                        IsDefault = a.IsDefault,
                        Name = a.Name,
                        Company = a.Company,
                        AddressOne = a.AddressOne,
                        AddressTwo = a.AddressTwo,
                        TownCity = a.TownCity,
                        CountyState = a.CountyState,
                        RegionCode = a.CountyStateCode,
                        PostalCode = a.PostalCode,
                        Country = a.Country,
                        CountryCode = a.CountryCode,
                        Phone = a.Phone,
                        DateCreated = a.DateCreated
                    })
                    .ToListAsync(ct);

                var segmentMemberships = await db.CustomerSegmentMembers.AsNoTracking()
                    .Include(m => m.Segment)
                    .Where(m => m.CustomerId == customer.Id)
                    .OrderBy(m => m.DateAdded)
                    .Select(m => new DsarSegmentMembershipDto
                    {
                        SegmentId = m.SegmentId,
                        Name = m.Segment.Name,
                        SegmentType = m.Segment.SegmentType.ToString(),
                        DateAddedUtc = m.DateAdded
                    })
                    .ToListAsync(ct);

                var invoices = await db.Invoices.AsNoTracking()
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.Shipments)
                    .Include(i => i.Payments)
                    .AsSplitQuery()
                    .Where(i => i.CustomerId == customer.Id)
                    .OrderByDescending(i => i.DateCreated)
                    .ToListAsync(ct);

                var invoiceIds = invoices.Select(i => i.Id).ToList();
                foreach (var inv in invoices)
                {
                    if (!string.IsNullOrWhiteSpace(inv.BillingAddress?.Email))
                    {
                        dsarHistoricalEmails.Add(inv.BillingAddress.Email.Trim());
                    }
                    if (!string.IsNullOrWhiteSpace(inv.ShippingAddress?.Email))
                    {
                        dsarHistoricalEmails.Add(inv.ShippingAddress.Email.Trim());
                    }
                }
                var normalizedDsarHistoricalEmails = dsarHistoricalEmails
                    .Select(e => e.ToLowerInvariant())
                    .Where(e => !string.IsNullOrWhiteSpace(e) && !e.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var orderIds = invoices.SelectMany(i => i.Orders ?? []).Select(o => o.Id).ToList();
                var shipmentIds = invoices.SelectMany(i => i.Orders ?? []).SelectMany(o => o.Shipments ?? []).Select(s => s.Id).ToList();
                var paymentIds = invoices.SelectMany(i => i.Payments ?? []).Select(p => p.Id).ToList();

                List<DsarInvoiceDto> invoiceDtos = [];
                foreach (var invoice in invoices)
                {
                    CollectInvoiceExternalSystems(invoice, externalSystems, seenExternalRefs);

                    var filteredNotes = (invoice.Notes ?? [])
                        .Where(n => parameters.IncludeInternalNotes || n.VisibleToCustomer)
                        .Select(n => new DsarInvoiceNoteDto
                        {
                            DateCreatedUtc = n.DateCreated,
                            VisibleToCustomer = n.VisibleToCustomer,
                            Description = n.Description
                        })
                        .ToList();

                    var orderDtos = (invoice.Orders ?? []).Select(o =>
                    {
                        if (!string.IsNullOrWhiteSpace(o.FulfilmentProviderReference))
                        {
                            AddExternalRef(
                                externalSystems,
                                seenExternalRefs,
                                "Fulfilment / 3PL",
                                o.ShippingProviderKey ?? "FulfilmentProvider",
                                o.FulfilmentProviderReference,
                                "3PL fulfilment order reference held by external warehouse partner.");
                        }

                        return new DsarOrderDto
                        {
                            Id = o.Id,
                            Status = o.Status.ToString(),
                            ShippingServiceName = o.ShippingServiceName,
                            ShippingCost = o.ShippingCost,
                            RequestedDeliveryDateUtc = o.RequestedDeliveryDate,
                            ShippedDateUtc = o.ShippedDate,
                            CompletedDateUtc = o.CompletedDate,
                            CancelledDateUtc = o.CancelledDate,
                            LineItems = (o.LineItems ?? []).Select(li =>
                            {
                                var customProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(li.CustomPropertiesJson);
                                return new DsarLineItemDto
                                {
                                    Id = li.Id,
                                    Sku = li.Sku,
                                    Name = li.Name,
                                    LineItemType = li.LineItemType.ToString(),
                                    Quantity = li.Quantity,
                                    UnitAmount = li.Amount,
                                    TaxRate = li.TaxRate,
                                    CustomProperties = customProps.Count > 0 ? customProps : null
                                };
                            }).ToList(),
                            Shipments = (o.Shipments ?? []).Select(s => new DsarShipmentDto
                            {
                                Id = s.Id,
                                Status = s.Status.ToString(),
                                ShipmentType = s.ShipmentType.ToString(),
                                Carrier = s.Carrier,
                                TrackingNumber = s.TrackingNumber,
                                TrackingUrl = s.TrackingUrl,
                                Address = MapAddressToDto(s.Address),
                                DateCreatedUtc = s.DateCreated,
                                ShippedDateUtc = s.ShippedDate,
                                ActualDeliveryDateUtc = s.ActualDeliveryDate,
                                ReadyForPickupDateUtc = s.ReadyForPickupDate,
                                PickedUpDateUtc = s.PickedUpDate,
                                PickedUpBy = s.PickedUpBy
                            }).ToList()
                        };
                    }).ToList();

                    var paymentDtos = (invoice.Payments ?? []).Select(p => new DsarPaymentDto
                    {
                        Id = p.Id,
                        PaymentType = p.PaymentType.ToString(),
                        Amount = p.Amount,
                        CurrencyCode = p.CurrencyCode,
                        PaymentProviderAlias = p.PaymentProviderAlias,
                        PaymentMethod = p.PaymentMethod,
                        TransactionId = p.TransactionId,
                        PaymentSuccess = p.PaymentSuccess,
                        RefundReason = p.RefundReason,
                        DateCreatedUtc = p.DateCreated
                    }).ToList();

                    invoiceDtos.Add(new DsarInvoiceDto
                    {
                        Id = invoice.Id,
                        InvoiceNumber = invoice.InvoiceNumber,
                        Channel = invoice.Channel,
                        PurchaseOrder = invoice.PurchaseOrder,
                        CustomerNote = invoice.CustomerNote,
                        DeliveryInstructions = invoice.DeliveryInstructions,
                        IsGift = invoice.IsGift,
                        GiftMessage = invoice.GiftMessage,
                        UtmSource = invoice.UtmSource,
                        UtmMedium = invoice.UtmMedium,
                        UtmCampaign = invoice.UtmCampaign,
                        UtmTerm = invoice.UtmTerm,
                        UtmContent = invoice.UtmContent,
                        ClickId = invoice.ClickId,
                        ReferringSite = invoice.ReferringSite,
                        LandingPage = invoice.LandingPage,
                        CurrencyCode = invoice.CurrencyCode,
                        SubTotal = invoice.SubTotal,
                        Discount = invoice.Discount,
                        Tax = invoice.Tax,
                        Total = invoice.Total,
                        IsCancelled = invoice.IsCancelled,
                        DueDateUtc = invoice.DueDate,
                        DateCreatedUtc = invoice.DateCreated,
                        BillingAddress = MapAddressToDto(invoice.BillingAddress),
                        ShippingAddress = MapAddressToDto(invoice.ShippingAddress),
                        Orders = orderDtos,
                        Payments = paymentDtos,
                        Notes = filteredNotes
                    });
                }

                var savedMethods = await db.SavedPaymentMethods.AsNoTracking()
                    .Where(m => m.CustomerId == customer.Id)
                    .OrderByDescending(m => m.IsDefault)
                    .ThenByDescending(m => m.DateCreated)
                    .ToListAsync(ct);

                List<DsarSavedPaymentMethodDto> savedMethodDtos = [];
                foreach (var m in savedMethods)
                {
                    if (!string.IsNullOrWhiteSpace(m.ProviderCustomerId))
                    {
                        AddExternalRef(
                            externalSystems,
                            seenExternalRefs,
                            "Payment Gateway",
                            m.ProviderAlias,
                            "External customer profile",
                            "Payment gateway customer profile associated with vaulted payment method.");
                    }

                    savedMethodDtos.Add(new DsarSavedPaymentMethodDto
                    {
                        Id = m.Id,
                        ProviderAlias = m.ProviderAlias,
                        MethodType = m.MethodType.ToString(),
                        DisplayLabel = m.DisplayLabel,
                        CardBrand = m.CardBrand,
                        Last4 = m.Last4,
                        ExpiryMonth = m.ExpiryMonth,
                        ExpiryYear = m.ExpiryYear,
                        BillingName = m.BillingName,
                        BillingEmail = m.BillingEmail,
                        IsDefault = m.IsDefault,
                        ConsentDateUtc = m.ConsentDateUtc,
                        ConsentIpAddress = m.ConsentIpAddress,
                        DateCreatedUtc = m.DateCreated,
                        DateLastUsedUtc = m.DateLastUsed
                    });
                }

                var basketsById = (await db.Baskets.AsNoTracking()
                        .Where(b => b.CustomerId == customer.Id)
                        .ToListAsync(ct))
                    .ToDictionary(b => b.Id);

                if (normalizedDsarHistoricalEmails.Count > 0)
                {
                    var guestBaskets = await FindEmailMatchedGuestBasketsAsync(
                        db,
                        normalizedDsarHistoricalEmails,
                        asNoTracking: true,
                        ct);
                    foreach (var guestBasket in guestBaskets)
                    {
                        basketsById.TryAdd(guestBasket.Id, guestBasket);
                    }
                }

                var baskets = basketsById.Values
                    .OrderByDescending(b => b.DateUpdated)
                    .ToList();

                var basketDtos = baskets.Select(b =>
                {
                    var basketCustomProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(b.CustomPropertiesJson);
                    return new DsarBasketDto
                    {
                        Id = b.Id,
                        Currency = b.Currency,
                        SubTotal = b.SubTotal,
                        Tax = b.Tax,
                        Total = b.Total,
                        ItemCount = b.LineItems?.Sum(li => li.Quantity) ?? 0,
                        LineItems = (b.LineItems ?? []).Select(li =>
                        {
                            var liCustomProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(li.CustomPropertiesJson);
                            return new DsarLineItemDto
                            {
                                Id = li.Id,
                                Sku = li.Sku,
                                Name = li.Name,
                                LineItemType = li.LineItemType.ToString(),
                                Quantity = li.Quantity,
                                UnitAmount = li.Amount,
                                TaxRate = li.TaxRate,
                                CustomProperties = liCustomProps.Count > 0 ? liCustomProps : null
                            };
                        }).ToList(),
                        CustomProperties = basketCustomProps.Count > 0 ? basketCustomProps : null,
                        BillingAddress = b.BillingAddress != null ? MapAddressToDto(b.BillingAddress) : null,
                        ShippingAddress = b.ShippingAddress != null ? MapAddressToDto(b.ShippingAddress) : null,
                        CustomerNote = b.CustomerNote,
                        DeliveryInstructions = b.DeliveryInstructions,
                        IsGift = b.IsGift,
                        GiftMessage = b.GiftMessage,
                        UtmSource = b.UtmSource,
                        UtmMedium = b.UtmMedium,
                        UtmCampaign = b.UtmCampaign,
                        UtmTerm = b.UtmTerm,
                        UtmContent = b.UtmContent,
                        ClickId = b.ClickId,
                        ReferringSite = b.ReferringSite,
                        LandingPage = b.LandingPage,
                        DateCreatedUtc = b.DateCreated,
                        DateUpdatedUtc = b.DateUpdated
                    };
                }).ToList();

                var basketIds = baskets.Select(b => b.Id).ToList();

                var abandonedCheckoutEntities = await db.AbandonedCheckouts.AsNoTracking()
                    .Where(a => a.CustomerId == customer.Id ||
                                (a.Email != null && normalizedDsarHistoricalEmails.Contains(a.Email.ToLower())))
                    .OrderByDescending(a => a.DateCreated)
                    .ToListAsync(ct);

                var abandonedCheckoutIds = abandonedCheckoutEntities.Select(a => a.Id).ToList();
                var abandonedCheckouts = abandonedCheckoutEntities.Select(a => new DsarAbandonedCheckoutDto
                {
                    Id = a.Id,
                    Status = a.Status.ToString(),
                    Email = a.Email,
                    CustomerName = a.CustomerName,
                    AcceptsMarketing = a.AcceptsMarketing,
                    IsUnsubscribed = a.IsUnsubscribed,
                    DateUnsubscribedUtc = a.DateUnsubscribedUtc,
                    BasketTotal = a.BasketTotal,
                    CurrencyCode = a.CurrencyCode,
                    ItemCount = a.ItemCount,
                    RecoveryEmailsSent = a.RecoveryEmailsSent,
                    DateCreatedUtc = a.DateCreated,
                    LastActivityUtc = a.LastActivityUtc,
                    DateAbandonedUtc = a.DateAbandoned,
                    DateRecoveredUtc = a.DateRecovered,
                    DateConvertedUtc = a.DateConverted,
                    BillingAddress = TryDeserializeAddressFromExtendedData(a.ExtendedData, "BillingAddressJson"),
                    ShippingAddress = TryDeserializeAddressFromExtendedData(a.ExtendedData, "ShippingAddressJson"),
                    LineItems = AbandonedCheckoutService.DeserializeLineItemSnapshots(a.ExtendedData)
                }).ToList();

                var downloadLinkById = new Dictionary<Guid, DsarDownloadLinkDto>();
                var customerLinks = await db.DownloadLinks.AsNoTracking()
                    .Where(d => d.CustomerId == customer.Id)
                    .Select(d => new DsarDownloadLinkDto
                    {
                        Id = d.Id,
                        InvoiceId = d.InvoiceId,
                        FileName = d.FileName,
                        DownloadCount = d.DownloadCount,
                        MaxDownloads = d.MaxDownloads,
                        ExpiresUtc = d.ExpiresUtc,
                        LastDownloadUtc = d.LastDownloadUtc,
                        DateCreatedUtc = d.DateCreated
                    })
                    .ToListAsync(ct);
                foreach (var link in customerLinks)
                {
                    downloadLinkById[link.Id] = link;
                }

                foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var invoiceLinks = await db.DownloadLinks.AsNoTracking()
                        .Where(d => chunkIds.Contains(d.InvoiceId))
                        .Select(d => new DsarDownloadLinkDto
                        {
                            Id = d.Id,
                            InvoiceId = d.InvoiceId,
                            FileName = d.FileName,
                            DownloadCount = d.DownloadCount,
                            MaxDownloads = d.MaxDownloads,
                            ExpiresUtc = d.ExpiresUtc,
                            LastDownloadUtc = d.LastDownloadUtc,
                            DateCreatedUtc = d.DateCreated
                        })
                        .ToListAsync(ct);
                    foreach (var link in invoiceLinks)
                    {
                        downloadLinkById[link.Id] = link;
                    }
                }

                var downloadLinks = downloadLinkById.Values
                    .OrderByDescending(d => d.DateCreatedUtc)
                    .ToList();

                var returnEntities = await db.Returns.AsNoTracking()
                    .Include(r => r.LineItems!)
                        .ThenInclude(li => li.ReturnReason)
                    .Where(r => r.CustomerId == customer.Id)
                    .OrderByDescending(r => r.DateRequested)
                    .ToListAsync(ct);

                var returns = returnEntities
                    .Select(r => new DsarReturnDto
                    {
                        Id = r.Id,
                        InvoiceId = r.InvoiceId,
                        RmaNumber = r.RmaNumber,
                        Status = r.Status.ToString(),
                        ReturnType = r.ReturnType.ToString(),
                        CustomerNotes = r.CustomerNotes,
                        RefundAmount = r.RefundAmount,
                        RestockingFee = r.RestockingFee,
                        CurrencyCode = r.CurrencyCode,
                        Carrier = r.Carrier,
                        TrackingNumber = r.TrackingNumber,
                        DateRequestedUtc = r.DateRequested,
                        DateInTransitUtc = r.DateInTransit,
                        DateCompletedUtc = r.DateCompleted,
                        LineItems = (r.LineItems ?? []).Select(li => new DsarReturnLineItemDto
                        {
                            Id = li.Id,
                            Sku = li.Sku,
                            Name = li.Name,
                            QuantityRequested = li.QuantityRequested,
                            QuantityReceived = li.QuantityReceived,
                            ReturnReasonName = li.ReturnReason?.Name,
                            CustomerComments = li.CustomerComments
                        }).ToList()
                    })
                    .ToList();

                var subscriptions = await db.Subscriptions.AsNoTracking()
                    .Where(s => s.CustomerId == customer.Id)
                    .OrderByDescending(s => s.DateCreated)
                    .ToListAsync(ct);

                List<DsarSubscriptionDto> subscriptionDtos = [];
                foreach (var s in subscriptions)
                {
                    if (!string.IsNullOrWhiteSpace(s.ProviderCustomerId))
                    {
                        AddExternalRef(
                            externalSystems,
                            seenExternalRefs,
                            "Subscription Provider",
                            s.PaymentProviderAlias,
                            "External customer profile",
                            "External subscription billing customer profile.");
                    }

                    subscriptionDtos.Add(new DsarSubscriptionDto
                    {
                        Id = s.Id,
                        PlanName = s.PlanName,
                        Status = s.Status.ToString(),
                        PaymentProviderAlias = s.PaymentProviderAlias,
                        BillingInterval = s.BillingInterval.ToString(),
                        BillingIntervalCount = s.BillingIntervalCount,
                        Amount = s.Amount,
                        CurrencyCode = s.CurrencyCode,
                        Quantity = s.Quantity,
                        CurrentPeriodStartUtc = s.CurrentPeriodStart,
                        CurrentPeriodEndUtc = s.CurrentPeriodEnd,
                        NextBillingDateUtc = s.NextBillingDate,
                        CancelledAtUtc = s.CancelledAt,
                        CancellationReason = s.CancellationReason,
                        ShippingAddress = s.ShippingAddress != null ? MapAddressToDto(s.ShippingAddress) : null,
                        DateCreatedUtc = s.DateCreated
                    });
                }

                var giftCards = await db.GiftCards.AsNoTracking()
                    .Where(gc => gc.PurchasedByCustomerId == customer.Id ||
                                 gc.IssuedToCustomerId == customer.Id ||
                                 (gc.RecipientEmail != null && normalizedDsarHistoricalEmails.Contains(gc.RecipientEmail.ToLower())))
                    .OrderByDescending(gc => gc.DateCreated)
                    .ToListAsync(ct);

                var giftCardDtos = giftCards.Select(gc =>
                {
                    var isRecipient = gc.IssuedToCustomerId == customer.Id ||
                                      (!string.IsNullOrWhiteSpace(gc.RecipientEmail) &&
                                       dsarHistoricalEmails.Contains(gc.RecipientEmail.Trim()));
                    var isPurchaser = gc.PurchasedByCustomerId == customer.Id;
                    var role = isPurchaser && isRecipient ? "PurchaserAndRecipient" : isRecipient ? "Recipient" : "Purchaser";

                    return new DsarGiftCardDto
                    {
                        Id = gc.Id,
                        Role = role,
                        Status = gc.Status.ToString(),
                        InitialBalance = gc.InitialBalance,
                        CurrentBalance = gc.CurrentBalance,
                        CurrencyCode = gc.CurrencyCode,
                        // Only include recipient personal data if the requesting customer IS the recipient
                        RecipientEmail = isRecipient ? gc.RecipientEmail : null,
                        RecipientName = isRecipient ? gc.RecipientName : null,
                        PersonalMessage = isRecipient ? gc.PersonalMessage : null,
                        ActivationDateUtc = gc.ActivationDate,
                        ExpirationDateUtc = gc.ExpirationDate,
                        DateCreatedUtc = gc.DateCreated
                    };
                }).ToList();

                var discountUsages = await db.DiscountUsages.AsNoTracking()
                    .Include(du => du.Discount)
                    .Where(du => du.CustomerId == customer.Id)
                    .OrderByDescending(du => du.DateCreated)
                    .Select(du => new DsarDiscountUsageDto
                    {
                        Id = du.Id,
                        DiscountId = du.DiscountId,
                        DiscountName = du.Discount.Name,
                        DiscountCode = du.Discount.Code,
                        InvoiceId = du.InvoiceId,
                        Amount = du.Amount,
                        DateCreatedUtc = du.DateCreated
                    })
                    .ToListAsync(ct);

                var backInStockEntities = await db.BackInStockSubscriptions.AsNoTracking()
                    .Include(b => b.Product)
                    .Include(b => b.ProductRoot)
                    .Where(b => b.CustomerId == customer.Id ||
                                normalizedDsarHistoricalEmails.Contains(b.NormalizedEmail))
                    .OrderByDescending(b => b.DateCreatedUtc)
                    .ToListAsync(ct);
                var dsarBackInStockIds = backInStockEntities.Select(b => b.Id).ToList();
                var backInStockDtos = backInStockEntities.Select(b => new DsarBackInStockSubscriptionDto
                {
                    Id = b.Id,
                    ProductId = b.ProductId,
                    ProductName = b.ProductRoot?.RootName ?? b.Product?.Name,
                    Sku = b.Product?.Sku,
                    Email = b.Email,
                    Status = b.Status.ToString(),
                    Culture = b.Culture,
                    DateCreatedUtc = b.DateCreatedUtc,
                    NotifiedAtUtc = b.NotifiedAtUtc,
                    UnsubscribedAtUtc = b.UnsubscribedAtUtc,
                    ExpiredAtUtc = b.ExpiredAtUtc
                }).ToList();

                var marketingConsentHistory = await db.AuditTrailEntries.AsNoTracking()
                    .Where(e => e.EntityType == "Customer" &&
                                allCustomerAuditIds.Contains(e.EntityId) &&
                                e.Source == "MarketingConsent")
                    .OrderByDescending(e => e.DateCreated)
                    .Select(e => new DsarAuditTrailEntryDto
                    {
                        Id = e.Id,
                        EntityType = e.EntityType,
                        EntityId = e.EntityId,
                        Action = e.Action.ToString(),
                        Source = e.Source,
                        ActionDescription = e.ActionDescription,
                        OldValue = e.OldValue,
                        NewValue = e.NewValue,
                        IpAddress = e.IpAddress,
                        UserAgent = e.UserAgent,
                        DateCreatedUtc = e.DateCreated
                    })
                    .ToListAsync(ct);

                List<DsarAuditTrailEntryDto> auditTrailEntries = [];
                List<DsarOutboundCommunicationDto> communications = [];
                if (parameters.IncludeOperationalLogs)
                {
                    var rawCustomerAuditEntries = await db.AuditTrailEntries.AsNoTracking()
                        .Where(e => (e.EntityType == "Customer" && allCustomerAuditIds.Contains(e.EntityId)) ||
                                    (e.ParentEntityType == "Customer" && e.ParentEntityId.HasValue && allCustomerAuditIds.Contains(e.ParentEntityId.Value)))
                        .OrderByDescending(e => e.DateCreated)
                        .ToListAsync(ct);

                    auditTrailEntries = rawCustomerAuditEntries
                        .Select(e => new DsarAuditTrailEntryDto
                        {
                            Id = e.Id,
                            EntityType = e.EntityType,
                            EntityId = e.EntityId,
                            Action = e.Action.ToString(),
                            Source = e.Source,
                            ActionDescription = e.ActionDescription,
                            OldValue = parameters.IncludeInternalNotes || string.Equals(e.Source, "MarketingConsent", StringComparison.OrdinalIgnoreCase)
                                ? e.OldValue
                                : null,
                            NewValue = parameters.IncludeInternalNotes || string.Equals(e.Source, "MarketingConsent", StringComparison.OrdinalIgnoreCase)
                                ? e.NewValue
                                : null,
                            IpAddress = e.IpAddress,
                            UserAgent = e.UserAgent,
                            DateCreatedUtc = e.DateCreated
                        })
                        .ToList();

                    var dsarDraftOrderIds = await db.DraftOrders.AsNoTracking()
                        .Where(d => d.CustomerId == customer.Id ||
                                    (d.CustomerId == null && normalizedDsarHistoricalEmails.Count > 0 &&
                                     ((d.CustomerEmail != null && normalizedDsarHistoricalEmails.Contains(d.CustomerEmail.ToLower())) ||
                                      (d.BillingAddress.Email != null && normalizedDsarHistoricalEmails.Contains(d.BillingAddress.Email.ToLower())) ||
                                      (d.ShippingAddress.Email != null && normalizedDsarHistoricalEmails.Contains(d.ShippingAddress.Email.ToLower())))))
                        .Select(d => d.Id)
                        .ToListAsync(ct);
                    var dsarGiftCardIds = giftCards.Select(gc => gc.Id).ToList();
                    var dsarSubscriptionIds = subscriptions.Select(s => s.Id).ToList();
                    var dsarReturnIds = returnEntities.Select(r => r.Id).ToList();

                    var matchingEmailIds = await GetMatchingOutboundDeliveryIdsAsync(
                        db,
                        customer.Id,
                        invoiceIds,
                        orderIds,
                        shipmentIds,
                        paymentIds,
                        abandonedCheckoutIds,
                        basketIds,
                        normalizedDsarHistoricalEmails,
                        emailOnly: true,
                        ct,
                        dsarDraftOrderIds,
                        dsarGiftCardIds,
                        dsarSubscriptionIds,
                        returnIds: dsarReturnIds,
                        backInStockSubscriptionIds: dsarBackInStockIds);

                    foreach (var chunk in matchingEmailIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await db.OutboundDeliveries.AsNoTracking()
                            .Where(d => chunkIds.Contains(d.Id))
                            .Select(d => new DsarOutboundCommunicationDto
                            {
                                Id = d.Id,
                                Topic = d.Topic,
                                Status = d.Status.ToString(),
                                Recipient = d.EmailRecipients,
                                Subject = d.EmailSubject,
                                DateCreatedUtc = d.DateCreated,
                                DateSentUtc = d.DateSent
                            })
                            .ToListAsync(ct);
                        communications.AddRange(batch);
                    }

                    communications = communications
                        .OrderByDescending(d => d.DateCreatedUtc)
                        .ToList();
                }

                return new CustomerDsarExportDto
                {
                    ExportMetadata = new DsarExportMetadataDto
                    {
                        SchemaVersion = "1.0",
                        ExportedAtUtc = exportedAtUtc,
                        StoreName = storeName,
                        CustomerId = customer.Id,
                        IsAnonymized = customer.IsAnonymized,
                        DateAnonymizedUtc = customer.DateAnonymizedUtc,
                        IncludedOperationalLogs = parameters.IncludeOperationalLogs,
                        IncludedInternalNotes = parameters.IncludeInternalNotes
                    },
                    Profile = new DsarCustomerProfileDto
                    {
                        Id = customer.Id,
                        Email = customer.Email,
                        FirstName = customer.FirstName,
                        LastName = customer.LastName,
                        Phone = customer.Phone,
                        PreferredCulture = customer.PreferredCulture,
                        AcceptsMarketing = customer.AcceptsMarketing,
                        AcceptsMarketingUpdatedAtUtc = customer.AcceptsMarketingUpdatedAtUtc,
                        MarketingConsentSource = customer.MarketingConsentSource,
                        MarketingOptInLevel = customer.MarketingOptInLevel,
                        TaxExempt = customer.TaxExempt,
                        TaxExemptionNumber = customer.TaxExemptionNumber,
                        HasAccountTerms = customer.HasAccountTerms,
                        PaymentTermsDays = customer.PaymentTermsDays,
                        CreditLimit = customer.CreditLimit,
                        MemberKey = customer.MemberKey,
                        Tags = customer.Tags,
                        InternalNotes = parameters.IncludeInternalNotes ? customer.Notes : null,
                        DateCreatedUtc = customer.DateCreated,
                        DateUpdatedUtc = customer.DateUpdated,
                        ExtendedData = SanitizeExtendedData(customer.ExtendedData)
                    },
                    Addresses = addresses,
                    Segments = segmentMemberships,
                    InvoicesAndOrders = invoiceDtos,
                    SavedPaymentMethods = savedMethodDtos,
                    BasketsAndAbandonedCheckouts = new DsarBasketsAndAbandonedCheckoutsDto
                    {
                        ActiveBaskets = basketDtos,
                        AbandonedCheckouts = abandonedCheckouts
                    },
                    DigitalDownloads = downloadLinks,
                    Returns = returns,
                    Subscriptions = subscriptionDtos,
                    GiftCards = giftCardDtos,
                    DiscountUsages = discountUsages,
                    BackInStockSubscriptions = backInStockDtos,
                    OutboundCommunications = communications,
                    MarketingConsentHistory = marketingConsentHistory,
                    AuditTrail = auditTrailEntries,
                    ExternalSystemsNotice = externalSystems
                };
            });
            scope.Complete();
        }

        // Resolve linked Umbraco Member account outside DB scope
        if (customer.MemberKey.HasValue && memberPrivacyService != null)
        {
            exportPackage.UmbracoMemberAccount = await memberPrivacyService.GetMemberSummaryAsync(customer.MemberKey.Value, ct);
        }

        // Collect optional third-party DSAR contributors
        if (dsarContributors != null)
        {
            foreach (var contributor in dsarContributors)
            {
                if (string.IsNullOrWhiteSpace(contributor.SectionKey))
                {
                    continue;
                }

                try
                {
                    var contributed = await contributor.CollectAsync(customer.Id, customer.Email, ct);
                    if (contributed != null)
                    {
                        exportPackage.ContributedData[contributor.SectionKey] = contributed;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "DSAR export contributor '{SectionKey}' failed for customer {CustomerId}",
                        contributor.SectionKey,
                        customer.Id);
                }
            }
        }

        // Record non-PII compliance audit log entry
        using (var auditScope = efCoreScopeProvider.CreateScope())
        {
            await auditScope.ExecuteWriteWithContextAsync(async db =>
            {
                var entry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = storeContext?.GetStampStoreId(),
                    EntityType = "Customer",
                    EntityId = customer.Id,
                    Action = AuditAction.Exported,
                    ActionDescription = "Generated GDPR DSAR customer data export.",
                    UserId = parameters.ActorUserId,
                    UserName = parameters.ActorUserName,
                    UserEmail = parameters.ActorUserEmail,
                    Source = "GdprDsarExport",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["includeOperationalLogs"] = parameters.IncludeOperationalLogs,
                        ["includeInternalNotes"] = parameters.IncludeInternalNotes
                    }
                });
                db.AuditTrailEntries.Add(entry);
                await db.SaveChangesAsync(ct);
                return true;
            });
            auditScope.Complete();
        }

        await notificationPublisher.PublishAsync(
            new CustomerDataExportedNotification(customer.Id, exportedAtUtc, parameters.ActorUserName),
            ct);

        result.ResultObject = exportPackage;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomerErasureResultDto>> EraseCustomerAsync(
        EraseCustomerParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerErasureResultDto>();

        if (IsRestrictedStoreSubsetScope())
        {
            result.AddErrorMessage("Cross-store customer erasure requires Administrator access or access to all active stores.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Reason))
        {
            result.AddErrorMessage("An erasure reason is required for compliance auditing.");
            return result;
        }

        var reason = parameters.Reason.Trim();
        if (reason.Length > 500)
        {
            reason = reason[..500];
        }

        // Pre-flight guards & metadata collection
        Customer? customer;
        List<string> openOrderInvoiceNumbers;
        int activeSubscriptionCount;
        List<(Guid MethodId, string ProviderAlias, string? ProviderCustomerId, string? BillingEmail)> savedMethodsToRevoke;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (customer, openOrderInvoiceNumbers, activeSubscriptionCount, savedMethodsToRevoke) =
                await readScope.ExecuteWithContextAsync(async db =>
                {
                    var found = await db.Customers.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == parameters.CustomerId, ct);
                    if (found == null)
                    {
                        return (
                            (Customer?)null,
                            new List<string>(),
                            0,
                            new List<(Guid, string, string?, string?)>());
                    }

                    var activeSubs = await db.Subscriptions.AsNoTracking()
                        .Where(s => s.CustomerId == found.Id)
                        .Select(s => s.Status)
                        .ToListAsync(ct);

                    var activeInvoices = await db.Invoices.AsNoTracking()
                        .Where(i => i.CustomerId == found.Id && !i.IsDeleted && !i.IsCancelled)
                        .Select(i => new { i.Id, i.InvoiceNumber })
                        .ToListAsync(ct);

                    var activeInvoiceIds = activeInvoices.Select(i => i.Id).ToList();
                    var openOrderInvoiceIds = activeInvoiceIds.Count > 0
                        ? await db.Orders.AsNoTracking()
                            .Where(o => activeInvoiceIds.Contains(o.InvoiceId) &&
                                        o.Status != OrderStatus.Completed &&
                                        o.Status != OrderStatus.Cancelled)
                            .Select(o => o.InvoiceId)
                            .Distinct()
                            .ToListAsync(ct)
                        : [];

                    var invLookup = activeInvoices.ToDictionary(i => i.Id, i => i.InvoiceNumber);
                    var openNumbers = openOrderInvoiceIds
                        .Select(id => invLookup.GetValueOrDefault(id) ?? id.ToString("D"))
                        .ToList();

                    var methods = await db.SavedPaymentMethods.AsNoTracking()
                        .Where(m => m.CustomerId == found.Id)
                        .Select(m => new { m.Id, m.ProviderAlias, m.ProviderCustomerId, m.BillingEmail })
                        .ToListAsync(ct);

                    return (
                        found,
                        openNumbers,
                        activeSubs.Count(IsActiveSubscriptionStatus),
                        methods.Select(m => (m.Id, m.ProviderAlias, m.ProviderCustomerId, m.BillingEmail)).ToList());
                });
            readScope.Complete();
        }

        if (customer == null)
        {
            result.AddErrorMessage("Customer not found.");
            return result;
        }

        if (customer.IsAnonymized)
        {
            // The erasure already committed (its post-commit phase may have been interrupted): repeat only the
            // idempotent cleanup, never the anonymization itself
            return await RerunPostErasureCleanupAsync(customer);
        }

        if (!string.IsNullOrWhiteSpace(parameters.ConfirmationEmail) &&
            !string.Equals(parameters.ConfirmationEmail.Trim(), customer.Email.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            result.AddErrorMessage("Confirmation email does not match the customer's current email address.");
            return result;
        }

        if (activeSubscriptionCount > 0)
        {
            result.AddErrorMessage(
                $"Conflict: Cannot anonymize customer while {activeSubscriptionCount} active subscription(s) exist. Cancel or end all active subscriptions first.");
            return result;
        }

        if (openOrderInvoiceNumbers.Count > 0 && !parameters.AllowEraseWithOpenOrders)
        {
            result.AddErrorMessage(
                $"Conflict: Customer has open orders ({string.Join(", ", openOrderInvoiceNumbers)}). Complete or cancel them first, or explicitly override with allowEraseWithOpenOrders.");
            return result;
        }

        // Cancelable pre-erasure notification
        var erasingNotification = new CustomerErasingNotification(customer, parameters);
        if (await notificationPublisher.PublishCancelableAsync(erasingNotification, ct))
        {
            result.AddErrorMessage(erasingNotification.CancelReason ?? "Customer erasure cancelled.");
            return result;
        }

        List<ExternalProcessorChecklistItemDto> externalChecklist = [];
        var seenExternalRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> warnings = [];

        // 1. Revoke vaulted payment methods externally BEFORE DB scrub
        var savedMethodsRevoked = 0;
        var savedMethodRevocationFailures = 0;

        foreach (var (methodId, providerAlias, providerCustomerId, _) in savedMethodsToRevoke)
        {
            if (!string.IsNullOrWhiteSpace(providerCustomerId))
            {
                AddExternalRef(
                    externalChecklist,
                    seenExternalRefs,
                    "Payment Gateway",
                    providerAlias,
                    providerCustomerId,
                    "Verify customer profile deletion or redaction in payment gateway dashboard (GDPR Art. 19).");
            }

            if (savedPaymentMethodService != null)
            {
                try
                {
                    var revokeResult = await savedPaymentMethodService.DeleteAsync(methodId, ct);
                    var revocationWarnings = revokeResult.Messages
                        .Where(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                        .Select(m => m.Message!)
                        .ToList();

                    if (revokeResult.Success && revocationWarnings.Count == 0)
                    {
                        savedMethodsRevoked++;
                    }
                    else
                    {
                        savedMethodRevocationFailures++;
                        var detail = revocationWarnings.Count > 0
                            ? string.Join("; ", revocationWarnings)
                            : string.Join("; ", revokeResult.Messages.Select(m => m.Message));
                        warnings.Add(
                            $"Could not remotely revoke saved payment method {methodId} ({providerAlias}): {detail}");
                    }
                }
                catch (Exception ex)
                {
                    savedMethodRevocationFailures++;
                    warnings.Add($"Error revoking saved payment method {methodId} ({providerAlias}): {ex.Message}");
                    logger.LogWarning(ex, "Failed to revoke saved payment method {MethodId} during GDPR erasure", methodId);
                }
            }
        }

        var anonymizedAtUtc = DateTime.UtcNow;
        var anonEmail = BuildAnonymizedEmail(customer.Id);
        var originalEmail = customer.Email.Trim();
        var normalizedOriginalEmail = originalEmail.ToLowerInvariant();
        var originalFullName = $"{customer.FirstName} {customer.LastName}".Trim();
        var originalMemberKey = customer.MemberKey;
        var actorDisplay = parameters.ActorUserName ?? parameters.ActorUserEmail ?? "Backoffice User";

        List<Guid> deliveryIdsForAttachmentCleanup = [];
        HashSet<string> customUploadTokensToDelete = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reviewPhotoTokensToDelete = new(StringComparer.OrdinalIgnoreCase);
        List<Guid> draftIdsToReleaseInventoryHolds = [];
        HashSet<string> dataSyncArtifactPathsToDelete = new(StringComparer.OrdinalIgnoreCase);
        List<(Guid EntityId, bool IsSession, string Kind, string FilePath)> candidateDataSyncArtifacts = [];
        List<string> normalizedHistoricalEmailsForPostCleanup = [];
        CustomerErasureResultDto? erasureResult = null;

        // 2. Single atomic EFCoreScope transaction scrubbing all 24 customer-touching tables
        bool txSucceeded;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            txSucceeded = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var trackedCustomer = await db.Customers.FirstOrDefaultAsync(c => c.Id == parameters.CustomerId, ct);
            if (trackedCustomer == null)
            {
                result.AddErrorMessage("Customer not found.");
                return false;
            }

            if (trackedCustomer.IsAnonymized)
            {
                result.AddErrorMessage("Customer has already been anonymized.");
                return false;
            }

            // Re-verify active subscriptions inside transaction
            var txActiveSubs = await db.Subscriptions.AsNoTracking()
                .Where(s => s.CustomerId == trackedCustomer.Id)
                .Select(s => s.Status)
                .ToListAsync(ct);
            if (txActiveSubs.Any(IsActiveSubscriptionStatus))
            {
                result.AddErrorMessage("Conflict: Cannot anonymize customer while active subscriptions exist.");
                return false;
            }

            // Extract any previously merged customer IDs, emails, and name parts before wiping Customer
            var originalFirstName = trackedCustomer.FirstName?.Trim();
            var originalLastName = trackedCustomer.LastName?.Trim();
            var mergedFromCustomerIds = ExtractMergedFromCustomerIds(trackedCustomer.ExtendedData);
            var mergedFromEmails = ExtractMergedFromEmails(trackedCustomer.ExtendedData);

            // (1) Scrub merchelloCustomers (keep Id, DateCreated, TaxExempt; unique anonEmail satisfies UQ IX(Email))
            trackedCustomer.Email = anonEmail;
            trackedCustomer.MemberKey = null;
            trackedCustomer.FirstName = null;
            trackedCustomer.LastName = null;
            trackedCustomer.Phone = null;
            trackedCustomer.PreferredCulture = null;
            trackedCustomer.Notes = null;
            trackedCustomer.TaxExemptionNumber = null;
            trackedCustomer.TagsJson = null;
            trackedCustomer.ExtendedData = [];
            trackedCustomer.AcceptsMarketing = false;
            trackedCustomer.AcceptsMarketingUpdatedAtUtc = anonymizedAtUtc;
            trackedCustomer.MarketingConsentSource = Constants.MarketingConsentSources.GdprErasure;
            trackedCustomer.MarketingOptInLevel = MarketingOptInLevel.Unknown;
            trackedCustomer.IsFlagged = false;
            trackedCustomer.IsAnonymized = true;
            trackedCustomer.DateAnonymizedUtc = anonymizedAtUtc;
            trackedCustomer.AnonymizedBy = actorDisplay.Length > 255 ? actorDisplay[..255] : actorDisplay;
            trackedCustomer.DateUpdated = anonymizedAtUtc;

            // (2) Hard-delete merchelloCustomerAddresses
            var addresses = await db.CustomerAddresses
                .Where(a => a.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            db.CustomerAddresses.RemoveRange(addresses);

            // (3) Hard-delete merchelloCustomerSegmentMembers
            var segmentMembers = await db.CustomerSegmentMembers
                .Where(m => m.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            db.CustomerSegmentMembers.RemoveRange(segmentMembers);

            // (4) Remove any remaining merchelloSavedPaymentMethods rows
            var remainingMethods = await db.SavedPaymentMethods
                .Where(m => m.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            var savedPaymentMethodIds = remainingMethods
                .Select(m => m.Id)
                .Concat(savedMethodsToRevoke.Select(m => m.Item1))
                .Distinct()
                .ToList();
            if (remainingMethods.Count > 0)
            {
                db.SavedPaymentMethods.RemoveRange(remainingMethods);
            }

            // Pre-load customer invoices so historical/merged emails are collected BEFORE scrubbing
            // AbandonedCheckouts, GiftCards, OutboundDeliveries, Protocol*, Fulfilment*, DataSync*, Audit*, and MCP*
            var invoices = await db.Invoices
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.Shipments)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Payments)
                .AsSplitQuery()
                .Where(i => i.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);

            var invoiceIds = invoices.Select(i => i.Id).ToList();
            var historicalEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(originalEmail))
            {
                historicalEmails.Add(originalEmail);
            }
            foreach (var mergedEmail in mergedFromEmails)
            {
                if (!string.IsNullOrWhiteSpace(mergedEmail))
                {
                    historicalEmails.Add(mergedEmail.Trim());
                }
            }
            foreach (var inv in invoices)
            {
                if (!string.IsNullOrWhiteSpace(inv.BillingAddress?.Email))
                {
                    historicalEmails.Add(inv.BillingAddress.Email.Trim());
                }
                if (!string.IsNullOrWhiteSpace(inv.ShippingAddress?.Email))
                {
                    historicalEmails.Add(inv.ShippingAddress.Email.Trim());
                }
            }
            foreach (var revokedMethod in savedMethodsToRevoke)
            {
                if (!string.IsNullOrWhiteSpace(revokedMethod.BillingEmail))
                {
                    historicalEmails.Add(revokedMethod.BillingEmail.Trim());
                }
            }
            var preScrubAuditIds = mergedFromCustomerIds.Append(trackedCustomer.Id).Distinct().ToList();
            await HarvestCustomerOwnedHistoricalEmailsAsync(db, trackedCustomer.Id, preScrubAuditIds, historicalEmails, ct);

            var normalizedHistoricalEmails = historicalEmails
                .Select(e => e.ToLowerInvariant())
                .Where(e => !string.IsNullOrWhiteSpace(e) && !e.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .ToList();
            normalizedHistoricalEmailsForPostCleanup = normalizedHistoricalEmails;
            var emailSearchVariants = BuildEmailSearchVariants(normalizedHistoricalEmails);
            var isSqlServer = !db.Database.IsSqlite();

            // (5 & 6) Scrub merchelloAbandonedCheckouts & hard-delete merchelloBaskets (including unlinked guest baskets)
            var abandonedCheckouts = await db.AbandonedCheckouts
                .Where(a => a.CustomerId == trackedCustomer.Id ||
                            (a.Email != null && normalizedHistoricalEmails.Contains(a.Email.ToLower())))
                .ToListAsync(ct);

            var basketIdsToDelete = abandonedCheckouts
                .Where(a => a.BasketId.HasValue)
                .Select(a => a.BasketId!.Value)
                .ToHashSet();

            var customerBasketsById = (await db.Baskets
                    .Where(b => b.CustomerId == trackedCustomer.Id)
                    .ToListAsync(ct))
                .ToDictionary(b => b.Id);

            foreach (var chunk in basketIdsToDelete.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var linkedBaskets = await db.Baskets
                    .Where(b => chunkIds.Contains(b.Id))
                    .ToListAsync(ct);
                foreach (var basket in linkedBaskets)
                {
                    customerBasketsById.TryAdd(basket.Id, basket);
                }
            }

            // Match unlinked guest baskets (CustomerId == null) whose BillingAddress or ShippingAddress JSON contains an erased email
            var guestCandidates = await FindEmailMatchedGuestBasketsAsync(
                db,
                normalizedHistoricalEmails,
                asNoTracking: false,
                ct);
            foreach (var guestBasket in guestCandidates)
            {
                customerBasketsById.TryAdd(guestBasket.Id, guestBasket);
            }

            var customerBaskets = customerBasketsById.Values.ToList();
            foreach (var basket in customerBaskets)
            {
                basketIdsToDelete.Add(basket.Id);
                CollectUploadTokens(basket.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                foreach (var li in basket.LineItems ?? [])
                {
                    CollectUploadTokens(li.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                }
            }

            // Also detach any other abandoned checkout pointing at those basket IDs
            if (basketIdsToDelete.Count > 0)
            {
                foreach (var chunk in basketIdsToDelete.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var otherLinkedAbandoned = await db.AbandonedCheckouts
                        .Where(a => a.BasketId.HasValue && chunkIds.Contains(a.BasketId.Value))
                        .ToListAsync(ct);
                    foreach (var a in otherLinkedAbandoned)
                    {
                        a.BasketId = null;
                    }
                }
            }

            var abandonedCheckoutIds = abandonedCheckouts.Select(a => a.Id).ToList();
            foreach (var abandoned in abandonedCheckouts)
            {
                abandoned.BasketId = null;
                abandoned.CustomerId = null;
                abandoned.Email = null;
                abandoned.CustomerName = null;
                abandoned.AcceptsMarketing = false;
                abandoned.IsUnsubscribed = false;
                abandoned.DateUnsubscribedUtc = null;
                abandoned.RecoveryToken = null;
                abandoned.RecoveryTokenExpiresUtc = null;

                // Clear all ExtendedData (addresses, item snapshots, and any custom PII metadata)
                abandoned.ExtendedData = [];

                if (abandoned.Status != AbandonedCheckoutStatus.Converted)
                {
                    abandoned.Status = AbandonedCheckoutStatus.Expired;
                    abandoned.DateExpired ??= anonymizedAtUtc;
                }
            }

            if (customerBaskets.Count > 0)
            {
                db.Baskets.RemoveRange(customerBaskets);
            }

            // (7, 8, 9, 10) Scrub merchelloInvoices, merchelloOrders, merchelloLineItems, merchelloShipments, merchelloPayments
            List<Guid> orderIds = [];
            List<Guid> shipmentIds = [];
            List<Guid> paymentIds = [];
            List<string> fulfilmentRefs = [];
            var ordersScrubbed = 0;
            var shipmentsScrubbed = 0;
            var paymentsScrubbed = 0;

            // Collect distinct third-party pickup collector names BEFORE clearing shipment.PickedUpBy
            // so invoice notes / order internal notes / ExtendedData redact delegate collector PII too.
            var pickedUpByTokens = invoices
                .SelectMany(inv => inv.Orders ?? [])
                .SelectMany(ord => ord.Shipments ?? [])
                .Select(s => s.PickedUpBy?.Trim())
                .Where(name => !string.IsNullOrWhiteSpace(name) && name!.Length >= 3)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToList();

            var attributionPiiTokens = new List<string>(pickedUpByTokens);
            if (!string.IsNullOrWhiteSpace(originalFirstName) && originalFirstName.Length >= 4)
            {
                attributionPiiTokens.Add(originalFirstName);
            }
            if (!string.IsNullOrWhiteSpace(originalLastName) && originalLastName.Length >= 3)
            {
                attributionPiiTokens.Add(originalLastName);
            }

            foreach (var invoice in invoices)
            {
                CollectInvoiceExternalSystems(invoice, externalChecklist, seenExternalRefs);

                // Scrub BillingAddress IN-PLACE (OwnsOne) — preserve Country, CountryCode, CountyState, and set unique anonEmail for ReportingService
                ScrubOwnedAddressInPlace(invoice.BillingAddress, anonEmail);

                // Scrub ShippingAddress IN-PLACE (OwnsOne) — preserve Country, CountryCode, CountyState
                ScrubOwnedAddressInPlace(invoice.ShippingAddress, emailReplacement: null);

                // Scrub Invoice.PurchaseOrder, merchant tags, and customer-authored note/delivery/gift fields (may contain PII)
                invoice.PurchaseOrder = null;
                invoice.TagsJson = null;
                invoice.CustomerNote = null;
                invoice.DeliveryInstructions = null;
                invoice.IsGift = false;
                invoice.GiftMessage = null;

                // Scrub pseudonymous ad click IDs, URLs, and free-text term/content; redact any customer PII tokens from aggregate channel/campaign fields
                invoice.ClickId = null;
                invoice.ReferringSite = null;
                invoice.LandingPage = null;
                invoice.UtmTerm = null;
                invoice.UtmContent = null;
                invoice.UtmSource = RedactCustomerTokens(invoice.UtmSource, historicalEmails, originalFullName, attributionPiiTokens);
                invoice.UtmMedium = RedactCustomerTokens(invoice.UtmMedium, historicalEmails, originalFullName, attributionPiiTokens);
                invoice.UtmCampaign = RedactCustomerTokens(invoice.UtmCampaign, historicalEmails, originalFullName, attributionPiiTokens);

                // Scrub Invoice.Notes (JSON list — assign new List so EF tracks change)
                if (parameters.ScrubInvoiceStaffNotes && invoice.Notes is { Count: > 0 })
                {
                    invoice.Notes = invoice.Notes.Select(note => new InvoiceNote
                    {
                        DateCreated = note.DateCreated,
                        AuthorId = null,
                        Author = null,
                        VisibleToCustomer = note.VisibleToCustomer,
                        Description = GdprRedactedNotePlaceholder
                    }).ToList();
                }
                else if (invoice.Notes is { Count: > 0 })
                {
                    invoice.Notes = invoice.Notes.Select(note => new InvoiceNote
                    {
                        DateCreated = note.DateCreated,
                        AuthorId = note.AuthorId,
                        Author = note.Author,
                        VisibleToCustomer = note.VisibleToCustomer,
                        Description = RedactCustomerTokens(note.Description, historicalEmails, originalFullName, pickedUpByTokens)
                    }).ToList();
                }

                // Scrub PII keys and redact customer PII tokens from remaining Invoice.ExtendedData while preserving tax/system metadata
                if (invoice.ExtendedData is { Count: > 0 })
                {
                    var filteredExtended = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kvp in invoice.ExtendedData)
                    {
                        if (InvoicePiiExtendedDataKeys.Contains(kvp.Key) ||
                            kvp.Key.StartsWith("Shopify:", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        filteredExtended[kvp.Key] = kvp.Value;
                    }

                    invoice.ExtendedData = ScrubPiiExtendedData(filteredExtended, historicalEmails, originalFullName, pickedUpByTokens);
                }

                invoice.CancellationReason = RedactCustomerTokens(invoice.CancellationReason, historicalEmails, originalFullName, pickedUpByTokens);
                invoice.DateUpdated = anonymizedAtUtc;

                // Scrub Orders & Shipments
                foreach (var order in invoice.Orders ?? [])
                {
                    orderIds.Add(order.Id);
                    ordersScrubbed++;

                    if (parameters.ScrubInvoiceStaffNotes)
                    {
                        order.InternalNotes = null;
                    }
                    else
                    {
                        order.InternalNotes = RedactCustomerTokens(order.InternalNotes, historicalEmails, originalFullName, pickedUpByTokens);
                    }

                    order.CancellationReason = RedactCustomerTokens(order.CancellationReason, historicalEmails, originalFullName, pickedUpByTokens);
                    order.FulfilmentErrorMessage = RedactCustomerTokens(order.FulfilmentErrorMessage, historicalEmails, originalFullName, pickedUpByTokens);

                    if (!string.IsNullOrWhiteSpace(order.CustomPropertiesJson))
                    {
                        CollectUploadTokens(order.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                        order.CustomPropertiesJson = null;
                    }

                    order.ProtectedExtendedDataJson = null;
                    if (order.ExtendedData is { Count: > 0 })
                    {
                        order.ExtendedData = ScrubPiiExtendedData(order.ExtendedData, historicalEmails, originalFullName, pickedUpByTokens);
                    }

                    foreach (var li in order.LineItems ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(li.CustomPropertiesJson))
                        {
                            CollectUploadTokens(li.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                            li.CustomPropertiesJson = null;
                        }

                        li.ProtectedExtendedDataJson = null;
                        if (li.ExtendedData is { Count: > 0 })
                        {
                            li.ExtendedData = ScrubPiiExtendedData(li.ExtendedData, historicalEmails, originalFullName);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
                    {
                        fulfilmentRefs.Add(order.FulfilmentProviderReference);
                        AddExternalRef(
                            externalChecklist,
                            seenExternalRefs,
                            "Fulfilment / 3PL",
                            order.ShippingProviderKey ?? "FulfilmentProvider",
                            order.FulfilmentProviderReference,
                            "Notify 3PL fulfilment partner if recipient shipping details must be erased (GDPR Art. 19).");
                    }

                    foreach (var shipment in order.Shipments ?? [])
                    {
                        shipmentIds.Add(shipment.Id);
                        shipmentsScrubbed++;

                        // Shipment.Address is a JSON column — assign a fresh Address via AddressFactory so EF tracks change
                        shipment.Address = BuildScrubbedJsonAddress(shipment.Address);
                        shipment.PickedUpBy = null;
                        if (shipment.ExtendedData is { Count: > 0 })
                        {
                            shipment.ExtendedData = ScrubPiiExtendedData(shipment.ExtendedData, historicalEmails, originalFullName, pickedUpByTokens);
                        }

                        // Shipment.LineItems is a standalone JSON snapshot — scrub CustomPropertiesJson, ProtectedExtendedDataJson, and ExtendedData
                        if (shipment.LineItems is { Count: > 0 })
                        {
                            var scrubbedShipmentItems = new List<LineItem>(shipment.LineItems.Count);
                            foreach (var sli in shipment.LineItems)
                            {
                                if (!string.IsNullOrWhiteSpace(sli.CustomPropertiesJson))
                                {
                                    CollectUploadTokens(sli.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                                    sli.CustomPropertiesJson = null;
                                }

                                sli.ProtectedExtendedDataJson = null;
                                if (sli.ExtendedData is { Count: > 0 })
                                {
                                    sli.ExtendedData = ScrubPiiExtendedData(sli.ExtendedData, historicalEmails, originalFullName);
                                }

                                scrubbedShipmentItems.Add(sli);
                            }

                            shipment.LineItems = scrubbedShipmentItems;
                            db.Entry(shipment).Property(s => s.LineItems).IsModified = true;
                        }
                    }
                }

                // Scrub Payments
                foreach (var payment in invoice.Payments ?? [])
                {
                    paymentIds.Add(payment.Id);
                    paymentsScrubbed++;
                    payment.FraudResponse = null;
                    payment.Description = RedactCustomerTokens(payment.Description, historicalEmails, originalFullName);
                    payment.RefundReason = RedactCustomerTokens(payment.RefundReason, historicalEmails, originalFullName);
                    payment.DisputeReason = RedactCustomerTokens(payment.DisputeReason, historicalEmails, originalFullName);
                }
            }

            // (11) Hard-delete merchelloDownloadLinks
            var downloadLinksById = (await db.DownloadLinks
                    .Where(d => d.CustomerId == trackedCustomer.Id)
                    .ToListAsync(ct))
                .ToDictionary(d => d.Id);
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.DownloadLinks
                    .Where(d => chunkIds.Contains(d.InvoiceId))
                    .ToListAsync(ct);
                foreach (var link in batch)
                {
                    downloadLinksById.TryAdd(link.Id, link);
                }
            }

            var downloadLinks = downloadLinksById.Values.ToList();
            if (downloadLinks.Count > 0)
            {
                db.DownloadLinks.RemoveRange(downloadLinks);
            }

            // (12) Null CustomerId on merchelloDiscountUsages and merchelloDiscountCouponCodes
            var discountUsages = await db.DiscountUsages
                .Where(du => du.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            foreach (var usage in discountUsages)
            {
                usage.CustomerId = null;
            }

            var redeemedCouponCodes = await db.DiscountCouponCodes
                .Where(c => c.RedeemedByCustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            foreach (var coupon in redeemedCouponCodes)
            {
                coupon.RedeemedByCustomerId = null;
            }

            // (13) Null CustomerId & BasketId on merchelloUpsellEvents
            var upsellEvents = await db.UpsellEvents
                .Where(u => u.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            foreach (var evt in upsellEvents)
            {
                evt.CustomerId = null;
                evt.BasketId = null;
            }

            // Pre-fetch related entity IDs for Subscriptions, GiftCards, and DraftOrders so outbound deliveries for all 3 are scrubbed
            var subscriptions = await db.Subscriptions
                .Where(s => s.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            var subscriptionIds = subscriptions.Select(s => s.Id).ToList();

            var giftCards = await db.GiftCards
                .Include(gc => gc.Transactions)
                .Where(gc => gc.PurchasedByCustomerId == trackedCustomer.Id ||
                             gc.IssuedToCustomerId == trackedCustomer.Id ||
                             (gc.RecipientEmail != null && normalizedHistoricalEmails.Contains(gc.RecipientEmail.ToLower())))
                .ToListAsync(ct);
            var giftCardIds = giftCards.Select(gc => gc.Id).ToList();

            var draftOrders = await db.DraftOrders
                .Include(d => d.LineItems)
                .Where(d => d.CustomerId == trackedCustomer.Id ||
                            (d.CustomerEmail != null && normalizedHistoricalEmails.Contains(d.CustomerEmail.ToLower())) ||
                            (d.BillingAddress.Email != null && normalizedHistoricalEmails.Contains(d.BillingAddress.Email.ToLower())) ||
                            (d.ShippingAddress.Email != null && normalizedHistoricalEmails.Contains(d.ShippingAddress.Email.ToLower())))
                .ToListAsync(ct);
            var ownedDraftOrderIds = draftOrders
                .Where(d => !d.CustomerId.HasValue || d.CustomerId.Value == trackedCustomer.Id)
                .Select(d => d.Id)
                .ToList();

            var reviewInvitationsById = new Dictionary<Guid, ReviewInvitation>();
            var directInvitations = await db.ReviewInvitations
                .Where(i => i.CustomerId == trackedCustomer.Id ||
                            normalizedHistoricalEmails.Contains(i.CustomerEmail.ToLower()))
                .ToListAsync(ct);
            foreach (var inv in directInvitations)
            {
                reviewInvitationsById[inv.Id] = inv;
            }
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ReviewInvitations
                    .Where(i => chunkIds.Contains(i.InvoiceId))
                    .ToListAsync(ct);
                foreach (var inv in batch)
                {
                    reviewInvitationsById.TryAdd(inv.Id, inv);
                }
            }
            var reviewInvitationsToAnonymize = reviewInvitationsById.Values.ToList();
            var reviewInvitationIds = reviewInvitationsToAnonymize.Select(i => i.Id).ToList();

            var customerReturnIdsForDeliveries = (await db.Returns.AsNoTracking()
                    .Where(r => r.CustomerId == trackedCustomer.Id)
                    .Select(r => r.Id)
                    .ToListAsync(ct))
                .ToHashSet();
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.Returns.AsNoTracking()
                    .Where(r => chunkIds.Contains(r.InvoiceId))
                    .Select(r => r.Id)
                    .ToListAsync(ct);
                foreach (var rid in batch)
                {
                    customerReturnIdsForDeliveries.Add(rid);
                }
            }

            var backInStockToDelete = await db.BackInStockSubscriptions
                .Where(b => b.CustomerId == trackedCustomer.Id ||
                            normalizedHistoricalEmails.Contains(b.NormalizedEmail))
                .ToListAsync(ct);
            var backInStockIdsForDeliveries = backInStockToDelete.Select(b => b.Id).ToList();

            var productReviewIdsForScrubbing = (await db.ProductReviews.AsNoTracking()
                    .Where(r => r.CustomerId == trackedCustomer.Id ||
                                (r.AuthorEmail != null && normalizedHistoricalEmails.Contains(r.AuthorEmail.ToLower())))
                    .Select(r => r.Id)
                    .ToListAsync(ct))
                .ToHashSet();
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductReviews.AsNoTracking()
                    .Where(r => r.InvoiceId.HasValue && chunkIds.Contains(r.InvoiceId.Value))
                    .Select(r => r.Id)
                    .ToListAsync(ct);
                foreach (var rid in batch)
                {
                    productReviewIdsForScrubbing.Add(rid);
                }
            }
            var productReviewIdsList = productReviewIdsForScrubbing.ToList();

            // (14) Scrub merchelloOutboundDeliveries & collect delivery IDs for disk attachment cleanup (single batched pass across all historical emails)
            var matchingDeliveryIds = await GetMatchingOutboundDeliveryIdsAsync(
                db,
                trackedCustomer.Id,
                invoiceIds,
                orderIds,
                shipmentIds,
                paymentIds,
                abandonedCheckoutIds,
                basketIdsToDelete.ToList(),
                normalizedHistoricalEmails,
                emailOnly: false,
                ct,
                ownedDraftOrderIds,
                giftCardIds,
                subscriptionIds,
                reviewInvitationIds,
                customerReturnIdsForDeliveries.ToList(),
                backInStockIdsForDeliveries,
                productReviewIdsList);

            var deliveries = new List<OutboundDelivery>();
            foreach (var chunk in matchingDeliveryIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.OutboundDeliveries
                    .Where(d => chunkIds.Contains(d.Id))
                    .ToListAsync(ct);
                deliveries.AddRange(batch);
            }

            foreach (var delivery in deliveries)
            {
                deliveryIdsForAttachmentCleanup.Add(delivery.Id);

                if (delivery.Status is OutboundDeliveryStatus.Pending or OutboundDeliveryStatus.Retrying)
                {
                    delivery.Status = OutboundDeliveryStatus.Abandoned;
                    delivery.NextRetryUtc = null;
                }

                delivery.EmailRecipients = RedactedPlaceholder;
                delivery.EmailSubject = RedactedPlaceholder;
                delivery.EmailBody = null;
                delivery.RequestBody = RedactedPlaceholder;
                delivery.ResponseBody = null;
                delivery.ErrorMessage = RedactCustomerTokens(delivery.ErrorMessage, historicalEmails, originalFullName);

                if (delivery.ExtendedData is { Count: > 0 })
                {
                    var cleaned = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kvp in delivery.ExtendedData)
                    {
                        if (!OutboundDeliveryPiiKeys.Contains(kvp.Key))
                        {
                            cleaned[kvp.Key] = kvp.Value;
                        }
                    }

                    delivery.ExtendedData = ScrubPiiExtendedData(cleaned, historicalEmails, originalFullName);
                }
            }

            // (15) Delete merchelloProtocolSessions & scrub merchelloProtocolIdempotencyRecords across all historical emails (raw + JSON-escaped)
            var protocolSessionsById = new Dictionary<Guid, Core.Protocols.Models.ProtocolSession>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var emailSessions = await db.ProtocolSessions
                    .Where(ps => ps.StateJson.ToLower().Contains(emailVariant))
                    .ToListAsync(ct);
                foreach (var ps in emailSessions)
                {
                    protocolSessionsById.TryAdd(ps.Id, ps);
                }
            }
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProtocolSessions
                    .Where(ps => ps.InvoiceId.HasValue && chunkIds.Contains(ps.InvoiceId.Value))
                    .ToListAsync(ct);
                foreach (var ps in batch)
                {
                    protocolSessionsById.TryAdd(ps.Id, ps);
                }
            }
            foreach (var chunk in basketIdsToDelete.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProtocolSessions
                    .Where(ps => ps.LinkedCartId.HasValue && chunkIds.Contains(ps.LinkedCartId.Value))
                    .ToListAsync(ct);
                foreach (var ps in batch)
                {
                    protocolSessionsById.TryAdd(ps.Id, ps);
                }
            }

            var protocolSessions = protocolSessionsById.Values.ToList();
            if (protocolSessions.Count > 0)
            {
                db.ProtocolSessions.RemoveRange(protocolSessions);
            }

            var idempotencyById = new Dictionary<Guid, Core.Protocols.Models.ProtocolIdempotencyRecord>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var emailIdemp = await db.ProtocolIdempotencyRecords
                    .Where(r => r.ResponseBody != null && r.ResponseBody.ToLower().Contains(emailVariant))
                    .ToListAsync(ct);
                foreach (var rec in emailIdemp)
                {
                    idempotencyById.TryAdd(rec.Id, rec);
                }
            }
            foreach (var rec in idempotencyById.Values)
            {
                rec.ResponseBody = RedactedPlaceholder;
            }

            // (16) Scrub merchelloFulfilmentWebhookLogs across all historical emails (raw + JSON-escaped) and fulfilment refs
            var matchedFulfilmentLogIds = new HashSet<Guid>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var emailLogIds = await db.FulfilmentWebhookLogs.AsNoTracking()
                    .Where(l => l.Payload != null &&
                                l.Payload != RedactedPlaceholder &&
                                l.Payload.ToLower().Contains(emailVariant))
                    .Select(l => l.Id)
                    .ToListAsync(ct);
                foreach (var logId in emailLogIds)
                {
                    matchedFulfilmentLogIds.Add(logId);
                }
            }

            if (fulfilmentRefs.Count > 0)
            {
                // Short references ("12") match unrelated payloads, and a bare substring match would let "1001" redact the
                // log of order "21001": require a minimum length and a match bounded by non-alphanumeric characters.
                var distinctRefs = fulfilmentRefs
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim().ToLowerInvariant())
                    .Where(r => r.Length >= MinFulfilmentReferenceMatchLength)
                    .Distinct()
                    .ToList();
                foreach (var loweredRef in distinctRefs)
                {
                    var refLogCandidates = await db.FulfilmentWebhookLogs.AsNoTracking()
                        .Where(l => l.Payload != null &&
                                    l.Payload != RedactedPlaceholder &&
                                    l.Payload.ToLower().Contains(loweredRef))
                        .Select(l => new { l.Id, l.Payload })
                        .ToListAsync(ct);
                    foreach (var candidate in refLogCandidates)
                    {
                        if (ContainsDelimitedToken(candidate.Payload, loweredRef))
                        {
                            matchedFulfilmentLogIds.Add(candidate.Id);
                        }
                    }
                }
            }

            foreach (var chunk in matchedFulfilmentLogIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var logsToScrub = await db.FulfilmentWebhookLogs
                    .Where(l => chunkIds.Contains(l.Id))
                    .ToListAsync(ct);
                foreach (var log in logsToScrub)
                {
                    log.Payload = RedactedPlaceholder;
                }
            }

            // (17) Scrub merchelloDataSyncRunRecords, merchelloDataSyncIssues, active merchelloDataSyncSessions, and collect on-disk CSV artifacts
            var allCustomerAuditIds = mergedFromCustomerIds.Append(trackedCustomer.Id).Distinct().ToList();
            var dataSyncRecords = await db.DataSyncRunRecords
                .Where(r => r.EntityKind == "Customer" && allCustomerAuditIds.Contains(r.EntityId))
                .ToListAsync(ct);
            var matchedDataSyncRunIds = new HashSet<Guid>();
            foreach (var rec in dataSyncRecords)
            {
                rec.ExternalKey = anonEmail;
                matchedDataSyncRunIds.Add(rec.RunId);
            }

            var matchedDataSyncIssueIds = new HashSet<Guid>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var ids = await db.DataSyncIssues.AsNoTracking()
                    .Where(i =>
                        (i.EntityKey != null && i.EntityKey.ToLower().Contains(emailVariant)) ||
                        (i.RawValue != null && i.RawValue.ToLower().Contains(emailVariant)) ||
                        (i.SuggestedValue != null && i.SuggestedValue.ToLower().Contains(emailVariant)) ||
                        (i.Message != null && i.Message.ToLower().Contains(emailVariant)))
                    .Select(i => i.Id)
                    .ToListAsync(ct);
                foreach (var id in ids)
                {
                    matchedDataSyncIssueIds.Add(id);
                }
            }
            foreach (var chunk in matchedDataSyncIssueIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var dataSyncIssues = await db.DataSyncIssues
                    .Where(i => chunkIds.Contains(i.Id))
                    .ToListAsync(ct);
                foreach (var issue in dataSyncIssues)
                {
                    matchedDataSyncRunIds.Add(issue.RunId);
                    issue.EntityKey = RedactCustomerTokens(issue.EntityKey, historicalEmails, originalFullName);
                    // Raw/suggested cell values can carry the customer's address or phone, which token redaction misses
                    issue.RawValue = null;
                    issue.SuggestedValue = null;
                    issue.Message = RedactCustomerTokens(issue.Message, historicalEmails, originalFullName) ?? issue.Message;
                }
            }

            var matchedDataSyncSessionIds = new HashSet<Guid>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var ids = await db.DataSyncSessions.AsNoTracking()
                    .Where(s =>
                        (s.DryRunPreviewJson != null && s.DryRunPreviewJson.ToLower().Contains(emailVariant)) ||
                        (s.CellOverridesJson != null && s.CellOverridesJson.ToLower().Contains(emailVariant)) ||
                        (s.LastValidationJson != null && s.LastValidationJson.ToLower().Contains(emailVariant)))
                    .Select(s => s.Id)
                    .ToListAsync(ct);
                foreach (var id in ids)
                {
                    matchedDataSyncSessionIds.Add(id);
                }
            }
            foreach (var chunk in matchedDataSyncSessionIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var sessionsToScrub = await db.DataSyncSessions
                    .Where(s => chunkIds.Contains(s.Id))
                    .ToListAsync(ct);
                foreach (var session in sessionsToScrub)
                {
                    session.DryRunPreviewJson = RedactCustomerTokens(session.DryRunPreviewJson, historicalEmails, originalFullName);
                    session.CellOverridesJson = RedactCustomerTokens(session.CellOverridesJson, historicalEmails, originalFullName);
                    session.LastValidationJson = RedactCustomerTokens(session.LastValidationJson, historicalEmails, originalFullName);
                    if (!string.IsNullOrWhiteSpace(session.ArtifactFilePath))
                    {
                        dataSyncArtifactPathsToDelete.Add(session.ArtifactFilePath);
                        session.ArtifactFilePath = null;
                    }
                    session.DateUpdatedUtc = anonymizedAtUtc;
                }
            }

            // Clear and schedule deletion of CSV artifacts on matched DataSync runs (and any sessions sharing their InputFilePath)
            var matchedRunInputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var chunk in matchedDataSyncRunIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var runsToScrub = await db.DataSyncRuns
                    .Where(r => chunkIds.Contains(r.Id))
                    .ToListAsync(ct);
                foreach (var run in runsToScrub)
                {
                    if (!string.IsNullOrWhiteSpace(run.InputFilePath))
                    {
                        dataSyncArtifactPathsToDelete.Add(run.InputFilePath);
                        matchedRunInputPaths.Add(run.InputFilePath);
                        run.InputFilePath = null;
                    }
                    if (!string.IsNullOrWhiteSpace(run.OutputFilePath))
                    {
                        dataSyncArtifactPathsToDelete.Add(run.OutputFilePath);
                        run.OutputFilePath = null;
                    }
                    if (!string.IsNullOrWhiteSpace(run.ErrorReportFilePath))
                    {
                        dataSyncArtifactPathsToDelete.Add(run.ErrorReportFilePath);
                        run.ErrorReportFilePath = null;
                    }
                }
            }

            if (matchedRunInputPaths.Count > 0)
            {
                var linkedSessions = await db.DataSyncSessions
                    .Where(s => s.ArtifactFilePath != null && matchedRunInputPaths.Contains(s.ArtifactFilePath))
                    .ToListAsync(ct);
                foreach (var linkedSession in linkedSessions)
                {
                    linkedSession.ArtifactFilePath = null;
                    linkedSession.DateUpdatedUtc = anonymizedAtUtc;
                }
            }

            // Collect remaining customer/order DataSync CSV artifacts for post-commit streaming PII scan (never hold EFCoreScope across disk I/O)
            if (dataSyncArtifactService != null && normalizedHistoricalEmails.Count > 0)
            {
                var remainingSessions = await db.DataSyncSessions.AsNoTracking()
                    .Where(s => s.ArtifactFilePath != null &&
                                (s.EntityType == DataSyncEntityType.Customers ||
                                 s.EntityType == DataSyncEntityType.Orders ||
                                 s.EntityType == DataSyncEntityType.Reviews))
                    .Select(s => new { s.Id, s.ArtifactFilePath })
                    .ToListAsync(ct);
                foreach (var s in remainingSessions)
                {
                    if (!string.IsNullOrWhiteSpace(s.ArtifactFilePath) && !dataSyncArtifactPathsToDelete.Contains(s.ArtifactFilePath))
                    {
                        candidateDataSyncArtifacts.Add((s.Id, true, "ArtifactFilePath", s.ArtifactFilePath));
                    }
                }

                var remainingRuns = await db.DataSyncRuns.AsNoTracking()
                    .Where(r => (r.EntityType == DataSyncEntityType.Customers ||
                                 r.EntityType == DataSyncEntityType.Orders ||
                                 r.EntityType == DataSyncEntityType.Reviews) &&
                                (r.InputFilePath != null || r.OutputFilePath != null || r.ErrorReportFilePath != null))
                    .Select(r => new { r.Id, r.InputFilePath, r.OutputFilePath, r.ErrorReportFilePath })
                    .ToListAsync(ct);
                foreach (var r in remainingRuns)
                {
                    if (!string.IsNullOrWhiteSpace(r.InputFilePath) && !dataSyncArtifactPathsToDelete.Contains(r.InputFilePath))
                    {
                        candidateDataSyncArtifacts.Add((r.Id, false, "InputFilePath", r.InputFilePath));
                    }
                    if (!string.IsNullOrWhiteSpace(r.OutputFilePath) && !dataSyncArtifactPathsToDelete.Contains(r.OutputFilePath))
                    {
                        candidateDataSyncArtifacts.Add((r.Id, false, "OutputFilePath", r.OutputFilePath));
                    }
                    if (!string.IsNullOrWhiteSpace(r.ErrorReportFilePath) && !dataSyncArtifactPathsToDelete.Contains(r.ErrorReportFilePath))
                    {
                        candidateDataSyncArtifacts.Add((r.Id, false, "ErrorReportFilePath", r.ErrorReportFilePath));
                    }
                }
            }

            // (18) Scrub merchelloReturns & merchelloReturnLineItems
            var returns = await db.Returns
                .Include(r => r.LineItems)
                .Where(r => r.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            var returnIds = returns.Select(r => r.Id).ToList();
            foreach (var ret in returns)
            {
                ret.CustomerNotes = string.Empty;
                ret.StaffNotes = null;
                ret.RejectionReason = null;
                ret.CancellationReason = null;
                ret.ExtendedData = [];
                ret.DateUpdated = anonymizedAtUtc;

                foreach (var item in ret.LineItems ?? [])
                {
                    item.CustomerComments = null;
                }
            }

            // (19) Scrub merchelloSubscriptions (only cancelled/ended reach here)
            foreach (var sub in subscriptions)
            {
                if (!string.IsNullOrWhiteSpace(sub.ProviderCustomerId))
                {
                    AddExternalRef(
                        externalChecklist,
                        seenExternalRefs,
                        "Subscription Provider",
                        sub.PaymentProviderAlias,
                        sub.ProviderCustomerId,
                        "Verify cancelled subscription customer profile redaction at provider.");
                }

                sub.SavedPaymentMethodId = null;
                sub.ProviderCustomerId = null;
                sub.CancellationReason = null;
                sub.ShippingAddress = null;
                sub.ExtendedData = [];
                sub.DateUpdated = anonymizedAtUtc;
            }

            // (20) Scrub merchelloGiftCards & transactions (never scrub another recipient's PII when customer was only purchaser)
            foreach (var card in giftCards)
            {
                if (card.PurchasedByCustomerId == trackedCustomer.Id)
                {
                    card.PurchasedByCustomerId = null;
                }

                if (card.IssuedToCustomerId == trackedCustomer.Id ||
                    (!string.IsNullOrWhiteSpace(card.RecipientEmail) &&
                     normalizedHistoricalEmails.Contains(card.RecipientEmail.Trim().ToLowerInvariant())))
                {
                    card.IssuedToCustomerId = null;
                    card.RecipientEmail = null;
                    card.RecipientName = null;
                    card.PersonalMessage = null;
                }

                card.ExtendedData = [];
                foreach (var tx in card.Transactions ?? [])
                {
                    tx.Description = RedactCustomerTokens(tx.Description, historicalEmails, originalFullName);
                }

                card.DateUpdated = anonymizedAtUtc;
            }

            // (20b) Scrub merchelloDraftOrders PII while preserving financial totals, tax jurisdiction, and third-party owners
            foreach (var draft in draftOrders)
            {
                // Cross-customer draft order where another customer owns the draft:
                // independently scrub ONLY the address(es)/email matching the erased customer, never cancel or wipe another customer's draft.
                if (draft.CustomerId.HasValue && draft.CustomerId.Value != trackedCustomer.Id)
                {
                    var draftModified = false;
                    if (!string.IsNullOrWhiteSpace(draft.ShippingAddress.Email) &&
                        normalizedHistoricalEmails.Contains(draft.ShippingAddress.Email.Trim().ToLowerInvariant()))
                    {
                        ScrubOwnedAddressInPlace(draft.ShippingAddress, emailReplacement: null);
                        draftModified = true;
                    }

                    if (!string.IsNullOrWhiteSpace(draft.BillingAddress.Email) &&
                        normalizedHistoricalEmails.Contains(draft.BillingAddress.Email.Trim().ToLowerInvariant()))
                    {
                        ScrubOwnedAddressInPlace(draft.BillingAddress, emailReplacement: null);
                        draftModified = true;
                    }

                    if (!string.IsNullOrWhiteSpace(draft.CustomerEmail) &&
                        normalizedHistoricalEmails.Contains(draft.CustomerEmail.Trim().ToLowerInvariant()))
                    {
                        draft.CustomerEmail = null;
                        draftModified = true;
                    }

                    if (draftModified)
                    {
                        draft.DateUpdated = anonymizedAtUtc;
                    }

                    continue;
                }

                if (draft.ReserveInventory && draft.Status is DraftOrderStatus.Open or DraftOrderStatus.LinkSent)
                {
                    draftIdsToReleaseInventoryHolds.Add(draft.Id);
                }

                draft.CustomerId = null;
                draft.CustomerEmail = null;
                draft.PurchaseOrder = null;
                draft.Notes = null;
                draft.PaymentLinkToken = null;
                draft.PaymentLinkUrl = null;
                draft.PaymentLinkLandingUrl = null;
                draft.PaymentLinkExpiresAtUtc = null;
                draft.ExtendedData = [];
                foreach (var dli in draft.LineItems)
                {
                    dli.ExtendedData = [];
                }
                if (draft.Status is DraftOrderStatus.Open or DraftOrderStatus.LinkSent)
                {
                    draft.Status = DraftOrderStatus.Cancelled;
                }
                ScrubOwnedAddressInPlace(draft.BillingAddress, emailReplacement: null);
                ScrubOwnedAddressInPlace(draft.ShippingAddress, emailReplacement: null);
                draft.DateUpdated = anonymizedAtUtc;
            }

            // (21) Remove customerId from SpecificCustomers in Discounts & UpsellRules
            var eligibilityRulesUpdated = await CustomerEligibilityRuleHelper.RemoveCustomerFromEligibilityRulesAsync(
                db,
                trackedCustomer.Id,
                ct);

            // (22) Redact existing customer AuditTrailEntries (including merged source IDs, related entities,
            // historical emails, UserEmail/UserName, ExtendedData, and IpAddress/UserAgent) + append 1 zero-PII compliance record
            var directEntityAuditIds = (await db.AuditTrailEntries.AsNoTracking()
                    .Where(e =>
                        (e.EntityType == "Customer" && allCustomerAuditIds.Contains(e.EntityId)) ||
                        (e.ParentEntityType == "Customer" && e.ParentEntityId.HasValue && allCustomerAuditIds.Contains(e.ParentEntityId.Value)))
                    .Select(e => e.Id)
                    .ToListAsync(ct))
                .ToHashSet();

            await AddAuditEntityMatchesAsync(db, "Invoice", invoiceIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Order", orderIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Shipment", shipmentIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Payment", paymentIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Return", returnIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Subscription", subscriptionIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "DraftOrder", ownedDraftOrderIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "GiftCard", giftCardIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "Basket", basketIdsToDelete.ToList(), directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "AbandonedCheckout", abandonedCheckoutIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "DownloadLink", downloadLinks.Select(d => d.Id).ToList(), directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "SavedPaymentMethod", savedPaymentMethodIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "CustomerAddress", addresses.Select(a => a.Id).ToList(), directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "ProductReview", productReviewIdsList, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "ReviewInvitation", reviewInvitationIds, directEntityAuditIds, ct);
            await AddAuditEntityMatchesAsync(db, "BackInStockSubscription", backInStockIdsForDeliveries, directEntityAuditIds, ct);

            var matchedAuditIds = new HashSet<Guid>(directEntityAuditIds);

            foreach (var emailVariant in emailSearchVariants)
            {
                var emailAuditIds = await db.AuditTrailEntries.AsNoTracking()
                    .Where(e =>
                        (e.EntityReference != null && e.EntityReference.ToLower().Contains(emailVariant)) ||
                        (e.ActionDescription != null && e.ActionDescription.ToLower().Contains(emailVariant)) ||
                        (e.OldValue != null && e.OldValue.ToLower().Contains(emailVariant)) ||
                        (e.NewValue != null && e.NewValue.ToLower().Contains(emailVariant)) ||
                        (e.ChangesJson != null && e.ChangesJson.ToLower().Contains(emailVariant)) ||
                        (e.UserEmail != null && e.UserEmail.ToLower().Contains(emailVariant)) ||
                        (e.UserName != null && e.UserName.ToLower().Contains(emailVariant)))
                    .Select(e => e.Id)
                    .ToListAsync(ct);
                foreach (var id in emailAuditIds)
                {
                    matchedAuditIds.Add(id);
                }
            }

            foreach (var email in normalizedHistoricalEmails)
            {
                var rawLikePattern = BuildSqlLikeContainsPattern(email, isSqlServer);
                var jsonLikePattern = BuildSqlLikeContainsPattern(GetJsonEncodedLowerToken(email), isSqlServer);
                var extAuditQuery = string.Equals(rawLikePattern, jsonLikePattern, StringComparison.Ordinal)
                    ? db.AuditTrailEntries.FromSqlRaw(
                        "SELECT * FROM merchelloAuditTrailEntries WHERE ExtendedData IS NOT NULL AND LOWER(ExtendedData) LIKE {0} ESCAPE '\\'",
                        rawLikePattern)
                    : db.AuditTrailEntries.FromSqlRaw(
                        "SELECT * FROM merchelloAuditTrailEntries WHERE ExtendedData IS NOT NULL AND (LOWER(ExtendedData) LIKE {0} ESCAPE '\\' OR LOWER(ExtendedData) LIKE {1} ESCAPE '\\')",
                        rawLikePattern,
                        jsonLikePattern);

                var extAuditCandidates = await extAuditQuery
                    .AsNoTracking()
                    .Select(e => new { e.Id, e.ExtendedData })
                    .ToListAsync(ct);
                foreach (var candidate in extAuditCandidates)
                {
                    // Exact post-filter verification so SQL LIKE wildcard/collation quirks never over-match unrelated entries
                    if (ExtendedDataContainsAnyToken(candidate.ExtendedData, emailSearchVariants))
                    {
                        matchedAuditIds.Add(candidate.Id);
                    }
                }
            }

            foreach (var chunk in matchedAuditIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var existingAuditEntries = await db.AuditTrailEntries
                    .Where(e => chunkIds.Contains(e.Id))
                    .ToListAsync(ct);

                foreach (var entry in existingAuditEntries)
                {
                    var isDirectCustomerEntry =
                        (entry.EntityType == "Customer" && allCustomerAuditIds.Contains(entry.EntityId)) ||
                        (entry.ParentEntityType == "Customer" && entry.ParentEntityId.HasValue && allCustomerAuditIds.Contains(entry.ParentEntityId.Value));

                    var redactedUserEmail = RedactCustomerTokens(entry.UserEmail, historicalEmails, originalFullName);
                    var redactedUserName = RedactCustomerTokens(entry.UserName, historicalEmails, originalFullName);
                    var userMatchedCustomerPii =
                        !string.Equals(redactedUserEmail, entry.UserEmail, StringComparison.Ordinal) ||
                        !string.Equals(redactedUserName, entry.UserName, StringComparison.Ordinal);

                    if (isDirectCustomerEntry)
                    {
                        entry.EntityReference = anonEmail;
                        entry.OldValue = null;
                        entry.NewValue = null;
                        entry.ChangesJson = null;
                        entry.ActionDescription = GdprRedactedNotePlaceholder;
                        entry.UserEmail = redactedUserEmail;
                        entry.UserName = redactedUserName;
                        entry.IpAddress = null;
                        entry.UserAgent = null;
                        entry.ExtendedData = [];
                    }
                    else
                    {
                        var origRef = entry.EntityReference;
                        var origOld = entry.OldValue;
                        var origNew = entry.NewValue;
                        var origChanges = entry.ChangesJson;
                        var origDesc = entry.ActionDescription;
                        var origExtJson = entry.ExtendedData is { Count: > 0 } ? JsonSerializer.Serialize(entry.ExtendedData) : null;

                        entry.EntityReference = RedactCustomerTokens(entry.EntityReference, historicalEmails, originalFullName, pickedUpByTokens);
                        entry.OldValue = RedactCustomerTokens(entry.OldValue, historicalEmails, originalFullName, pickedUpByTokens);
                        entry.NewValue = RedactCustomerTokens(entry.NewValue, historicalEmails, originalFullName, pickedUpByTokens);
                        entry.ChangesJson = RedactCustomerTokens(entry.ChangesJson, historicalEmails, originalFullName, pickedUpByTokens);
                        entry.ActionDescription = RedactCustomerTokens(entry.ActionDescription, historicalEmails, originalFullName, pickedUpByTokens);
                        entry.UserEmail = redactedUserEmail;
                        entry.UserName = redactedUserName;
                        if (entry.ExtendedData is { Count: > 0 })
                        {
                            entry.ExtendedData = ScrubPiiExtendedData(entry.ExtendedData, historicalEmails, originalFullName, pickedUpByTokens);
                        }

                        var newExtJson = entry.ExtendedData is { Count: > 0 } ? JsonSerializer.Serialize(entry.ExtendedData) : null;
                        var didRedactAnyField =
                            !string.Equals(origRef, entry.EntityReference, StringComparison.Ordinal) ||
                            !string.Equals(origOld, entry.OldValue, StringComparison.Ordinal) ||
                            !string.Equals(origNew, entry.NewValue, StringComparison.Ordinal) ||
                            !string.Equals(origChanges, entry.ChangesJson, StringComparison.Ordinal) ||
                            !string.Equals(origDesc, entry.ActionDescription, StringComparison.Ordinal) ||
                            !string.Equals(origExtJson, newExtJson, StringComparison.Ordinal);

                        var isCustomerLifecycleEntity = entry.EntityType is
                            "Customer" or "Invoice" or "Order" or "Shipment" or "Payment" or
                            "Return" or "Subscription" or "DraftOrder" or "GiftCard" or "Basket" or
                            "AbandonedCheckout" or "DownloadLink" or "SavedPaymentMethod" or "CustomerAddress" or
                            "ProductReview" or "ReviewInvitation" or "BackInStockSubscription";
                        if ((isCustomerLifecycleEntity && (directEntityAuditIds.Contains(entry.Id) || didRedactAnyField)) ||
                            userMatchedCustomerPii)
                        {
                            entry.IpAddress = null;
                            entry.UserAgent = null;
                        }
                    }
                }
            }

            // (23) Redact customer PII tokens from staged MCP action proposals (by raw + JSON-escaped historical emails AND customer IDs)
            var matchedProposalIds = new HashSet<Guid>();
            foreach (var emailVariant in emailSearchVariants)
            {
                var ids = await db.McpActionProposals.AsNoTracking()
                    .Where(p =>
                        (p.Title != null && p.Title.ToLower().Contains(emailVariant)) ||
                        (p.Summary != null && p.Summary.ToLower().Contains(emailVariant)) ||
                        (p.PayloadJson != null && p.PayloadJson.ToLower().Contains(emailVariant)) ||
                        (p.PreviewJson != null && p.PreviewJson.ToLower().Contains(emailVariant)) ||
                        (p.ResultJson != null && p.ResultJson.ToLower().Contains(emailVariant)) ||
                        (p.TargetIdsJson != null && p.TargetIdsJson.ToLower().Contains(emailVariant)) ||
                        (p.ConfirmationPhrase != null && p.ConfirmationPhrase.ToLower().Contains(emailVariant)))
                    .Select(p => p.Id)
                    .ToListAsync(ct);
                foreach (var id in ids)
                {
                    matchedProposalIds.Add(id);
                }
            }

            foreach (var cid in allCustomerAuditIds)
            {
                var cidDashed = cid.ToString("D").ToLowerInvariant();
                var cidPlain = cid.ToString("N").ToLowerInvariant();
                var ids = await db.McpActionProposals.AsNoTracking()
                    .Where(p =>
                        (p.TargetIdsJson != null && (p.TargetIdsJson.ToLower().Contains(cidDashed) || p.TargetIdsJson.ToLower().Contains(cidPlain))) ||
                        (p.PayloadJson != null && (p.PayloadJson.ToLower().Contains(cidDashed) || p.PayloadJson.ToLower().Contains(cidPlain))) ||
                        (p.PreviewJson != null && (p.PreviewJson.ToLower().Contains(cidDashed) || p.PreviewJson.ToLower().Contains(cidPlain))) ||
                        (p.ResultJson != null && (p.ResultJson.ToLower().Contains(cidDashed) || p.ResultJson.ToLower().Contains(cidPlain))))
                    .Select(p => p.Id)
                    .ToListAsync(ct);
                foreach (var id in ids)
                {
                    matchedProposalIds.Add(id);
                }
            }

            foreach (var chunk in matchedProposalIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var matchingProposals = await db.McpActionProposals
                    .Where(p => chunkIds.Contains(p.Id))
                    .ToListAsync(ct);
                foreach (var proposal in matchingProposals)
                {
                    proposal.Title = RedactCustomerTokens(proposal.Title, historicalEmails, originalFullName) ?? string.Empty;
                    proposal.Summary = RedactCustomerTokens(proposal.Summary, historicalEmails, originalFullName) ?? string.Empty;
                    if (proposal.Status is McpProposalStatus.Pending or McpProposalStatus.Executing)
                    {
                        // Cancel live proposals targeting an erased customer so stale proposals cannot execute
                        // post-erasure and no address/phone/free-text PII survives inside PayloadJson/PreviewJson.
                        proposal.Status = McpProposalStatus.Cancelled;
                        proposal.ErrorCode = "gdpr_customer_erased";
                        proposal.DateUpdatedUtc = anonymizedAtUtc;
                    }

                    proposal.PayloadJson = null;
                    proposal.PreviewJson = null;
                    proposal.ResultJson = null;
                    proposal.ConfirmationPhrase = RedactCustomerTokens(proposal.ConfirmationPhrase, historicalEmails, originalFullName);
                }
            }

            // (24) Anonymize ProductReviews (chunked invoiceIds, Title/Body/MerchantReply redaction, PhotosJson cleanup) and cancel/anonymize ReviewInvitations
            var reviewsById = new Dictionary<Guid, ProductReview>();
            var directReviews = await db.ProductReviews
                .Where(r => r.CustomerId == trackedCustomer.Id ||
                            (r.AuthorEmail != null && normalizedHistoricalEmails.Contains(r.AuthorEmail.ToLower())))
                .ToListAsync(ct);
            foreach (var r in directReviews)
            {
                reviewsById[r.Id] = r;
            }
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductReviews
                    .Where(r => r.InvoiceId.HasValue && chunkIds.Contains(r.InvoiceId.Value))
                    .ToListAsync(ct);
                foreach (var r in batch)
                {
                    reviewsById.TryAdd(r.Id, r);
                }
            }

            foreach (var review in reviewsById.Values)
            {
                review.CustomerId = null;
                review.AuthorEmail = null;
                review.AuthorName = "Anonymous";
                review.ReviewerLocation = null;
                if (!string.IsNullOrWhiteSpace(review.Title))
                {
                    review.Title = RedactCustomerTokens(review.Title, historicalEmails, originalFullName);
                }
                if (!string.IsNullOrWhiteSpace(review.Body))
                {
                    review.Body = RedactCustomerTokens(review.Body, historicalEmails, originalFullName) ?? string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(review.MerchantReply))
                {
                    review.MerchantReply = RedactCustomerTokens(review.MerchantReply, historicalEmails, originalFullName);
                }

                if (!string.IsNullOrWhiteSpace(review.PhotosJson))
                {
                    var photos = reviewPhotoService != null
                        ? reviewPhotoService.ParsePhotosJson(review.PhotosJson)
                        : ParseReviewPhotosFallback(review.PhotosJson);
                    foreach (var photo in photos)
                    {
                        if (!string.IsNullOrWhiteSpace(photo.StorageToken))
                        {
                            reviewPhotoTokensToDelete.Add(photo.StorageToken.Trim());
                        }
                    }

                    review.PhotosJson = null;
                }

                review.ExtendedData = [];
                review.IsAnonymized = true;
                review.DateUpdatedUtc = anonymizedAtUtc;
            }

            foreach (var invitation in reviewInvitationsToAnonymize)
            {
                invitation.CustomerId = null;
                invitation.CustomerEmail = anonEmail;
                invitation.CustomerName = "Anonymous";
                invitation.TokenHash = $"erased-{invitation.Id:N}";
                invitation.LastError = null;
                if (invitation.Status is ReviewInvitationStatus.Scheduled
                    or ReviewInvitationStatus.Sent)
                {
                    invitation.Status = ReviewInvitationStatus.Cancelled;
                }
            }

            // (25) Hard-delete Back-in-Stock Waitlist subscriptions (non-financial marketing/restock alerts)
            if (backInStockToDelete.Count > 0)
            {
                db.BackInStockSubscriptions.RemoveRange(backInStockToDelete);
            }

            var complianceAuditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
            {
                StoreId = storeContext?.GetStampStoreId(),
                EntityType = "Customer",
                EntityId = trackedCustomer.Id,
                EntityReference = anonEmail,
                Action = AuditAction.Deleted,
                ActionDescription = $"Customer PII erased under GDPR. Reason: {RedactCustomerTokens(reason, historicalEmails, originalFullName)}",
                UserId = parameters.ActorUserId,
                UserName = parameters.ActorUserName,
                UserEmail = parameters.ActorUserEmail,
                Source = "GdprErasure",
                ExtendedData = new Dictionary<string, object>
                {
                    ["invoicesPreservedAndScrubbed"] = invoices.Count,
                    ["addressesDeleted"] = addresses.Count,
                    ["savedPaymentMethodsRevoked"] = savedMethodsRevoked,
                    ["downloadLinksDeleted"] = downloadLinks.Count,
                    ["outboundDeliveriesScrubbed"] = deliveries.Count,
                    ["deleteLinkedMemberRequested"] = parameters.DeleteLinkedMember
                }
            });
            db.AuditTrailEntries.Add(complianceAuditEntry);

            await db.SaveChangesAsync(ct);

            erasureResult = new CustomerErasureResultDto
            {
                CustomerId = trackedCustomer.Id,
                AnonymizedEmail = anonEmail,
                AnonymizedAtUtc = anonymizedAtUtc,
                AnonymizedBy = trackedCustomer.AnonymizedBy,
                InvoicesPreservedAndScrubbed = invoices.Count,
                OrdersScrubbed = ordersScrubbed,
                ShipmentsScrubbed = shipmentsScrubbed,
                PaymentsScrubbed = paymentsScrubbed,
                AddressesDeleted = addresses.Count,
                SegmentMembershipsDeleted = segmentMembers.Count,
                SavedPaymentMethodsRevoked = savedMethodsRevoked,
                SavedPaymentMethodRevocationFailures = savedMethodRevocationFailures,
                BasketsDeleted = customerBaskets.Count,
                AbandonedCheckoutsScrubbed = abandonedCheckouts.Count,
                DownloadLinksDeleted = downloadLinks.Count,
                OutboundDeliveriesScrubbed = deliveries.Count,
                ReturnsScrubbed = returns.Count,
                SubscriptionsScrubbed = subscriptions.Count,
                GiftCardsScrubbed = giftCards.Count,
                EligibilityRulesUpdated = eligibilityRulesUpdated,
                ExternalProcessorChecklist = externalChecklist,
                Warnings = warnings
            };

            return true;
            });
            scope.Complete();
        }

        if (!txSucceeded || erasureResult == null)
        {
            return result;
        }

        // The erasure is committed. Everything below is best-effort cleanup that must run to completion whatever happens
        // to the request: it uses CancellationToken.None, and every step catches and reports its failure as a warning so
        // the linked member deletion and CustomerErasedNotification are always reached.

        // 3. Delete disk email attachment folders after DB transaction commits
        erasureResult.AttachmentFoldersDeleted = DeleteDeliveryAttachmentFolders(deliveryIdsForAttachmentCleanup, warnings);

        // 3b. Delete customer-uploaded personalization files referenced on erased orders/line items
        if (customLineItemFileService != null && customUploadTokensToDelete.Count > 0)
        {
            foreach (var uploadToken in customUploadTokensToDelete)
            {
                try
                {
                    await customLineItemFileService.DeleteUploadAsync(uploadToken, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to delete custom upload '{uploadToken}': {ex.Message}");
                    logger.LogWarning(ex, "Failed to delete custom upload {UploadToken} during GDPR erasure", uploadToken);
                }
            }
        }

        // 3c. Release any timed inventory holds on cancelled draft orders outside the write scope
        if (draftOrderService != null && draftIdsToReleaseInventoryHolds.Count > 0)
        {
            foreach (var draftId in draftIdsToReleaseInventoryHolds)
            {
                try
                {
                    await draftOrderService.ReleaseInventoryHoldAsync(draftId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to release inventory hold on cancelled draft order {draftId}: {ex.Message}");
                    logger.LogWarning(ex, "Failed to release inventory hold for draft order {DraftId} during GDPR erasure", draftId);
                }
            }
        }

        // 3d. Delete on-disk DataSync CSV artifacts containing erased customer PII (outside EFCoreScope)
        if (dataSyncArtifactService != null)
        {
            foreach (var path in dataSyncArtifactPathsToDelete)
            {
                try
                {
                    await dataSyncArtifactService.DeleteIfExistsAsync(path, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to delete DataSync artifact '{path}': {ex.Message}");
                    logger.LogWarning(ex, "Failed to delete DataSync artifact during GDPR erasure");
                }
            }

            if (candidateDataSyncArtifacts.Count > 0 && normalizedHistoricalEmailsForPostCleanup.Count > 0)
            {
                var matchedCandidateArtifacts = new List<(Guid EntityId, bool IsSession, string Kind, string FilePath)>();
                var checkedPaths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

                foreach (var candidate in candidateDataSyncArtifacts)
                {
                    if (!checkedPaths.TryGetValue(candidate.FilePath, out var containsPii))
                    {
                        var scanResult = await ArtifactContainsAnyEmailAsync(
                            dataSyncArtifactService,
                            candidate.FilePath,
                            normalizedHistoricalEmailsForPostCleanup,
                            CancellationToken.None);
                        if (scanResult == null)
                        {
                            // Never treat an unreadable artifact as clean: it may still hold the erased customer's rows
                            warnings.Add($"DataSync artifact '{candidate.FilePath}' could not be scanned for the erased customer's email address; check it manually.");
                            AddExternalRef(
                                externalChecklist,
                                seenExternalRefs,
                                "DataSync CSV Artifact",
                                "LocalFileSystem",
                                candidate.FilePath,
                                "Could not be scanned during erasure: delete this DataSync CSV file if it contains the erased customer's records.");
                        }

                        containsPii = scanResult == true;
                        checkedPaths[candidate.FilePath] = containsPii;
                    }

                    if (containsPii)
                    {
                        matchedCandidateArtifacts.Add(candidate);
                    }
                }

                if (matchedCandidateArtifacts.Count > 0)
                {
                    foreach (var path in matchedCandidateArtifacts.Select(c => c.FilePath).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            await dataSyncArtifactService.DeleteIfExistsAsync(path, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            warnings.Add($"Failed to delete DataSync artifact '{path}': {ex.Message}");
                            logger.LogWarning(ex, "Failed to delete scanned DataSync artifact during GDPR erasure");
                        }
                    }

                    var matchedSessionIdsToClear = matchedCandidateArtifacts.Where(c => c.IsSession).Select(c => c.EntityId).Distinct().ToList();
                    var matchedRunIdsToClear = matchedCandidateArtifacts.Where(c => !c.IsSession).Select(c => c.EntityId).Distinct().ToList();
                    var deletedPathsSet = matchedCandidateArtifacts.Select(c => c.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    try
                    {
                        using var cleanupScope = efCoreScopeProvider.CreateScope();
                        await cleanupScope.ExecuteWriteWithContextAsync(async db =>
                        {
                            if (matchedSessionIdsToClear.Count > 0)
                            {
                                var sessions = await db.DataSyncSessions
                                    .Where(s => matchedSessionIdsToClear.Contains(s.Id))
                                    .ToListAsync(CancellationToken.None);
                                foreach (var s in sessions)
                                {
                                    if (s.ArtifactFilePath != null && deletedPathsSet.Contains(s.ArtifactFilePath))
                                    {
                                        s.ArtifactFilePath = null;
                                    }
                                }
                            }

                            if (matchedRunIdsToClear.Count > 0)
                            {
                                var runs = await db.DataSyncRuns
                                    .Where(r => matchedRunIdsToClear.Contains(r.Id))
                                    .ToListAsync(CancellationToken.None);
                                foreach (var r in runs)
                                {
                                    if (r.InputFilePath != null && deletedPathsSet.Contains(r.InputFilePath)) r.InputFilePath = null;
                                    if (r.OutputFilePath != null && deletedPathsSet.Contains(r.OutputFilePath)) r.OutputFilePath = null;
                                    if (r.ErrorReportFilePath != null && deletedPathsSet.Contains(r.ErrorReportFilePath)) r.ErrorReportFilePath = null;
                                }
                            }

                            await db.SaveChangesAsync(CancellationToken.None);
                            return true;
                        });
                        cleanupScope.Complete();
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Deleted DataSync artifacts containing the erased customer's email address, but their file references could not be cleared: {ex.Message}");
                        logger.LogWarning(ex, "Failed to clear DataSync artifact references during GDPR erasure of customer {CustomerId}", erasureResult.CustomerId);
                    }
                }
            }
        }
        else if (dataSyncArtifactPathsToDelete.Count > 0)
        {
            foreach (var path in dataSyncArtifactPathsToDelete)
            {
                AddExternalRef(
                    externalChecklist,
                    seenExternalRefs,
                    "DataSync CSV Artifact",
                    "LocalFileSystem",
                    path,
                    "Delete archived DataSync CSV file containing erased customer records.");
            }
        }

        // 3e. Best-effort deletion of uploaded product review photos on disk
        if (reviewPhotoTokensToDelete.Count > 0)
        {
            if (reviewPhotoService != null)
            {
                foreach (var photoToken in reviewPhotoTokensToDelete)
                {
                    try
                    {
                        reviewPhotoService.DeletePhoto(photoToken);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Failed to delete uploaded review photo '{photoToken}': {ex.Message}");
                        logger.LogWarning(ex, "Failed to delete uploaded review photo {PhotoToken} during GDPR erasure", photoToken);
                    }
                }
            }
            else
            {
                foreach (var photoToken in reviewPhotoTokensToDelete)
                {
                    AddExternalRef(
                        externalChecklist,
                        seenExternalRefs,
                        "Review Photo File",
                        "LocalFileSystem",
                        photoToken,
                        "Delete uploaded product review photo associated with the erased customer.");
                }
            }
        }

        // 4. Optional deletion of linked Umbraco Member account
        if (parameters.DeleteLinkedMember && originalMemberKey.HasValue)
        {
            if (memberPrivacyService != null)
            {
                try
                {
                    erasureResult.LinkedMemberDeleted = await memberPrivacyService.DeleteMemberAsync(originalMemberKey.Value, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Customer PII was erased, but linked Umbraco Member {originalMemberKey.Value} could not be deleted: {ex.Message}");
                    logger.LogWarning(ex, "Failed to delete linked Umbraco Member {MemberKey} during GDPR erasure", originalMemberKey.Value);
                }
            }
            else
            {
                warnings.Add($"Linked Umbraco Member {originalMemberKey.Value} could not be deleted because member privacy service is unavailable.");
            }
        }

        // 5. Publish ZERO-PII CustomerErasedNotification (NEVER CustomerSavedNotification or CustomerDeletedNotification!)
        try
        {
            await notificationPublisher.PublishAsync(
                new CustomerErasedNotification(
                    erasureResult.CustomerId,
                    erasureResult.AnonymizedAtUtc,
                    erasureResult.AnonymizedBy,
                    erasureResult.LinkedMemberDeleted,
                    erasureResult.InvoicesPreservedAndScrubbed),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            warnings.Add($"Customer PII was erased, but the customer erased notification could not be published: {ex.Message}");
            logger.LogWarning(ex, "Failed to publish CustomerErasedNotification for customer {CustomerId}", erasureResult.CustomerId);
        }

        result.ResultObject = erasureResult;
        result.AddSuccessMessage("Customer PII erased and anonymized successfully.");

        logger.LogInformation(
            "GDPR erased customer {CustomerId} (InvoicesPreserved={Invoices}, DeliveriesScrubbed={Deliveries}, MemberDeleted={MemberDeleted})",
            erasureResult.CustomerId,
            erasureResult.InvoicesPreservedAndScrubbed,
            erasureResult.OutboundDeliveriesScrubbed,
            erasureResult.LinkedMemberDeleted);

        return result;
    }

    /// <summary>
    /// Deletes the on-disk email attachment folders of the given outbound deliveries (idempotent: a missing folder is
    /// simply not counted). Failures are reported as warnings, never thrown.
    /// </summary>
    private int DeleteDeliveryAttachmentFolders(IEnumerable<Guid> deliveryIds, List<string> warnings)
    {
        if (emailAttachmentStorageService == null)
        {
            return 0;
        }

        var deleted = 0;
        foreach (var deliveryId in deliveryIds.Distinct())
        {
            try
            {
                if (emailAttachmentStorageService.DeleteDeliveryAttachments(deliveryId))
                {
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Failed to delete email attachments for delivery {deliveryId}: {ex.Message}");
                logger.LogWarning(ex, "Failed to delete email attachments for delivery {DeliveryId} during GDPR erasure", deliveryId);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Cleanup-only re-run for a customer whose erasure already committed, for example when the original request's
    /// post-commit phase was interrupted. The customer is never re-anonymized and nothing is republished:
    /// <see cref="CustomerErasedNotification"/> drives webhooks and Automate triggers that must fire once per erasure
    /// (the original request always reaches it, because its post-commit phase cannot be aborted). Only the idempotent
    /// cleanup whose targets can still be found by ID is repeated: the email attachment folders of outbound deliveries
    /// linked to the customer and their invoices, orders, shipments, payments, gift cards and subscriptions. Targets that
    /// were identified by the erased email address or member key (linked member, DataSync artifact scans, custom uploads,
    /// draft inventory holds) cannot be found again and are reported for manual verification.
    /// </summary>
    private async Task<CrudResult<CustomerErasureResultDto>> RerunPostErasureCleanupAsync(Customer customer)
    {
        var result = new CrudResult<CustomerErasureResultDto>();
        List<string> warnings = [];
        var anonymizedOn = customer.DateAnonymizedUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "an earlier date";

        HashSet<Guid> deliveryIds = [];
        if (emailAttachmentStorageService != null)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            deliveryIds = await scope.ExecuteWithContextAsync(async db =>
            {
                var customerId = customer.Id;
                var invoiceIds = await db.Invoices.AsNoTracking()
                    .Where(i => i.CustomerId == customerId)
                    .Select(i => i.Id)
                    .ToListAsync(CancellationToken.None);
                var orderIds = await db.Orders.AsNoTracking()
                    .Where(o => db.Invoices.Any(i => i.Id == o.InvoiceId && i.CustomerId == customerId))
                    .Select(o => o.Id)
                    .ToListAsync(CancellationToken.None);
                var shipmentIds = await db.Shipments.AsNoTracking()
                    .Where(s => db.Orders.Any(o => o.Id == s.OrderId &&
                                                   db.Invoices.Any(i => i.Id == o.InvoiceId && i.CustomerId == customerId)))
                    .Select(s => s.Id)
                    .ToListAsync(CancellationToken.None);
                var paymentIds = await db.Payments.AsNoTracking()
                    .Where(p => db.Invoices.Any(i => i.Id == p.InvoiceId && i.CustomerId == customerId))
                    .Select(p => p.Id)
                    .ToListAsync(CancellationToken.None);
                var giftCardIds = await db.GiftCards.AsNoTracking()
                    .Where(g => g.PurchasedByCustomerId == customerId || g.IssuedToCustomerId == customerId)
                    .Select(g => g.Id)
                    .ToListAsync(CancellationToken.None);
                var subscriptionIds = await db.Subscriptions.AsNoTracking()
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => s.Id)
                    .ToListAsync(CancellationToken.None);
                var cleanupReturnIds = (await db.Returns.AsNoTracking()
                        .Where(r => r.CustomerId == customerId)
                        .Select(r => r.Id)
                        .ToListAsync(CancellationToken.None))
                    .ToHashSet();
                foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.Returns.AsNoTracking()
                        .Where(r => chunkIds.Contains(r.InvoiceId))
                        .Select(r => r.Id)
                        .ToListAsync(CancellationToken.None);
                    foreach (var rid in batch)
                    {
                        cleanupReturnIds.Add(rid);
                    }
                }

                return await GetMatchingOutboundDeliveryIdsAsync(
                    db,
                    customerId,
                    invoiceIds,
                    orderIds,
                    shipmentIds,
                    paymentIds,
                    abandonedCheckoutIds: [],
                    basketIds: [],
                    normalizedEmails: [],
                    emailOnly: false,
                    CancellationToken.None,
                    giftCardIds: giftCardIds,
                    subscriptionIds: subscriptionIds,
                    returnIds: cleanupReturnIds.ToList());
            });
            scope.Complete();
        }

        var attachmentFoldersDeleted = DeleteDeliveryAttachmentFolders(deliveryIds, warnings);

        warnings.Add(
            $"Customer was already anonymized on {anonymizedOn}; only the post-erasure cleanup that can still be found by ID " +
            "(email attachment folders) was repeated. Linked member deletion, DataSync artifact scans, custom upload files and " +
            "draft-order inventory holds were identified by the erased email address or member key: verify them manually.");

        result.ResultObject = new CustomerErasureResultDto
        {
            CustomerId = customer.Id,
            AnonymizedEmail = customer.Email,
            AnonymizedAtUtc = customer.DateAnonymizedUtc ?? customer.DateUpdated,
            AnonymizedBy = customer.AnonymizedBy,
            AttachmentFoldersDeleted = attachmentFoldersDeleted,
            Warnings = warnings
        };
        result.AddSuccessMessage($"Customer was already anonymized on {anonymizedOn}; the post-erasure cleanup was re-run.");

        logger.LogInformation(
            "GDPR erasure cleanup re-run for already anonymized customer {CustomerId} (AttachmentFoldersDeleted={AttachmentFolders})",
            customer.Id,
            attachmentFoldersDeleted);

        return result;
    }

    private const int SqlInClauseChunkSize = 500;

    private static void CollectUploadTokens(
        string? customPropertiesJson,
        ICustomLineItemFileService? fileService,
        HashSet<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(customPropertiesJson) || fileService == null)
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

    internal static List<ReviewPhotoDescriptor> ParseReviewPhotosFallback(string photosJson)
    {
        try
        {
            return JsonSerializer.Deserialize<List<ReviewPhotoDescriptor>>(photosJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static async Task HarvestCustomerOwnedHistoricalEmailsAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<Guid> allCustomerAuditIds,
        HashSet<string> historicalEmails,
        CancellationToken ct)
    {
        static void AddIfRealEmail(HashSet<string> target, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            if (trimmed.Contains('@') && !trimmed.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(trimmed);
            }
        }

        var abandonedEmails = await db.AbandonedCheckouts.AsNoTracking()
            .Where(a => a.CustomerId == customerId && a.Email != null)
            .Select(a => a.Email)
            .ToListAsync(ct);
        foreach (var email in abandonedEmails)
        {
            AddIfRealEmail(historicalEmails, email);
        }

        var customerBaskets = await db.Baskets.AsNoTracking()
            .Where(b => b.CustomerId == customerId)
            .Select(b => new { BillingEmail = b.BillingAddress.Email, ShippingEmail = b.ShippingAddress.Email })
            .ToListAsync(ct);
        foreach (var basket in customerBaskets)
        {
            AddIfRealEmail(historicalEmails, basket.BillingEmail);
            AddIfRealEmail(historicalEmails, basket.ShippingEmail);
        }

        var savedMethodEmails = await db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.CustomerId == customerId && m.BillingEmail != null)
            .Select(m => m.BillingEmail)
            .ToListAsync(ct);
        foreach (var email in savedMethodEmails)
        {
            AddIfRealEmail(historicalEmails, email);
        }

        var draftEmails = await db.DraftOrders.AsNoTracking()
            .Where(d => d.CustomerId == customerId)
            .Select(d => new
            {
                d.CustomerEmail,
                BillingEmail = d.BillingAddress.Email,
                ShippingEmail = d.ShippingAddress.Email
            })
            .ToListAsync(ct);
        foreach (var draft in draftEmails)
        {
            AddIfRealEmail(historicalEmails, draft.CustomerEmail);
            AddIfRealEmail(historicalEmails, draft.BillingEmail);
            AddIfRealEmail(historicalEmails, draft.ShippingEmail);
        }

        var reviewInvitationEmails = await db.ReviewInvitations.AsNoTracking()
            .Where(i => i.CustomerId == customerId)
            .Select(i => i.CustomerEmail)
            .ToListAsync(ct);
        foreach (var email in reviewInvitationEmails)
        {
            AddIfRealEmail(historicalEmails, email);
        }

        var backInStockEmails = await db.BackInStockSubscriptions.AsNoTracking()
            .Where(b => b.CustomerId == customerId)
            .Select(b => b.Email)
            .ToListAsync(ct);
        foreach (var email in backInStockEmails)
        {
            AddIfRealEmail(historicalEmails, email);
        }

        var productReviewEmails = await db.ProductReviews.AsNoTracking()
            .Where(r => r.CustomerId == customerId && r.AuthorEmail != null)
            .Select(r => r.AuthorEmail)
            .ToListAsync(ct);
        foreach (var email in productReviewEmails)
        {
            AddIfRealEmail(historicalEmails, email);
        }

        if (allCustomerAuditIds.Count > 0)
        {
            var auditRefs = await db.AuditTrailEntries.AsNoTracking()
                .Where(e => e.EntityType == "Customer" &&
                            allCustomerAuditIds.Contains(e.EntityId) &&
                            e.EntityReference != null)
                .Select(e => e.EntityReference)
                .ToListAsync(ct);
            foreach (var entityRef in auditRefs)
            {
                AddIfRealEmail(historicalEmails, entityRef);
            }
        }
    }

    internal static async Task<List<Basket>> FindEmailMatchedGuestBasketsAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<string> normalizedHistoricalEmails,
        bool asNoTracking,
        CancellationToken ct)
    {
        if (normalizedHistoricalEmails.Count == 0)
        {
            return [];
        }

        var isSqlServer = !db.Database.IsSqlite();
        var matchedById = new Dictionary<Guid, Basket>();

        foreach (var normalizedEmail in normalizedHistoricalEmails)
        {
            if (string.IsNullOrWhiteSpace(normalizedEmail))
            {
                continue;
            }

            var rawLikePattern = BuildSqlLikeContainsPattern(normalizedEmail, isSqlServer);
            var jsonLikePattern = BuildSqlLikeContainsPattern(GetJsonEncodedLowerToken(normalizedEmail), isSqlServer);
            var guestBasketQuery = string.Equals(rawLikePattern, jsonLikePattern, StringComparison.Ordinal)
                ? db.Baskets.FromSqlRaw(
                    "SELECT * FROM merchelloBaskets WHERE CustomerId IS NULL AND ((BillingAddress IS NOT NULL AND LOWER(BillingAddress) LIKE {0} ESCAPE '\\') OR (ShippingAddress IS NOT NULL AND LOWER(ShippingAddress) LIKE {0} ESCAPE '\\'))",
                    rawLikePattern)
                : db.Baskets.FromSqlRaw(
                    "SELECT * FROM merchelloBaskets WHERE CustomerId IS NULL AND ((BillingAddress IS NOT NULL AND (LOWER(BillingAddress) LIKE {0} ESCAPE '\\' OR LOWER(BillingAddress) LIKE {1} ESCAPE '\\')) OR (ShippingAddress IS NOT NULL AND (LOWER(ShippingAddress) LIKE {0} ESCAPE '\\' OR LOWER(ShippingAddress) LIKE {1} ESCAPE '\\')))",
                    rawLikePattern,
                    jsonLikePattern);

            if (asNoTracking)
            {
                guestBasketQuery = guestBasketQuery.AsNoTracking();
            }

            var guestCandidates = await guestBasketQuery.ToListAsync(ct);
            foreach (var guestBasket in guestCandidates)
            {
                if (ContainsExactEmailAddress(guestBasket.BillingAddress?.Email, normalizedEmail) ||
                    ContainsExactEmailAddress(guestBasket.ShippingAddress?.Email, normalizedEmail))
                {
                    matchedById.TryAdd(guestBasket.Id, guestBasket);
                }
            }
        }

        return matchedById.Values.ToList();
    }

    internal static async Task<HashSet<Guid>> GetMatchingOutboundDeliveryIdsAsync(
        MerchelloDbContext db,
        Guid customerId,
        List<Guid> invoiceIds,
        List<Guid> orderIds,
        List<Guid> shipmentIds,
        List<Guid> paymentIds,
        List<Guid> abandonedCheckoutIds,
        List<Guid> basketIds,
        IReadOnlyCollection<string> normalizedEmails,
        bool emailOnly,
        CancellationToken ct,
        List<Guid>? draftOrderIds = null,
        List<Guid>? giftCardIds = null,
        List<Guid>? subscriptionIds = null,
        List<Guid>? reviewInvitationIds = null,
        List<Guid>? returnIds = null,
        List<Guid>? backInStockSubscriptionIds = null,
        List<Guid>? productReviewIds = null)
    {
        IQueryable<OutboundDelivery> baseQuery = db.OutboundDeliveries.AsNoTracking();
        if (emailOnly)
        {
            baseQuery = baseQuery.Where(d => d.DeliveryType == OutboundDeliveryType.Email);
        }

        // Direct Customer entity matches
        var matchingIds = (await baseQuery
                .Where(d => d.EntityType == "Customer" && d.EntityId == customerId)
                .Select(d => d.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var distinctEmails = normalizedEmails
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Exact email address matches in EmailRecipients and CC/BCC ExtendedData (server-side SQL LIKE prefilter + exact token verification)
        foreach (var normalizedEmail in distinctEmails)
        {
            var recipientCandidates = await baseQuery
                .Where(d => d.EmailRecipients != null && d.EmailRecipients.ToLower().Contains(normalizedEmail))
                .Select(d => new { d.Id, d.EmailRecipients })
                .ToListAsync(ct);

            foreach (var candidate in recipientCandidates)
            {
                if (ContainsExactEmailAddress(candidate.EmailRecipients, normalizedEmail))
                {
                    matchingIds.Add(candidate.Id);
                }
            }

            // Server-side SQL LIKE prefilter on ExtendedData (matching both raw email and JSON-escaped form, e.g. '+' -> '\u002b')
            var isSqlServer = !db.Database.IsSqlite();
            var rawLikePattern = BuildSqlLikeContainsPattern(normalizedEmail, isSqlServer);
            var jsonLikePattern = BuildSqlLikeContainsPattern(GetJsonEncodedLowerToken(normalizedEmail), isSqlServer);
            var ccBccQuery = string.Equals(rawLikePattern, jsonLikePattern, StringComparison.Ordinal)
                ? db.OutboundDeliveries.FromSqlRaw(
                    "SELECT * FROM merchelloOutboundDeliveries WHERE DeliveryType = {0} AND ExtendedData IS NOT NULL AND LOWER(ExtendedData) LIKE {1} ESCAPE '\\'",
                    (int)OutboundDeliveryType.Email,
                    rawLikePattern)
                : db.OutboundDeliveries.FromSqlRaw(
                    "SELECT * FROM merchelloOutboundDeliveries WHERE DeliveryType = {0} AND ExtendedData IS NOT NULL AND (LOWER(ExtendedData) LIKE {1} ESCAPE '\\' OR LOWER(ExtendedData) LIKE {2} ESCAPE '\\')",
                    (int)OutboundDeliveryType.Email,
                    rawLikePattern,
                    jsonLikePattern);

            var ccBccCandidates = await ccBccQuery
                .AsNoTracking()
                .Select(d => new { d.Id, d.ExtendedData })
                .ToListAsync(ct);

            foreach (var candidate in ccBccCandidates)
            {
                if (candidate.ExtendedData == null || candidate.ExtendedData.Count == 0)
                {
                    continue;
                }

                var cc = candidate.ExtendedData.TryGetValue("cc", out var ccObj) ? ccObj?.UnwrapJsonElement()?.ToString() : null;
                var bcc = candidate.ExtendedData.TryGetValue("bcc", out var bccObj) ? bccObj?.UnwrapJsonElement()?.ToString() : null;
                var replyTo = candidate.ExtendedData.TryGetValue("replyTo", out var replyToObj) ? replyToObj?.UnwrapJsonElement()?.ToString() : null;
                if (ContainsExactEmailAddress(cc, normalizedEmail) ||
                    ContainsExactEmailAddress(bcc, normalizedEmail) ||
                    ContainsExactEmailAddress(replyTo, normalizedEmail))
                {
                    matchingIds.Add(candidate.Id);
                }
            }
        }

        await AddEntityMatchesAsync(baseQuery, "Invoice", invoiceIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Order", orderIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Shipment", shipmentIds, matchingIds, ct);
        // Match "Payment" against BOTH paymentIds and invoiceIds so historical rows stamped with (EntityType="Payment", EntityId=InvoiceId) are also covered
        await AddEntityMatchesAsync(baseQuery, "Payment", paymentIds.Concat(invoiceIds).Distinct().ToList(), matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "AbandonedCheckout", abandonedCheckoutIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Basket", basketIds, matchingIds, ct);
        if (draftOrderIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "DraftOrder", draftOrderIds, matchingIds, ct);
        }
        if (giftCardIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "GiftCard", giftCardIds, matchingIds, ct);
        }
        if (subscriptionIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "Subscription", subscriptionIds, matchingIds, ct);
        }
        if (reviewInvitationIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "ReviewInvitation", reviewInvitationIds, matchingIds, ct);
        }
        if (returnIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "Return", returnIds, matchingIds, ct);
        }
        if (backInStockSubscriptionIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "BackInStockSubscription", backInStockSubscriptionIds, matchingIds, ct);
        }
        if (productReviewIds is { Count: > 0 })
        {
            await AddEntityMatchesAsync(baseQuery, "ProductReview", productReviewIds, matchingIds, ct);
        }

        return matchingIds;
    }

    private static async Task AddEntityMatchesAsync(
        IQueryable<OutboundDelivery> baseQuery,
        string entityType,
        List<Guid> entityIds,
        HashSet<Guid> matchingIds,
        CancellationToken ct)
    {
        if (entityIds.Count == 0)
        {
            return;
        }

        foreach (var chunk in entityIds.Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var ids = await baseQuery
                .Where(d => d.EntityType == entityType && d.EntityId.HasValue && chunkIds.Contains(d.EntityId.Value))
                .Select(d => d.Id)
                .ToListAsync(ct);
            foreach (var id in ids)
            {
                matchingIds.Add(id);
            }
        }
    }

    /// <summary>
    /// True when <paramref name="loweredToken"/> occurs in <paramref name="text"/> (case-insensitively) with no letter or
    /// digit directly before or after it, so "1001" matches <c>"ref":"1001"</c> but not <c>"ref":"21001"</c>.
    /// </summary>
    private static bool ContainsDelimitedToken(string? text, string loweredToken)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(loweredToken))
        {
            return false;
        }

        var index = text.IndexOf(loweredToken, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var end = index + loweredToken.Length;
            var boundedBefore = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var boundedAfter = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (boundedBefore && boundedAfter)
            {
                return true;
            }

            index = text.IndexOf(loweredToken, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static bool ContainsExactEmailAddress(string? recipientList, string normalizedEmail)
    {
        if (string.IsNullOrWhiteSpace(recipientList) || string.IsNullOrWhiteSpace(normalizedEmail))
        {
            return false;
        }

        var parts = recipientList.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var candidate = part;
            var ltIndex = candidate.IndexOf('<');
            var gtIndex = candidate.IndexOf('>');
            if (ltIndex >= 0 && gtIndex > ltIndex)
            {
                candidate = candidate[(ltIndex + 1)..gtIndex];
            }

            candidate = candidate.Trim().Trim('"', '\'');
            if (string.Equals(candidate, normalizedEmail, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static AddressDto? TryDeserializeAddressFromExtendedData(Dictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var json = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var address = JsonSerializer.Deserialize<Address>(json);
            return address != null ? MapAddressToDto(address) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildAnonymizedEmail(Guid customerId) =>
        $"anonymized-{customerId:N}@deleted.invalid";

    private static bool IsActiveSubscriptionStatus(SubscriptionStatus status) =>
        status is SubscriptionStatus.Active
            or SubscriptionStatus.Trialing
            or SubscriptionStatus.Paused
            or SubscriptionStatus.PastDue
            or SubscriptionStatus.Unpaid;

    private static void ScrubOwnedAddressInPlace(Address address, string? emailReplacement)
    {
        // Preserve Country, CountryCode, CountyState.Name, and CountyState.RegionCode for tax law compliance
        address.Name = AnonymizedNamePlaceholder;
        address.Company = null;
        address.AddressOne = null;
        address.AddressTwo = null;
        address.TownCity = null;
        address.PostalCode = null;
        address.Phone = null;
        address.Email = emailReplacement;
    }

    private Address BuildScrubbedJsonAddress(Address original)
    {
        var scrubbed = addressFactory.CreateAddress(
            name: AnonymizedNamePlaceholder,
            addressOne: null,
            addressTwo: null,
            townCity: null,
            postalCode: null,
            countryCode: original.CountryCode,
            countyState: original.CountyState?.Name,
            regionCode: original.CountyState?.RegionCode,
            company: null,
            phone: null,
            email: null);
        scrubbed.Country = original.Country;
        return scrubbed;
    }

    internal static string? RedactCustomerTokens(string? input, string originalEmail, string originalFullName) =>
        RedactCustomerTokens(input, string.IsNullOrWhiteSpace(originalEmail) ? [] : [originalEmail], originalFullName);

    internal static string? RedactCustomerTokens(
        string? input,
        IEnumerable<string> emails,
        string originalFullName,
        IEnumerable<string>? additionalPiiTokens = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var output = input;
        var tokens = new List<string>();
        foreach (var email in emails)
        {
            if (!string.IsNullOrWhiteSpace(email))
            {
                tokens.Add(email);
            }
        }

        if (!string.IsNullOrWhiteSpace(originalFullName) && originalFullName.Length >= 3)
        {
            tokens.Add(originalFullName);
        }

        if (additionalPiiTokens != null)
        {
            foreach (var token in additionalPiiTokens)
            {
                if (!string.IsNullOrWhiteSpace(token) && token.Length >= 3)
                {
                    tokens.Add(token);
                }
            }
        }

        // Replace longest tokens first so composite PII strings (e.g. "Sam Collector (Driving Licence)")
        // are fully redacted before shorter substrings (e.g. "Sam Collector") match partially.
        foreach (var token in tokens
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(t => t.Length))
        {
            output = output.Replace(token, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase);

            var jsonEncodedToken = GetJsonEncodedToken(token);
            if (!string.Equals(jsonEncodedToken, token, StringComparison.OrdinalIgnoreCase))
            {
                output = output.Replace(jsonEncodedToken, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase);
            }
        }

        return output;
    }

    internal static Dictionary<string, object> ScrubPiiExtendedData(
        Dictionary<string, object> extendedData,
        IEnumerable<string> emails,
        string originalFullName,
        IEnumerable<string>? additionalPiiTokens = null)
    {
        var scrubbed = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in extendedData)
        {
            if (LineItemAndOrderPiiExtendedDataKeys.Contains(kvp.Key))
            {
                continue;
            }

            var unwrapped = kvp.Value.UnwrapJsonElement();
            if (unwrapped is string strVal)
            {
                scrubbed[kvp.Key] = RedactCustomerTokens(strVal, emails, originalFullName, additionalPiiTokens) ?? string.Empty;
            }
            else if (kvp.Value is JsonElement jsonEl &&
                     jsonEl.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                var node = JsonNode.Parse(jsonEl.GetRawText());
                if (node != null)
                {
                    RedactJsonNodeStrings(node, emails, originalFullName, additionalPiiTokens);
                    scrubbed[kvp.Key] = JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());
                }
                else
                {
                    scrubbed[kvp.Key] = kvp.Value;
                }
            }
            else
            {
                scrubbed[kvp.Key] = kvp.Value;
            }
        }

        return scrubbed;
    }

    private static void RedactJsonNodeStrings(
        JsonNode node,
        IEnumerable<string> emails,
        string originalFullName,
        IEnumerable<string>? additionalPiiTokens = null)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kvp => kvp.Key).ToList())
            {
                var child = obj[key];
                if (child is JsonValue val && val.TryGetValue<string>(out var strVal))
                {
                    var redacted = RedactCustomerTokens(strVal, emails, originalFullName, additionalPiiTokens);
                    if (!string.Equals(redacted, strVal, StringComparison.Ordinal))
                    {
                        obj[key] = redacted;
                    }
                }
                else if (child != null)
                {
                    RedactJsonNodeStrings(child, emails, originalFullName, additionalPiiTokens);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                var child = arr[i];
                if (child is JsonValue val && val.TryGetValue<string>(out var strVal))
                {
                    var redacted = RedactCustomerTokens(strVal, emails, originalFullName, additionalPiiTokens);
                    if (!string.Equals(redacted, strVal, StringComparison.Ordinal))
                    {
                        arr[i] = redacted;
                    }
                }
                else if (child != null)
                {
                    RedactJsonNodeStrings(child, emails, originalFullName, additionalPiiTokens);
                }
            }
        }
    }

    internal static string BuildSqlLikeContainsPattern(string token, bool isSqlServer)
    {
        var escaped = token
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        if (isSqlServer)
        {
            escaped = escaped.Replace("[", "\\[", StringComparison.Ordinal);
        }

        return $"%{escaped}%";
    }

    private static string GetJsonEncodedToken(string token)
    {
        var serialized = JsonSerializer.Serialize(token);
        return serialized.Length >= 2
            ? serialized[1..^1]
            : token;
    }

    internal static string GetJsonEncodedLowerToken(string token) =>
        GetJsonEncodedToken(token).ToLowerInvariant();

    internal static List<string> BuildEmailSearchVariants(IReadOnlyCollection<string> normalizedEmails)
    {
        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var email in normalizedEmails)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                continue;
            }

            variants.Add(email);
            variants.Add(GetJsonEncodedLowerToken(email));
        }

        return variants.ToList();
    }

    internal static bool ExtendedDataContainsAnyToken(
        Dictionary<string, object>? extendedData,
        IReadOnlyCollection<string> lowercaseTokens)
    {
        if (extendedData == null || extendedData.Count == 0 || lowercaseTokens.Count == 0)
        {
            return false;
        }

        var serialized = JsonSerializer.Serialize(extendedData);
        foreach (var token in lowercaseTokens)
        {
            if (serialized.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Streams a DataSync CSV artifact looking for any of the erased customer's email addresses.
    /// Returns <c>null</c> when the artifact could not be read (I/O error, cancellation): the caller must not treat that as clean.
    /// </summary>
    private async Task<bool?> ArtifactContainsAnyEmailAsync(
        IDataSyncArtifactService artifactService,
        string filePath,
        IReadOnlyCollection<string> normalizedEmails,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await artifactService.OpenReadAsync(filePath, ct);
            if (stream == null)
            {
                return false;
            }

            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                foreach (var email in normalizedEmails)
                {
                    if (line.Contains(email, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not scan DataSync artifact {FilePath} during GDPR erasure", filePath);
            return null;
        }
    }

    private static async Task AddAuditEntityMatchesAsync(
        MerchelloDbContext db,
        string entityType,
        List<Guid> entityIds,
        HashSet<Guid> matchingIds,
        CancellationToken ct)
    {
        if (entityIds.Count == 0)
        {
            return;
        }

        foreach (var chunk in entityIds.Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var ids = await db.AuditTrailEntries.AsNoTracking()
                .Where(e =>
                    (e.EntityType == entityType && chunkIds.Contains(e.EntityId)) ||
                    (e.ParentEntityType == entityType && e.ParentEntityId.HasValue && chunkIds.Contains(e.ParentEntityId.Value)))
                .Select(e => e.Id)
                .ToListAsync(ct);
            foreach (var id in ids)
            {
                matchingIds.Add(id);
            }
        }
    }

    private static List<Guid> ExtractMergedFromCustomerIds(Dictionary<string, object>? extendedData)
    {
        List<Guid> ids = [];
        foreach (var item in ExtractStringListFromExtendedData(extendedData, CustomerMergeService.MergedFromExtendedDataKey))
        {
            if (Guid.TryParse(item, out var g))
            {
                ids.Add(g);
            }
        }

        return ids;
    }

    private static List<string> ExtractMergedFromEmails(Dictionary<string, object>? extendedData) =>
        ExtractStringListFromExtendedData(extendedData, CustomerMergeService.MergedFromEmailsExtendedDataKey);

    private static List<string> ExtractStringListFromExtendedData(Dictionary<string, object>? extendedData, string key)
    {
        List<string> values = [];
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return values;
        }

        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var str = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    values.Add(str);
                }
            }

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
        else if (unwrapped is string jsonOrSingle && !string.IsNullOrWhiteSpace(jsonOrSingle))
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
                catch
                {
                    // Ignore malformed history payload
                }
            }
            else
            {
                values.Add(jsonOrSingle);
            }
        }

        return values;
    }

    private static void CollectInvoiceExternalSystems(
        Invoice invoice,
        List<ExternalProcessorChecklistItemDto> checklist,
        HashSet<string> seenRefs)
    {
        if (invoice.ExtendedData == null || invoice.ExtendedData.Count == 0)
        {
            return;
        }

        string? taxProviderAlias = null;
        string? taxTransactionId = null;

        if (invoice.ExtendedData.TryGetValue("TaxProviderAlias", out var aliasObj))
        {
            taxProviderAlias = aliasObj?.UnwrapJsonElement()?.ToString();
        }

        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderTransactionId, out var txObj))
        {
            taxTransactionId = txObj?.UnwrapJsonElement()?.ToString();
        }

        string? recordedTaxTransactionId = null;
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId, out var recordedTxObj))
        {
            recordedTaxTransactionId = recordedTxObj?.UnwrapJsonElement()?.ToString();
        }

        var providerLabel = string.IsNullOrWhiteSpace(taxProviderAlias) ? "ExternalTaxProvider" : taxProviderAlias;

        if (!string.IsNullOrWhiteSpace(taxTransactionId))
        {
            AddExternalRef(
                checklist,
                seenRefs,
                "Tax Provider",
                providerLabel,
                taxTransactionId,
                "Tax transaction archived by external tax provider for statutory tax reporting.");
        }

        if (!string.IsNullOrWhiteSpace(recordedTaxTransactionId) &&
            !string.Equals(recordedTaxTransactionId, taxTransactionId, StringComparison.Ordinal))
        {
            AddExternalRef(
                checklist,
                seenRefs,
                "Tax Provider",
                providerLabel,
                recordedTaxTransactionId,
                "Finalized tax transaction recorded by external tax provider for statutory tax reporting.");
        }
    }

    private static void AddExternalRef(
        List<ExternalProcessorChecklistItemDto> checklist,
        HashSet<string> seenRefs,
        string category,
        string provider,
        string externalReference,
        string actionRequired)
    {
        var key = $"{category}|{provider}|{externalReference}";
        if (seenRefs.Add(key))
        {
            checklist.Add(new ExternalProcessorChecklistItemDto
            {
                Category = category,
                Provider = provider,
                ExternalReference = externalReference,
                ActionRequired = actionRequired
            });
        }
    }

    private static Dictionary<string, object?> SanitizeExtendedData(Dictionary<string, object>? extendedData)
    {
        Dictionary<string, object?> result = [];
        if (extendedData == null)
        {
            return result;
        }

        foreach (var kvp in extendedData)
        {
            if (SensitiveExtendedDataSubstrings.Any(s => kvp.Key.Contains(s, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            result[kvp.Key] = kvp.Value?.UnwrapJsonElement();
        }

        return result;
    }

    private static AddressDto MapAddressToDto(Address address) => new()
    {
        Name = address.Name,
        Company = address.Company,
        AddressOne = address.AddressOne,
        AddressTwo = address.AddressTwo,
        TownCity = address.TownCity,
        CountyState = string.IsNullOrWhiteSpace(address.CountyState?.Name)
            ? address.CountyState?.RegionCode
            : address.CountyState?.Name,
        RegionCode = address.CountyState?.RegionCode,
        PostalCode = address.PostalCode,
        Country = address.Country,
        CountryCode = address.CountryCode,
        Email = address.Email,
        Phone = address.Phone
    };
}
