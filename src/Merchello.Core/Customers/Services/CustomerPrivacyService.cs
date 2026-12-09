using System.Text.Json;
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
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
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
    IDraftOrderService? draftOrderService = null) : ICustomerPrivacyService
{
    private const string AnonymizedNamePlaceholder = "Anonymized";
    private const string RedactedPlaceholder = "[Redacted]";
    private const string GdprRedactedNotePlaceholder = "[Redacted for GDPR erasure]";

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
        "attachmentNames"
    };

    /// <inheritdoc />
    public async Task<CrudResult<CustomerPrivacySummaryDto>> GetPrivacySummaryAsync(
        Guid customerId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerPrivacySummaryDto>();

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
                var returnCount = await db.Returns.AsNoTracking()
                    .CountAsync(r => r.CustomerId == customerId, ct);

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

                var matchingOutboundIds = await GetMatchingOutboundDeliveryIdsAsync(
                    db,
                    customerId,
                    invoiceIds,
                    orderIds,
                    shipmentIds,
                    paymentIds,
                    abandonedCheckoutIds,
                    basketIds,
                    normalizedEmail,
                    emailOnly: true,
                    ct,
                    draftOrderIds,
                    giftCardIds,
                    subscriptionIds);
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
                                Carrier = s.Carrier,
                                TrackingNumber = s.TrackingNumber,
                                TrackingUrl = s.TrackingUrl,
                                Address = MapAddressToDto(s.Address),
                                DateCreatedUtc = s.DateCreated,
                                ShippedDateUtc = s.ShippedDate,
                                ActualDeliveryDateUtc = s.ActualDeliveryDate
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

                var baskets = await db.Baskets.AsNoTracking()
                    .Where(b => b.CustomerId == customer.Id)
                    .OrderByDescending(b => b.DateUpdated)
                    .ToListAsync(ct);

                var basketDtos = baskets.Select(b => new DsarBasketDto
                {
                    Id = b.Id,
                    Currency = b.Currency,
                    SubTotal = b.SubTotal,
                    Tax = b.Tax,
                    Total = b.Total,
                    ItemCount = b.LineItems?.Sum(li => li.Quantity) ?? 0,
                    BillingAddress = b.BillingAddress != null ? MapAddressToDto(b.BillingAddress) : null,
                    ShippingAddress = b.ShippingAddress != null ? MapAddressToDto(b.ShippingAddress) : null,
                    DateCreatedUtc = b.DateCreated,
                    DateUpdatedUtc = b.DateUpdated
                }).ToList();

                var basketIds = baskets.Select(b => b.Id).ToList();

                var abandonedCheckoutEntities = await db.AbandonedCheckouts.AsNoTracking()
                    .Where(a => a.CustomerId == customer.Id ||
                                (a.Email != null && a.Email.ToLower() == normalizedEmail))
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

                var returns = await db.Returns.AsNoTracking()
                    .Where(r => r.CustomerId == customer.Id)
                    .OrderByDescending(r => r.DateRequested)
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
                        DateCompletedUtc = r.DateCompleted
                    })
                    .ToListAsync(ct);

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
                        DateCreatedUtc = s.DateCreated
                    });
                }

                var giftCards = await db.GiftCards.AsNoTracking()
                    .Where(gc => gc.PurchasedByCustomerId == customer.Id ||
                                 gc.IssuedToCustomerId == customer.Id ||
                                 (gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedEmail))
                    .OrderByDescending(gc => gc.DateCreated)
                    .ToListAsync(ct);

                var giftCardDtos = giftCards.Select(gc =>
                {
                    var isRecipient = gc.IssuedToCustomerId == customer.Id ||
                                      string.Equals(gc.RecipientEmail, customer.Email, StringComparison.OrdinalIgnoreCase);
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

                List<DsarOutboundCommunicationDto> communications = [];
                if (parameters.IncludeOperationalLogs)
                {
                    var dsarDraftOrderIds = await db.DraftOrders.AsNoTracking()
                        .Where(d => d.CustomerId == customer.Id ||
                                    (d.CustomerId == null && d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail))
                        .Select(d => d.Id)
                        .ToListAsync(ct);
                    var dsarGiftCardIds = giftCards.Select(gc => gc.Id).ToList();
                    var dsarSubscriptionIds = subscriptions.Select(s => s.Id).ToList();

                    var matchingEmailIds = await GetMatchingOutboundDeliveryIdsAsync(
                        db,
                        customer.Id,
                        invoiceIds,
                        orderIds,
                        shipmentIds,
                        paymentIds,
                        abandonedCheckoutIds,
                        basketIds,
                        normalizedEmail,
                        emailOnly: true,
                        ct,
                        dsarDraftOrderIds,
                        dsarGiftCardIds,
                        dsarSubscriptionIds);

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
                        AcceptsMarketing = customer.AcceptsMarketing,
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
                    OutboundCommunications = communications,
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
            await auditScope.ExecuteWithContextAsync(async db =>
            {
                var entry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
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
        List<(Guid MethodId, string ProviderAlias, string? ProviderCustomerId)> savedMethodsToRevoke;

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
                            new List<(Guid, string, string?)>());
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
                        .Select(m => new { m.Id, m.ProviderAlias, m.ProviderCustomerId })
                        .ToListAsync(ct);

                    return (
                        found,
                        openNumbers,
                        activeSubs.Count(IsActiveSubscriptionStatus),
                        methods.Select(m => (m.Id, m.ProviderAlias, m.ProviderCustomerId)).ToList());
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
            var dateStr = customer.DateAnonymizedUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "an earlier date";
            result.AddErrorMessage($"Customer was already anonymized on {dateStr}.");
            return result;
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

        foreach (var (methodId, providerAlias, providerCustomerId) in savedMethodsToRevoke)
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
                    if (revokeResult.Success)
                    {
                        savedMethodsRevoked++;
                    }
                    else
                    {
                        savedMethodRevocationFailures++;
                        warnings.Add(
                            $"Could not remotely revoke saved payment method {methodId} ({providerAlias}): {string.Join("; ", revokeResult.Messages.Select(m => m.Message))}");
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
        List<Guid> draftIdsToReleaseInventoryHolds = [];
        CustomerErasureResultDto? erasureResult = null;

        // 2. Single atomic EFCoreScope transaction scrubbing all 24 customer-touching tables
        bool txSucceeded;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            txSucceeded = await scope.ExecuteWithContextAsync(async db =>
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

            // Extract any previously merged customer IDs before wiping ExtendedData
            var mergedFromCustomerIds = ExtractMergedFromCustomerIds(trackedCustomer.ExtendedData);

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
            if (remainingMethods.Count > 0)
            {
                db.SavedPaymentMethods.RemoveRange(remainingMethods);
            }

            // (5 & 6) Scrub merchelloAbandonedCheckouts & hard-delete merchelloBaskets
            var abandonedCheckouts = await db.AbandonedCheckouts
                .Where(a => a.CustomerId == trackedCustomer.Id ||
                            (a.Email != null && a.Email.ToLower() == normalizedOriginalEmail))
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
            var normalizedHistoricalEmails = historicalEmails
                .Select(e => e.ToLowerInvariant())
                .Where(e => !string.IsNullOrWhiteSpace(e) && !e.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .ToList();

            List<Guid> orderIds = [];
            List<Guid> shipmentIds = [];
            List<Guid> paymentIds = [];
            List<string> fulfilmentRefs = [];
            var ordersScrubbed = 0;
            var shipmentsScrubbed = 0;
            var paymentsScrubbed = 0;

            foreach (var invoice in invoices)
            {
                CollectInvoiceExternalSystems(invoice, externalChecklist, seenExternalRefs);

                // Scrub BillingAddress IN-PLACE (OwnsOne) — preserve Country, CountryCode, CountyState, and set unique anonEmail for ReportingService
                ScrubOwnedAddressInPlace(invoice.BillingAddress, anonEmail);

                // Scrub ShippingAddress IN-PLACE (OwnsOne) — preserve Country, CountryCode, CountyState
                ScrubOwnedAddressInPlace(invoice.ShippingAddress, emailReplacement: null);

                // Scrub Invoice.PurchaseOrder (may contain personal or company identifiers)
                invoice.PurchaseOrder = null;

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
                        Description = RedactCustomerTokens(note.Description, originalEmail, originalFullName)
                    }).ToList();
                }

                // Scrub PII keys from Invoice.ExtendedData while preserving tax provider & rate metadata
                if (invoice.ExtendedData is { Count: > 0 })
                {
                    var scrubbedExtended = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kvp in invoice.ExtendedData)
                    {
                        if (InvoicePiiExtendedDataKeys.Contains(kvp.Key) ||
                            kvp.Key.StartsWith("Shopify:", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        scrubbedExtended[kvp.Key] = kvp.Value;
                    }

                    invoice.ExtendedData = scrubbedExtended;
                }

                invoice.CancellationReason = RedactCustomerTokens(invoice.CancellationReason, originalEmail, originalFullName);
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
                        order.InternalNotes = RedactCustomerTokens(order.InternalNotes, originalEmail, originalFullName);
                    }

                    order.CancellationReason = RedactCustomerTokens(order.CancellationReason, originalEmail, originalFullName);
                    order.FulfilmentErrorMessage = RedactCustomerTokens(order.FulfilmentErrorMessage, originalEmail, originalFullName);

                    if (!string.IsNullOrWhiteSpace(order.CustomPropertiesJson))
                    {
                        CollectUploadTokens(order.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                        order.CustomPropertiesJson = null;
                    }

                    order.ProtectedExtendedDataJson = null;
                    if (order.ExtendedData is { Count: > 0 })
                    {
                        order.ExtendedData = ScrubPiiExtendedData(order.ExtendedData, historicalEmails, originalFullName);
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
                             (gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedOriginalEmail))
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

            // (14) Scrub merchelloOutboundDeliveries & collect delivery IDs for disk attachment cleanup
            var matchingDeliveryIds = await GetMatchingOutboundDeliveryIdsAsync(
                db,
                trackedCustomer.Id,
                invoiceIds,
                orderIds,
                shipmentIds,
                paymentIds,
                abandonedCheckoutIds,
                basketIdsToDelete.ToList(),
                normalizedOriginalEmail,
                emailOnly: false,
                ct,
                ownedDraftOrderIds,
                giftCardIds,
                subscriptionIds);

            foreach (var mergedEmail in normalizedHistoricalEmails.Where(e => !string.Equals(e, normalizedOriginalEmail, StringComparison.OrdinalIgnoreCase)))
            {
                var extraIds = await GetMatchingOutboundDeliveryIdsAsync(
                    db,
                    trackedCustomer.Id,
                    [],
                    [],
                    [],
                    [],
                    [],
                    [],
                    mergedEmail,
                    emailOnly: false,
                    ct);
                foreach (var id in extraIds)
                {
                    matchingDeliveryIds.Add(id);
                }
            }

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
                delivery.ErrorMessage = RedactCustomerTokens(delivery.ErrorMessage, originalEmail, originalFullName);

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

                    delivery.ExtendedData = cleaned;
                }
            }

            // (15) Delete merchelloProtocolSessions & scrub merchelloProtocolIdempotencyRecords
            var protocolSessionsById = (await db.ProtocolSessions
                    .Where(ps => ps.StateJson.ToLower().Contains(normalizedOriginalEmail))
                    .ToListAsync(ct))
                .ToDictionary(ps => ps.Id);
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

            var protocolSessions = protocolSessionsById.Values.ToList();
            if (protocolSessions.Count > 0)
            {
                db.ProtocolSessions.RemoveRange(protocolSessions);
            }

            var idempotencyRecords = await db.ProtocolIdempotencyRecords
                .Where(r => r.ResponseBody != null && r.ResponseBody.ToLower().Contains(normalizedOriginalEmail))
                .ToListAsync(ct);
            foreach (var rec in idempotencyRecords)
            {
                rec.ResponseBody = RedactedPlaceholder;
            }

            // (16) Scrub merchelloFulfilmentWebhookLogs (filter server-side to avoid full-table tracked loads)
            var matchedFulfilmentLogIds = (await db.FulfilmentWebhookLogs.AsNoTracking()
                    .Where(l => l.Payload != null &&
                                l.Payload != RedactedPlaceholder &&
                                l.Payload.ToLower().Contains(normalizedOriginalEmail))
                    .Select(l => l.Id)
                    .ToListAsync(ct))
                .ToHashSet();

            if (fulfilmentRefs.Count > 0)
            {
                var distinctRefs = fulfilmentRefs
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim().ToLowerInvariant())
                    .Distinct()
                    .ToList();
                foreach (var loweredRef in distinctRefs)
                {
                    var refLogIds = await db.FulfilmentWebhookLogs.AsNoTracking()
                        .Where(l => l.Payload != null &&
                                    l.Payload != RedactedPlaceholder &&
                                    l.Payload.ToLower().Contains(loweredRef))
                        .Select(l => l.Id)
                        .ToListAsync(ct);
                    foreach (var logId in refLogIds)
                    {
                        matchedFulfilmentLogIds.Add(logId);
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

            // (17) Scrub merchelloDataSyncRunRecords & merchelloDataSyncIssues
            var dataSyncRecords = await db.DataSyncRunRecords
                .Where(r => r.EntityKind == "Customer" && r.EntityId == trackedCustomer.Id)
                .ToListAsync(ct);
            foreach (var rec in dataSyncRecords)
            {
                rec.ExternalKey = anonEmail;
            }

            var dataSyncIssues = await db.DataSyncIssues
                .Where(i =>
                    (i.EntityKey != null && i.EntityKey.ToLower().Contains(normalizedOriginalEmail)) ||
                    (i.RawValue != null && i.RawValue.ToLower().Contains(normalizedOriginalEmail)) ||
                    (i.SuggestedValue != null && i.SuggestedValue.ToLower().Contains(normalizedOriginalEmail)))
                .ToListAsync(ct);
            foreach (var issue in dataSyncIssues)
            {
                issue.EntityKey = RedactCustomerTokens(issue.EntityKey, originalEmail, originalFullName);
                issue.RawValue = RedactCustomerTokens(issue.RawValue, originalEmail, originalFullName);
                issue.SuggestedValue = RedactCustomerTokens(issue.SuggestedValue, originalEmail, originalFullName);
            }

            // (18) Scrub merchelloReturns & merchelloReturnLineItems
            var returns = await db.Returns
                .Include(r => r.LineItems)
                .Where(r => r.CustomerId == trackedCustomer.Id)
                .ToListAsync(ct);
            foreach (var ret in returns)
            {
                ret.CustomerNotes = string.Empty;
                ret.StaffNotes = null;
                ret.RejectionReason = null;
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
                    string.Equals(card.RecipientEmail, originalEmail, StringComparison.OrdinalIgnoreCase))
                {
                    card.IssuedToCustomerId = null;
                    card.RecipientEmail = null;
                    card.RecipientName = null;
                    card.PersonalMessage = null;
                }

                card.ExtendedData = [];
                foreach (var tx in card.Transactions ?? [])
                {
                    tx.Description = RedactCustomerTokens(tx.Description, originalEmail, originalFullName);
                }

                card.DateUpdated = anonymizedAtUtc;
            }

            // (20b) Scrub merchelloDraftOrders PII while preserving financial totals, tax jurisdiction, and third-party owners
            foreach (var draft in draftOrders)
            {
                // Cross-customer draft order where another customer owns the draft and erased customer was only shipping recipient:
                // scrub ONLY the recipient shipping address, never cancel or wipe another customer's draft.
                if (draft.CustomerId.HasValue && draft.CustomerId.Value != trackedCustomer.Id)
                {
                    if (!string.IsNullOrWhiteSpace(draft.ShippingAddress.Email) &&
                        normalizedHistoricalEmails.Contains(draft.ShippingAddress.Email.Trim().ToLowerInvariant()))
                    {
                        ScrubOwnedAddressInPlace(draft.ShippingAddress, emailReplacement: null);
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

            // (22) Redact existing customer AuditTrailEntries (including merged source IDs & email mentions) + append 1 zero-PII compliance record
            var allCustomerAuditIds = mergedFromCustomerIds.Append(trackedCustomer.Id).Distinct().ToList();
            var existingAuditEntries = await db.AuditTrailEntries
                .Where(e =>
                    (e.EntityType == "Customer" && allCustomerAuditIds.Contains(e.EntityId)) ||
                    (e.ParentEntityType == "Customer" && e.ParentEntityId.HasValue && allCustomerAuditIds.Contains(e.ParentEntityId.Value)) ||
                    (e.EntityReference != null && e.EntityReference.ToLower().Contains(normalizedOriginalEmail)) ||
                    (e.ActionDescription != null && e.ActionDescription.ToLower().Contains(normalizedOriginalEmail)) ||
                    (e.OldValue != null && e.OldValue.ToLower().Contains(normalizedOriginalEmail)) ||
                    (e.NewValue != null && e.NewValue.ToLower().Contains(normalizedOriginalEmail)) ||
                    (e.ChangesJson != null && e.ChangesJson.ToLower().Contains(normalizedOriginalEmail)))
                .ToListAsync(ct);
            foreach (var entry in existingAuditEntries)
            {
                var isDirectCustomerEntry =
                    (entry.EntityType == "Customer" && allCustomerAuditIds.Contains(entry.EntityId)) ||
                    (entry.ParentEntityType == "Customer" && entry.ParentEntityId.HasValue && allCustomerAuditIds.Contains(entry.ParentEntityId.Value));

                if (isDirectCustomerEntry)
                {
                    entry.EntityReference = anonEmail;
                    entry.OldValue = null;
                    entry.NewValue = null;
                    entry.ChangesJson = null;
                    entry.ActionDescription = GdprRedactedNotePlaceholder;
                    entry.IpAddress = null;
                    entry.UserAgent = null;
                    entry.ExtendedData = [];
                }
                else
                {
                    entry.EntityReference = RedactCustomerTokens(entry.EntityReference, historicalEmails, originalFullName);
                    entry.OldValue = RedactCustomerTokens(entry.OldValue, historicalEmails, originalFullName);
                    entry.NewValue = RedactCustomerTokens(entry.NewValue, historicalEmails, originalFullName);
                    entry.ChangesJson = RedactCustomerTokens(entry.ChangesJson, historicalEmails, originalFullName);
                    entry.ActionDescription = RedactCustomerTokens(entry.ActionDescription, historicalEmails, originalFullName);
                }
            }

            // (23) Redact customer PII tokens from staged MCP action proposals
            var matchingProposals = await db.McpActionProposals
                .Where(p =>
                    (p.Title != null && p.Title.ToLower().Contains(normalizedOriginalEmail)) ||
                    (p.Summary != null && p.Summary.ToLower().Contains(normalizedOriginalEmail)) ||
                    (p.PayloadJson != null && p.PayloadJson.ToLower().Contains(normalizedOriginalEmail)) ||
                    (p.PreviewJson != null && p.PreviewJson.ToLower().Contains(normalizedOriginalEmail)) ||
                    (p.ResultJson != null && p.ResultJson.ToLower().Contains(normalizedOriginalEmail)))
                .ToListAsync(ct);
            foreach (var proposal in matchingProposals)
            {
                proposal.Title = RedactCustomerTokens(proposal.Title, historicalEmails, originalFullName) ?? string.Empty;
                proposal.Summary = RedactCustomerTokens(proposal.Summary, historicalEmails, originalFullName) ?? string.Empty;
                proposal.PayloadJson = RedactCustomerTokens(proposal.PayloadJson, historicalEmails, originalFullName);
                proposal.PreviewJson = RedactCustomerTokens(proposal.PreviewJson, historicalEmails, originalFullName);
                proposal.ResultJson = RedactCustomerTokens(proposal.ResultJson, historicalEmails, originalFullName);
            }

            var complianceAuditEntry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
            {
                EntityType = "Customer",
                EntityId = trackedCustomer.Id,
                EntityReference = anonEmail,
                Action = AuditAction.Deleted,
                ActionDescription = $"Customer PII erased under GDPR. Reason: {RedactCustomerTokens(reason, originalEmail, originalFullName)}",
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

        // 3. Delete disk email attachment folders after DB transaction commits
        var attachmentFoldersDeleted = 0;
        if (emailAttachmentStorageService != null && deliveryIdsForAttachmentCleanup.Count > 0)
        {
            foreach (var deliveryId in deliveryIdsForAttachmentCleanup.Distinct())
            {
                try
                {
                    if (emailAttachmentStorageService.DeleteDeliveryAttachments(deliveryId))
                    {
                        attachmentFoldersDeleted++;
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to delete email attachments for delivery {deliveryId}: {ex.Message}");
                    logger.LogWarning(ex, "Failed to delete email attachments for delivery {DeliveryId} during GDPR erasure", deliveryId);
                }
            }
        }

        erasureResult.AttachmentFoldersDeleted = attachmentFoldersDeleted;

        // 3b. Delete customer-uploaded personalization files referenced on erased orders/line items
        if (customLineItemFileService != null && customUploadTokensToDelete.Count > 0)
        {
            foreach (var uploadToken in customUploadTokensToDelete)
            {
                try
                {
                    await customLineItemFileService.DeleteUploadAsync(uploadToken, ct);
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
                    await draftOrderService.ReleaseInventoryHoldAsync(draftId, ct);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to release inventory hold on cancelled draft order {draftId}: {ex.Message}");
                    logger.LogWarning(ex, "Failed to release inventory hold for draft order {DraftId} during GDPR erasure", draftId);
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
                    erasureResult.LinkedMemberDeleted = await memberPrivacyService.DeleteMemberAsync(originalMemberKey.Value, ct);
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
        await notificationPublisher.PublishAsync(
            new CustomerErasedNotification(
                erasureResult.CustomerId,
                erasureResult.AnonymizedAtUtc,
                erasureResult.AnonymizedBy,
                erasureResult.LinkedMemberDeleted,
                erasureResult.InvoicesPreservedAndScrubbed),
            ct);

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

    private static async Task<HashSet<Guid>> GetMatchingOutboundDeliveryIdsAsync(
        MerchelloDbContext db,
        Guid customerId,
        List<Guid> invoiceIds,
        List<Guid> orderIds,
        List<Guid> shipmentIds,
        List<Guid> paymentIds,
        List<Guid> abandonedCheckoutIds,
        List<Guid> basketIds,
        string normalizedEmail,
        bool emailOnly,
        CancellationToken ct,
        List<Guid>? draftOrderIds = null,
        List<Guid>? giftCardIds = null,
        List<Guid>? subscriptionIds = null)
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

        // Exact email address matches in EmailRecipients (SQL prefilter + exact token match so ann@ never matches joann@)
        if (!string.IsNullOrWhiteSpace(normalizedEmail))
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

            // Exact email address matches in CC/BCC stored inside ExtendedData (for email deliveries)
            var ccBccCandidates = await db.OutboundDeliveries.AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email)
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
                if (ContainsExactEmailAddress(cc, normalizedEmail) || ContainsExactEmailAddress(bcc, normalizedEmail))
                {
                    matchingIds.Add(candidate.Id);
                }
            }
        }

        await AddEntityMatchesAsync(baseQuery, "Invoice", invoiceIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Order", orderIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Shipment", shipmentIds, matchingIds, ct);
        await AddEntityMatchesAsync(baseQuery, "Payment", paymentIds, matchingIds, ct);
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

    private static string? RedactCustomerTokens(string? input, string originalEmail, string originalFullName) =>
        RedactCustomerTokens(input, string.IsNullOrWhiteSpace(originalEmail) ? [] : [originalEmail], originalFullName);

    private static string? RedactCustomerTokens(string? input, IEnumerable<string> emails, string originalFullName)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var output = input;
        foreach (var email in emails)
        {
            if (!string.IsNullOrWhiteSpace(email))
            {
                output = output.Replace(email, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!string.IsNullOrWhiteSpace(originalFullName) && originalFullName.Length >= 3)
        {
            output = output.Replace(originalFullName, RedactedPlaceholder, StringComparison.OrdinalIgnoreCase);
        }

        return output;
    }

    private static Dictionary<string, object> ScrubPiiExtendedData(
        Dictionary<string, object> extendedData,
        IEnumerable<string> emails,
        string originalFullName)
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
                scrubbed[kvp.Key] = RedactCustomerTokens(strVal, emails, originalFullName) ?? string.Empty;
            }
            else
            {
                scrubbed[kvp.Key] = kvp.Value;
            }
        }

        return scrubbed;
    }

    private static List<Guid> ExtractMergedFromCustomerIds(Dictionary<string, object>? extendedData)
    {
        List<Guid> ids = [];
        if (extendedData == null || !extendedData.TryGetValue("MergedFromCustomerIds", out var raw))
        {
            return ids;
        }

        var json = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return ids;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json);
            if (parsed != null)
            {
                foreach (var item in parsed)
                {
                    if (Guid.TryParse(item, out var g))
                    {
                        ids.Add(g);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed history payload
        }

        return ids;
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
