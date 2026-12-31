using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Implements unified Customer Detail profile aggregation, Customers list filter/bulk actions,
/// Segment criteria lookup options, and formula-safe streaming CSV exports.
/// </summary>
public class CustomerProfileService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICustomerService customerService,
    ICustomerSegmentService segmentService,
    ILogger<CustomerProfileService> logger,
    IStoreContext? storeContext = null,
    ICustomerAddressService? customerAddressService = null,
    IStatementService? statementService = null,
    ICustomerMemberPrivacyService? memberPrivacyService = null,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    IGiftCardService? giftCardService = null,
    ILocalityCatalog? localityCatalog = null,
    ICatalogLocalizationService? catalogLocalizationService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IExchangeRateCache? exchangeRateCache = null,
    ICurrencyService? currencyService = null) : ICustomerProfileService
{
    public const int MaxBulkBatchSize = 200;
    public const int MaxCsvExportRows = 100_000;
    private const int SqlInClauseChunkSize = 500;
    private const int CsvExportPageSize = 200;

    /// <inheritdoc />
    public async Task<CustomerDetailDto?> GetCustomerDetailAsync(Guid customerId, CancellationToken ct = default)
    {
        var baseDto = await customerService.GetDtoByIdAsync(customerId, ct);
        if (baseDto == null)
        {
            return null;
        }

        DateTime dateUpdated;
        string? anonymizedBy;
        DateTime? firstOrderDate;
        int cancelledOrderCount;
        List<CustomerMarketingConsentEventDto> consentHistory;
        List<CustomerGiftCardItemDto> giftCards;
        List<(GiftCardType CardType, decimal CurrentBalance, string? CurrencyCode)> activeBalanceCards;
        List<CustomerSubscriptionSummaryDto> subscriptions;
        List<CustomerAbandonedCheckoutSummaryDto> abandonedCheckouts;
        List<CustomerEmailDeliveryDto> emailDeliveries;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (dateUpdated, anonymizedBy, firstOrderDate, cancelledOrderCount, consentHistory,
                giftCards, activeBalanceCards, subscriptions, abandonedCheckouts, emailDeliveries) =
                await scope.ExecuteWithContextAsync(async db =>
            {
                var nowUtc = DateTime.UtcNow;
                var customerMeta = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId)
                    .Select(c => new { c.DateUpdated, c.AnonymizedBy, c.Email, c.IsAnonymized })
                    .FirstOrDefaultAsync(ct);

                var normalizedEmail = !string.IsNullOrWhiteSpace(customerMeta?.Email) && !(customerMeta?.IsAnonymized ?? true)
                    ? customerMeta!.Email.Trim().ToLowerInvariant()
                    : null;

                var invoiceRows = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => i.CustomerId == customerId && !i.IsDeleted)
                    .Select(i => new { i.Id, i.DateCreated, i.IsCancelled })
                    .ToListAsync(ct);

                var activeInvoices = invoiceRows.Where(i => !i.IsCancelled).ToList();
                var firstOrder = activeInvoices.Count > 0 ? activeInvoices.Min(i => i.DateCreated) : (DateTime?)null;
                var cancelledCount = invoiceRows.Count(i => i.IsCancelled);
                var allInvoiceIds = invoiceRows.Select(i => i.Id).ToList();

                // Marketing consent audit entries
                var auditEntries = await db.AuditTrailEntries
                    .AsNoTracking()
                    .Where(e => e.EntityType == "Customer" && e.EntityId == customerId && e.Source == "MarketingConsent")
                    .OrderByDescending(e => e.DateCreated)
                    .Take(100)
                    .ToListAsync(ct);

                var mappedConsent = auditEntries.Select(e =>
                {
                    var ext = e.ExtendedData ?? [];
                    return new CustomerMarketingConsentEventDto
                    {
                        Id = e.Id,
                        DateCreated = e.DateCreated,
                        ActionDescription = e.ActionDescription,
                        PreviousAcceptsMarketing = TryGetBool(ext, "previousAcceptsMarketing"),
                        NewAcceptsMarketing = TryGetBool(ext, "newAcceptsMarketing"),
                        PreviousOptInLevel = TryGetString(ext, "previousOptInLevel"),
                        NewOptInLevel = TryGetString(ext, "newOptInLevel"),
                        ConsentSource = TryGetString(ext, "consentSource"),
                        UserName = e.UserName
                    };
                }).ToList();

                // Gift cards & store credit (always masked codes, never raw Code/PIN).
                // Email fallback ONLY matches unassigned cards (IssuedToCustomerId == null) so another customer's card never leaks.
                var giftCardQuery = db.GiftCards
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, g => g.StoreId);

                var giftCardEntities = await giftCardQuery
                    .Where(g => g.IssuedToCustomerId == customerId ||
                                g.PurchasedByCustomerId == customerId ||
                                (g.IssuedToCustomerId == null && normalizedEmail != null && g.RecipientEmail != null && g.RecipientEmail.ToLower() == normalizedEmail))
                    .OrderByDescending(g => g.DateCreated)
                    .Take(100)
                    .ToListAsync(ct);
                giftCardEntities = giftCardEntities
                    .Where(g => g.IssuedToCustomerId == customerId ||
                                g.PurchasedByCustomerId == customerId ||
                                EmailAddressMatch.IsSame(g.RecipientEmail, normalizedEmail))
                    .ToList();

                var giftCardIds = giftCardEntities.Select(g => g.Id).ToList();
                var mappedGiftCards = giftCardEntities.Select(gc =>
                {
                    var relationship = gc.IssuedToCustomerId == customerId
                        ? "Issued"
                        : gc.PurchasedByCustomerId == customerId
                            ? "Purchased"
                            : "Recipient";
                    var (statusLabel, statusCss) = MapGiftCardStatus(gc.Status);
                    var maskedCode = giftCardService?.MaskCode(gc.Code) ?? GiftCardCodeMask.Mask(gc.Code);

                    return new CustomerGiftCardItemDto
                    {
                        Id = gc.Id,
                        MaskedCode = maskedCode,
                        CardType = gc.CardType,
                        CardTypeLabel = MapGiftCardTypeLabel(gc.CardType),
                        InitialBalance = gc.InitialBalance,
                        CurrentBalance = gc.CurrentBalance,
                        CurrencyCode = gc.CurrencyCode,
                        Status = gc.Status,
                        StatusLabel = statusLabel,
                        StatusCssClass = statusCss,
                        IsReloadable = gc.IsReloadable,
                        ExpirationDate = gc.ExpirationDate,
                        DateCreated = gc.DateCreated,
                        Relationship = relationship
                    };
                }).ToList();

                // Load ALL owned active, non-expired cards for accurate balance totals (not truncated to 100).
                // Filter CurrentBalance > 0m in memory to avoid SQLite decimal comparison issues under MiniProfiler.
                var rawOwnedActiveBalances = await giftCardQuery
                    .Where(gc => gc.Status == GiftCardStatus.Active &&
                                 (gc.ExpirationDate == null || gc.ExpirationDate > nowUtc) &&
                                 (gc.IssuedToCustomerId == customerId ||
                                  (gc.IssuedToCustomerId == null && normalizedEmail != null && gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedEmail)))
                    .Select(gc => new { gc.CardType, gc.CurrentBalance, gc.CurrencyCode, gc.IssuedToCustomerId, gc.RecipientEmail })
                    .ToListAsync(ct);

                var ownedActiveBalanceRows = rawOwnedActiveBalances
                    .Where(gc => gc.CurrentBalance > 0m &&
                                 (gc.IssuedToCustomerId == customerId || EmailAddressMatch.IsSame(gc.RecipientEmail, normalizedEmail)))
                    .Select(gc => (gc.CardType, gc.CurrentBalance, (string?)gc.CurrencyCode))
                    .ToList();

                // Subscriptions
                var subscriptionEntities = await db.Subscriptions
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .Where(s => s.CustomerId == customerId)
                    .OrderByDescending(s => s.DateCreated)
                    .Take(100)
                    .ToListAsync(ct);

                var subscriptionIds = subscriptionEntities.Select(s => s.Id).ToList();
                var mappedSubscriptions = subscriptionEntities.Select(s =>
                {
                    var (statusLabel, statusCss) = MapSubscriptionStatus(s.Status, s.IsPaused);
                    return new CustomerSubscriptionSummaryDto
                    {
                        Id = s.Id,
                        ProductId = s.ProductId,
                        PlanName = s.PlanName,
                        Status = s.Status,
                        StatusLabel = statusLabel,
                        StatusCssClass = statusCss,
                        Amount = s.Amount,
                        CurrencyCode = s.CurrencyCode,
                        BillingInterval = s.BillingInterval,
                        BillingIntervalCount = s.BillingIntervalCount,
                        Quantity = s.Quantity,
                        NextBillingDate = s.NextBillingDate,
                        CurrentPeriodEnd = s.CurrentPeriodEnd,
                        IsPaused = s.IsPaused,
                        CancelAtPeriodEnd = s.CancelAtPeriodEnd,
                        PaymentProviderAlias = s.PaymentProviderAlias,
                        DateCreated = s.DateCreated
                    };
                }).ToList();

                // Abandoned checkouts (email fallback only for unassigned guest checkouts)
                var abandonedEntities = await db.AbandonedCheckouts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, a => a.StoreId)
                    .Where(a => a.CustomerId == customerId ||
                                (a.CustomerId == null && normalizedEmail != null && a.Email != null && a.Email.ToLower() == normalizedEmail))
                    .WithoutOptOutRecords()
                    .OrderByDescending(a => a.LastActivityUtc)
                    .Take(50)
                    .ToListAsync(ct);

                var abandonedIds = abandonedEntities.Select(a => a.Id).ToList();
                var mappedAbandoned = abandonedEntities.Select(a =>
                {
                    var (statusLabel, statusCss) = MapAbandonedStatus(a.Status);
                    return new CustomerAbandonedCheckoutSummaryDto
                    {
                        Id = a.Id,
                        Status = a.Status,
                        StatusLabel = statusLabel,
                        StatusCssClass = statusCss,
                        BasketTotal = a.BasketTotal,
                        CurrencyCode = a.CurrencyCode,
                        CurrencySymbol = a.CurrencySymbol,
                        ItemCount = a.ItemCount,
                        RecoveryEmailsSent = a.RecoveryEmailsSent,
                        LastRecoveryEmailSentUtc = a.LastRecoveryEmailSentUtc,
                        DateAbandoned = a.DateAbandoned,
                        DateRecovered = a.DateRecovered,
                        DateConverted = a.DateConverted,
                        LastActivityUtc = a.LastActivityUtc,
                        RecoveredInvoiceId = a.RecoveredInvoiceId,
                        IsUnsubscribed = a.IsUnsubscribed
                    };
                }).ToList();

                // Outbound email deliveries related to this customer or their entities
                var orderIds = new List<Guid>();
                var paymentIds = new List<Guid>();
                var returnIds = new List<Guid>();
                foreach (var chunk in allInvoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    orderIds.AddRange(await db.Orders.AsNoTracking().Where(o => chunkIds.Contains(o.InvoiceId)).Select(o => o.Id).ToListAsync(ct));
                    paymentIds.AddRange(await db.Payments.AsNoTracking().Where(p => chunkIds.Contains(p.InvoiceId)).Select(p => p.Id).ToListAsync(ct));
                    returnIds.AddRange(await db.Returns.AsNoTracking().Where(r => chunkIds.Contains(r.InvoiceId)).Select(r => r.Id).ToListAsync(ct));
                }

                var shipmentIds = new List<Guid>();
                foreach (var chunk in orderIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    shipmentIds.AddRange(await db.Shipments.AsNoTracking().Where(s => chunkIds.Contains(s.OrderId)).Select(s => s.Id).ToListAsync(ct));
                }

                var draftOrderIds = await db.DraftOrders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.CustomerId == customerId ||
                                (d.CustomerId == null && normalizedEmail != null && d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail))
                    .Select(d => d.Id)
                    .ToListAsync(ct);

                var deliveriesById = new Dictionary<Guid, OutboundDelivery>();
                var baseEmailDeliveries = db.OutboundDeliveries
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.DeliveryType == OutboundDeliveryType.Email);

                async Task CollectDeliveriesByEntityAsync(string entityType, IEnumerable<Guid> entityIds)
                {
                    var idList = entityIds.Distinct().ToList();
                    if (idList.Count == 0) return;

                    foreach (var chunk in idList.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await baseEmailDeliveries
                            .Where(d => d.EntityType == entityType && d.EntityId.HasValue && chunkIds.Contains(d.EntityId.Value))
                            .OrderByDescending(d => d.DateCreated)
                            .Take(100)
                            .ToListAsync(ct);

                        foreach (var item in batch)
                        {
                            deliveriesById[item.Id] = item;
                        }
                    }
                }

                await CollectDeliveriesByEntityAsync("Customer", [customerId]);
                await CollectDeliveriesByEntityAsync("Invoice", allInvoiceIds);
                await CollectDeliveriesByEntityAsync("Order", orderIds);
                await CollectDeliveriesByEntityAsync("Shipment", shipmentIds);
                await CollectDeliveriesByEntityAsync("Payment", paymentIds);
                await CollectDeliveriesByEntityAsync("Return", returnIds);
                await CollectDeliveriesByEntityAsync("Subscription", subscriptionIds);
                await CollectDeliveriesByEntityAsync("AbandonedCheckout", abandonedIds);
                await CollectDeliveriesByEntityAsync("GiftCard", giftCardIds);
                await CollectDeliveriesByEntityAsync("DraftOrder", draftOrderIds);

                if (normalizedEmail != null)
                {
                    // Prioritize index-friendly exact recipient match before scanning multi-recipient rows
                    var exactRecipientDeliveries = await baseEmailDeliveries
                        .Where(d => d.EmailRecipients != null && d.EmailRecipients.ToLower() == normalizedEmail)
                        .OrderByDescending(d => d.DateCreated)
                        .Take(100)
                        .ToListAsync(ct);

                    foreach (var item in exactRecipientDeliveries)
                    {
                        deliveriesById[item.Id] = item;
                    }

                    var multiRecipientCandidates = await baseEmailDeliveries
                        .Where(d => d.EmailRecipients != null &&
                                    (d.EmailRecipients.Contains(",") || d.EmailRecipients.Contains(";")) &&
                                    d.EmailRecipients.ToLower().Contains(normalizedEmail))
                        .OrderByDescending(d => d.DateCreated)
                        .Take(100)
                        .ToListAsync(ct);

                    foreach (var candidate in multiRecipientCandidates)
                    {
                        if (CustomerPrivacyService.ContainsExactEmailAddress(candidate.EmailRecipients, normalizedEmail))
                        {
                            deliveriesById[candidate.Id] = candidate;
                        }
                    }
                }

                var mappedEmails = deliveriesById.Values
                    .OrderByDescending(d => d.DateCreated)
                    .Take(100)
                    .Select(d =>
                    {
                        var (statusLabel, statusCss) = MapDeliveryStatus(d.Status);
                        return new CustomerEmailDeliveryDto
                        {
                            Id = d.Id,
                            Topic = d.Topic,
                            EntityType = d.EntityType,
                            EntityId = d.EntityId,
                            EmailRecipients = d.EmailRecipients,
                            EmailSubject = d.EmailSubject,
                            Status = d.Status,
                            StatusLabel = statusLabel,
                            StatusCssClass = statusCss,
                            ErrorMessage = d.ErrorMessage,
                            AttemptNumber = d.AttemptNumber,
                            DateCreated = d.DateCreated,
                            DateSent = d.DateSent,
                            DateCompleted = d.DateCompleted
                        };
                    })
                    .ToList();

                return (
                    customerMeta?.DateUpdated ?? baseDto.DateCreated,
                    customerMeta?.AnonymizedBy,
                    firstOrder,
                    cancelledCount,
                    mappedConsent,
                    mappedGiftCards,
                    ownedActiveBalanceRows,
                    mappedSubscriptions,
                    mappedAbandoned,
                    mappedEmails);
            });
            scope.Complete();
        }

        // Convert active store credit & gift card balances to the store reporting currency
        var (totalStoreCreditBalance, totalGiftCardBalance) = await ComputeConvertedCardBalancesAsync(
            activeBalanceCards,
            baseDto.CurrencyCode,
            ct);

        // Resolve cross-service associations outside our EF Core scope to avoid nested scopes on SQLite
        List<CustomerSavedPaymentMethodDto> savedPaymentMethods = [];
        if (savedPaymentMethodService != null)
        {
            var paymentMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customerId, ct);
            savedPaymentMethods = paymentMethods.Select(pm => new CustomerSavedPaymentMethodDto
            {
                Id = pm.Id,
                ProviderAlias = pm.ProviderAlias,
                MethodType = pm.MethodType,
                MethodTypeLabel = FormatSavedPaymentMethodType(pm.MethodType),
                CardBrand = pm.CardBrand,
                Last4 = pm.Last4,
                ExpiryMonth = pm.ExpiryMonth,
                ExpiryYear = pm.ExpiryYear,
                DisplayLabel = pm.DisplayLabel,
                BillingName = pm.BillingName,
                BillingEmail = pm.BillingEmail,
                IsDefault = pm.IsDefault,
                IsVerified = pm.IsVerified,
                DateCreated = pm.DateCreated,
                DateLastUsed = pm.DateLastUsed
            }).ToList();
        }
        var addresses = customerAddressService != null
            ? await customerAddressService.GetByCustomerIdAsync(customerId, ct)
            : [];

        List<CustomerSegmentBadgeDto> segments = [];
        if (!baseDto.IsAnonymized)
        {
            var segmentIds = await segmentService.GetCustomerSegmentIdsAsync(customerId, ct);
            if (segmentIds.Count > 0)
            {
                var segEntities = await segmentService.GetByIdsAsync(segmentIds, ct);
                segments = segEntities
                    .Where(s => s.IsActive)
                    .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(s => new CustomerSegmentBadgeDto
                    {
                        Id = s.Id,
                        Name = s.Name,
                        SegmentType = s.SegmentType
                    })
                    .ToList();
            }
        }

        OutstandingBalanceDto? outstandingBalance = null;
        if (statementService != null && (baseDto.HasAccountTerms || baseDto.OrderCount > 0))
        {
            try
            {
                outstandingBalance = await statementService.GetOutstandingBalanceAsync(customerId, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load outstanding balance for customer {CustomerId}.", customerId);
            }
        }

        CustomerMemberAccountSummaryDto? linkedMember = null;
        if (memberPrivacyService != null && baseDto.MemberKey.HasValue)
        {
            try
            {
                linkedMember = await memberPrivacyService.GetMemberSummaryAsync(baseDto.MemberKey.Value, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load Umbraco member summary for customer {CustomerId}.", customerId);
            }
        }

        return new CustomerDetailDto
        {
            Id = baseDto.Id,
            Email = baseDto.Email,
            FirstName = baseDto.FirstName,
            LastName = baseDto.LastName,
            Phone = baseDto.Phone,
            Notes = baseDto.Notes,
            TaxExempt = baseDto.TaxExempt,
            TaxExemptionNumber = baseDto.TaxExemptionNumber,
            PreferredCulture = baseDto.PreferredCulture,
            MemberKey = baseDto.MemberKey,
            DateCreated = baseDto.DateCreated,
            DateUpdated = dateUpdated,
            OrderCount = baseDto.OrderCount,
            TotalSpend = baseDto.TotalSpend,
            AverageOrderValue = baseDto.AverageOrderValue,
            CurrencyCode = baseDto.CurrencyCode,
            FirstOrderDate = firstOrderDate,
            LastOrderDate = baseDto.LastOrderDate,
            CancelledOrderCount = cancelledOrderCount,
            CountryCode = baseDto.CountryCode,
            Country = baseDto.Country,
            TownCity = baseDto.TownCity,
            Tags = baseDto.Tags,
            IsFlagged = baseDto.IsFlagged,
            AcceptsMarketing = baseDto.AcceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = baseDto.AcceptsMarketingUpdatedAtUtc,
            MarketingConsentSource = baseDto.MarketingConsentSource,
            MarketingOptInLevel = baseDto.MarketingOptInLevel,
            HasAccountTerms = baseDto.HasAccountTerms,
            PaymentTermsDays = baseDto.PaymentTermsDays,
            CreditLimit = baseDto.CreditLimit,
            IsAnonymized = baseDto.IsAnonymized,
            DateAnonymizedUtc = baseDto.DateAnonymizedUtc,
            AccountActivationInviteSentAtUtc = baseDto.AccountActivationInviteSentAtUtc,
            AccountActivatedAtUtc = baseDto.AccountActivatedAtUtc,
            AnonymizedBy = anonymizedBy,
            TotalStoreCreditBalance = totalStoreCreditBalance,
            TotalGiftCardBalance = totalGiftCardBalance,
            LinkedMember = linkedMember,
            OutstandingBalance = outstandingBalance,
            Segments = segments,
            Addresses = addresses,
            MarketingConsentHistory = consentHistory,
            SavedPaymentMethods = savedPaymentMethods,
            GiftCards = giftCards,
            Subscriptions = subscriptions,
            AbandonedCheckouts = abandonedCheckouts,
            EmailDeliveries = emailDeliveries
        };
    }

    /// <inheritdoc />
    public async Task<CustomerFilterOptionsDto> GetCustomerFilterOptionsAsync(CancellationToken ct = default)
    {
        var tags = await customerService.GetAllUniqueTagsAsync(ct);
        var allSegments = await segmentService.GetAllAsync(ct);
        var activeSegments = allSegments
            .Where(s => s.IsActive)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new CustomerSegmentBadgeDto
            {
                Id = s.Id,
                Name = s.Name,
                SegmentType = s.SegmentType
            })
            .ToList();

        HashSet<string> usedCountryCodes;
        Dictionary<string, string> fallbackCountryNames;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (usedCountryCodes, fallbackCountryNames) = await scope.ExecuteWithContextAsync(async db =>
            {
                var invCountries = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled)
                    .Select(i => new
                    {
                        i.BillingAddress.CountryCode,
                        i.BillingAddress.Country,
                        ShippingCode = i.ShippingAddress.CountryCode,
                        ShippingCountry = i.ShippingAddress.Country
                    })
                    .Distinct()
                    .ToListAsync(ct);

                var addrCountries = await db.CustomerAddresses
                    .AsNoTracking()
                    .Select(a => new { a.CountryCode, a.Country })
                    .Distinct()
                    .ToListAsync(ct);

                var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                void Register(string? code, string? name)
                {
                    if (string.IsNullOrWhiteSpace(code)) return;
                    var norm = code.Trim().ToUpperInvariant();
                    codes.Add(norm);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.TryAdd(norm, name.Trim());
                    }
                }

                foreach (var row in invCountries)
                {
                    Register(row.CountryCode, row.Country);
                    Register(row.ShippingCode, row.ShippingCountry);
                }

                foreach (var row in addrCountries)
                {
                    Register(row.CountryCode, row.Country);
                }

                return (codes, names);
            });
            scope.Complete();
        }

        Dictionary<string, string> catalogNames = new(StringComparer.OrdinalIgnoreCase);
        if (localityCatalog != null)
        {
            var catalog = await localityCatalog.GetStoreCountriesAsync(ct);
            foreach (var c in catalog)
            {
                if (!string.IsNullOrWhiteSpace(c.Code))
                {
                    catalogNames[c.Code.Trim().ToUpperInvariant()] = c.Name;
                }
            }
        }

        var countries = usedCountryCodes
            .Select(code =>
            {
                var label = catalogNames.TryGetValue(code, out var cn)
                    ? cn
                    : (fallbackCountryNames.TryGetValue(code, out var fn) ? fn : code);
                return new SegmentLookupOptionDto
                {
                    Value = code,
                    Label = $"{label} ({code})"
                };
            })
            .OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CustomerFilterOptionsDto
        {
            Tags = tags,
            Countries = countries,
            Segments = activeSegments
        };
    }

    /// <inheritdoc />
    public async Task<SegmentCriteriaOptionsDto> GetSegmentCriteriaOptionsAsync(CancellationToken ct = default)
    {
        var tags = await customerService.GetAllUniqueTagsAsync(ct);

        List<SegmentLookupOptionDto> countries = [];
        if (localityCatalog != null)
        {
            var allCountries = await localityCatalog.GetStoreCountriesAsync(ct);
            countries = allCountries
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new SegmentLookupOptionDto
                {
                    Value = c.Code.Trim().ToUpperInvariant(),
                    Label = $"{c.Name} ({c.Code.Trim().ToUpperInvariant()})"
                })
                .ToList();
        }

        List<SegmentLookupOptionDto> collections;
        List<string> dbCurrencies;
        List<string> dbChannels;
        List<string> dbCultures;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (collections, dbCurrencies, dbChannels, dbCultures) = await scope.ExecuteWithContextAsync(async db =>
            {
                var cols = await db.ProductCollections
                    .AsNoTracking()
                    .OrderBy(c => c.Name)
                    .Select(c => new SegmentLookupOptionDto
                    {
                        Value = c.Id.ToString("D"),
                        Label = c.Name ?? "Collection"
                    })
                    .ToListAsync(ct);

                var invoices = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled);

                var currencies = await invoices
                    .Where(i => i.CurrencyCode != null && i.CurrencyCode != "")
                    .Select(i => i.CurrencyCode)
                    .Distinct()
                    .ToListAsync(ct);

                var channels = await invoices
                    .Where(i => i.Channel != null && i.Channel != "")
                    .Select(i => i.Channel)
                    .Distinct()
                    .ToListAsync(ct);

                var cultures = await db.Customers
                    .AsNoTracking()
                    .Where(c => !c.IsAnonymized && c.PreferredCulture != null && c.PreferredCulture != "")
                    .Select(c => c.PreferredCulture!)
                    .Distinct()
                    .ToListAsync(ct);

                return (cols, currencies, channels, cultures);
            });
            scope.Complete();
        }

        // Merge store currency
        var currencySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                currencySet.Add(runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant());
            }
        }
        foreach (var cur in dbCurrencies.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            currencySet.Add(cur.Trim().ToUpperInvariant());
        }

        // Merge standard + observed channels
        var channelSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Online Store",
            "Draft Order",
            "POS"
        };
        foreach (var ch in dbChannels.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            channelSet.Add(ch.Trim());
        }

        // Merge Umbraco configured languages + observed customer cultures
        var cultureMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (catalogLocalizationService != null)
        {
            try
            {
                var overview = await catalogLocalizationService.GetConfiguredLanguagesAsync(ct);
                foreach (var lang in overview.Languages)
                {
                    if (!string.IsNullOrWhiteSpace(lang.IsoCode))
                    {
                        var label = !string.IsNullOrWhiteSpace(lang.CultureName)
                            ? $"{lang.CultureName} ({lang.IsoCode})"
                            : lang.IsoCode;
                        cultureMap.TryAdd(lang.IsoCode.Trim(), label);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load configured Umbraco languages for segment criteria options.");
            }
        }

        foreach (var cul in dbCultures.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            cultureMap.TryAdd(cul.Trim(), cul.Trim());
        }

        return new SegmentCriteriaOptionsDto
        {
            Countries = countries,
            Tags = tags,
            Collections = collections,
            Currencies = currencySet.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(),
            Channels = channelSet.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(),
            Cultures = cultureMap
                .OrderBy(kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new SegmentLookupOptionDto { Value = kvp.Key, Label = kvp.Value })
                .ToList()
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkCustomerActionResultDto>> BulkUpdateTagsAsync(
        BulkUpdateCustomerTagsParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkCustomerActionResultDto>();
        var distinctIds = parameters.CustomerIds.Where(id => id != Guid.Empty).Distinct().ToList();

        if (distinctIds.Count == 0)
        {
            result.AddErrorMessage("At least one customer ID is required.");
            return result;
        }

        if (distinctIds.Count > MaxBulkBatchSize)
        {
            result.AddErrorMessage($"Bulk tag updates are limited to {MaxBulkBatchSize} customers per request.");
            return result;
        }

        var addTags = (parameters.AddTags ?? [])
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var removeTags = (parameters.RemoveTags ?? [])
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (addTags.Count == 0 && removeTags.Count == 0)
        {
            result.AddErrorMessage("Specify at least one tag to add or remove.");
            return result;
        }

        // Read target customers first so CustomerSavingNotification runs outside our write transaction
        List<Customer> existingCustomers;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existingCustomers = await readScope.ExecuteWithContextAsync(async db =>
                await db.Customers
                    .AsNoTracking()
                    .Where(c => distinctIds.Contains(c.Id))
                    .ToListAsync(ct));
            readScope.Complete();
        }

        var foundById = existingCustomers.ToDictionary(c => c.Id);
        var skipped = 0;
        var failed = 0;
        List<string> errors = [];
        Dictionary<Guid, List<string>> approvedTagsByCustomerId = [];

        foreach (var id in distinctIds)
        {
            if (!foundById.TryGetValue(id, out var customer))
            {
                failed++;
                errors.Add($"Customer {id} was not found.");
                continue;
            }

            if (customer.IsAnonymized)
            {
                skipped++;
                continue;
            }

            var currentTags = customer.Tags;
            var updatedTags = currentTags
                .Where(t => !removeTags.Contains(t))
                .ToList();

            foreach (var tag in addTags)
            {
                if (!updatedTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    updatedTags.Add(tag);
                }
            }

            var unchanged = currentTags.Count == updatedTags.Count &&
                            currentTags.All(t => updatedTags.Contains(t, StringComparer.OrdinalIgnoreCase));
            if (unchanged)
            {
                skipped++;
                continue;
            }

            customer.SetTags(updatedTags);

            if (notificationPublisher != null)
            {
                var savingNotification = new CustomerSavingNotification(customer);
                if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
                {
                    failed++;
                    errors.Add(savingNotification.CancelReason ?? $"Tag update cancelled for customer {customer.Email}.");
                    continue;
                }
            }

            approvedTagsByCustomerId[id] = customer.Tags;
        }

        List<Customer> savedCustomers = [];
        if (approvedTagsByCustomerId.Count > 0)
        {
            var approvedIds = approvedTagsByCustomerId.Keys.ToList();
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                savedCustomers = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var toUpdate = await db.Customers
                        .Where(c => approvedIds.Contains(c.Id) && !c.IsAnonymized)
                        .ToListAsync(ct);

                    var now = DateTime.UtcNow;
                    foreach (var customer in toUpdate)
                    {
                        if (approvedTagsByCustomerId.TryGetValue(customer.Id, out var finalTags))
                        {
                            customer.SetTags(finalTags);
                            customer.DateUpdated = now;
                        }
                    }

                    if (toUpdate.Count > 0)
                    {
                        await db.SaveChangesAsync(ct);
                    }

                    return toUpdate;
                }, ct);
                scope.Complete();
            }

            if (notificationPublisher != null)
            {
                foreach (var saved in savedCustomers)
                {
                    await notificationPublisher.PublishAsync(new CustomerSavedNotification(saved), CancellationToken.None);
                }
            }
        }

        result.ResultObject = new BulkCustomerActionResultDto
        {
            TotalRequested = distinctIds.Count,
            SucceededCount = savedCustomers.Count,
            SkippedCount = skipped + Math.Max(0, approvedTagsByCustomerId.Count - savedCustomers.Count),
            FailedCount = failed,
            Errors = errors
        };
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkCustomerActionResultDto>> BulkUpdateSegmentMembershipAsync(
        BulkUpdateCustomerSegmentsParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkCustomerActionResultDto>();
        var distinctIds = parameters.CustomerIds.Where(id => id != Guid.Empty).Distinct().ToList();

        if (distinctIds.Count == 0)
        {
            result.AddErrorMessage("At least one customer ID is required.");
            return result;
        }

        if (distinctIds.Count > MaxBulkBatchSize)
        {
            result.AddErrorMessage($"Bulk segment updates are limited to {MaxBulkBatchSize} customers per request.");
            return result;
        }

        if (parameters.SegmentId == Guid.Empty)
        {
            result.AddErrorMessage("A target manual segment is required.");
            return result;
        }

        var segment = await segmentService.GetByIdAsync(parameters.SegmentId, ct);
        if (segment == null)
        {
            result.AddErrorMessage("Segment not found.");
            return result;
        }

        if (segment.SegmentType != CustomerSegmentType.Manual)
        {
            result.AddErrorMessage("Customers can only be bulk-added or removed from Manual segments.");
            return result;
        }

        // Filter valid non-anonymized customer IDs when adding
        List<Guid> validIds;
        var skipped = 0;
        var failed = 0;
        List<string> errors = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var (foundRows, existingMemberIds) = await scope.ExecuteWithContextAsync(async db =>
            {
                var custRows = await db.Customers
                    .AsNoTracking()
                    .Where(c => distinctIds.Contains(c.Id))
                    .Select(c => new { c.Id, c.IsAnonymized })
                    .ToListAsync(ct);

                var memberIds = await db.CustomerSegmentMembers
                    .AsNoTracking()
                    .Where(m => m.SegmentId == parameters.SegmentId && distinctIds.Contains(m.CustomerId))
                    .Select(m => m.CustomerId)
                    .ToListAsync(ct);

                return (custRows, memberIds.ToHashSet());
            });
            scope.Complete();

            var lookup = foundRows.ToDictionary(r => r.Id);
            validIds = [];
            foreach (var id in distinctIds)
            {
                if (!lookup.TryGetValue(id, out var row))
                {
                    failed++;
                    errors.Add($"Customer {id} was not found.");
                    continue;
                }

                if (!parameters.Remove && row.IsAnonymized)
                {
                    skipped++;
                    continue;
                }

                // Skip no-op membership transitions so SucceededCount vs SkippedCount reflects actual changes
                if (!parameters.Remove && existingMemberIds.Contains(id))
                {
                    skipped++;
                    continue;
                }

                if (parameters.Remove && !existingMemberIds.Contains(id))
                {
                    skipped++;
                    continue;
                }

                validIds.Add(id);
            }
        }

        var succeeded = 0;
        if (validIds.Count > 0)
        {
            var opResult = parameters.Remove
                ? await segmentService.RemoveMembersAsync(parameters.SegmentId, validIds, ct)
                : await segmentService.AddMembersAsync(new AddSegmentMembersParameters
                {
                    SegmentId = parameters.SegmentId,
                    CustomerIds = validIds,
                    AddedBy = parameters.ActorUserId,
                    Notes = parameters.Notes
                }, ct);

            if (!opResult.Success)
            {
                foreach (var msg in opResult.Messages)
                {
                    result.AddErrorMessage(msg.Message ?? "Bulk segment update failed.");
                }
                return result;
            }

            succeeded = validIds.Count;
        }

        result.ResultObject = new BulkCustomerActionResultDto
        {
            TotalRequested = distinctIds.Count,
            SucceededCount = succeeded,
            SkippedCount = skipped,
            FailedCount = failed,
            Errors = errors
        };
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> RevokeSavedPaymentMethodAsync(
        Guid customerId,
        Guid savedPaymentMethodId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (savedPaymentMethodService == null)
        {
            result.AddErrorMessage("Saved payment method service is unavailable.");
            return result;
        }

        var visibleMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customerId, ct);
        var method = visibleMethods.FirstOrDefault(m => m.Id == savedPaymentMethodId);
        if (method == null || method.CustomerId != customerId)
        {
            result.AddErrorMessage("Saved payment method not found.");
            return result;
        }

        return await savedPaymentMethodService.DeleteAsync(savedPaymentMethodId, ct);
    }

    /// <inheritdoc />
    public async Task WriteCustomersCsvExportAsync(
        CustomerExportParameters parameters,
        Stream outputStream,
        CancellationToken ct = default)
    {
        await using var writer = new StreamWriter(
            outputStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16384,
            leaveOpen: true);

        await WriteCustomerCsvHeaderAsync(writer, ct);

        List<Guid> targetIds;
        if (parameters.CustomerIds is { Count: > 0 })
        {
            targetIds = parameters.CustomerIds
                .Where(id => id != Guid.Empty)
                .Distinct()
                .Take(MaxCsvExportRows)
                .ToList();
        }
        else
        {
            targetIds = await customerService.GetFilteredCustomerIdsAsync(
                parameters.Query,
                MaxCsvExportRows,
                ct);
        }

        foreach (var chunk in targetIds.Chunk(CsvExportPageSize))
        {
            ct.ThrowIfCancellationRequested();
            var chunkIds = chunk.ToList();
            var dtos = await customerService.GetDtosByIdsAsync(chunkIds, ct);
            var byId = dtos.ToDictionary(d => d.Id);
            foreach (var id in chunkIds)
            {
                if (byId.TryGetValue(id, out var dto) &&
                    (parameters.Query.IncludeAnonymized || !dto.IsAnonymized))
                {
                    await WriteCustomerCsvRowAsync(writer, dto, ct);
                }
            }
        }

        await writer.FlushAsync(ct);
    }

    /// <summary>
    /// Builds a formula-safe download filename for a segment CSV export.
    /// </summary>
    public static string BuildSegmentExportFileName(string? segmentName)
    {
        var rawSlug = Regex.Replace(segmentName ?? "segment", @"[^A-Za-z0-9]+", "-").Trim('-').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(rawSlug))
        {
            rawSlug = "segment";
        }
        return CsvSanitizer.SanitizeFileName($"merchello-segment-{rawSlug}-{DateTime.UtcNow:yyyy-MM-dd}.csv");
    }

    /// <inheritdoc />
    public async Task<(bool Found, string SafeFileName)> WriteSegmentCsvExportAsync(
        Guid segmentId,
        Stream outputStream,
        CancellationToken ct = default)
    {
        var segment = await segmentService.GetByIdAsync(segmentId, ct);
        if (segment == null)
        {
            return (false, string.Empty);
        }

        var safeFileName = BuildSegmentExportFileName(segment.Name);
        await WriteSegmentCsvExportAsync(segment, outputStream, ct);
        return (true, safeFileName);
    }

    /// <inheritdoc />
    public async Task WriteSegmentCsvExportAsync(
        CustomerSegment segment,
        Stream outputStream,
        CancellationToken ct = default)
    {
        var customerIds = await segmentService.GetAllMatchingCustomerIdsAsync(segment.Id, ct);

        await using var writer = new StreamWriter(
            outputStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16384,
            leaveOpen: true);

        await WriteCustomerCsvHeaderAsync(writer, ct);

        foreach (var chunk in customerIds.Take(MaxCsvExportRows).Chunk(CsvExportPageSize))
        {
            ct.ThrowIfCancellationRequested();
            var chunkIds = chunk.ToList();
            var dtos = await customerService.GetDtosByIdsAsync(chunkIds, ct);
            var byId = dtos.ToDictionary(d => d.Id);
            foreach (var id in chunkIds)
            {
                if (byId.TryGetValue(id, out var dto) && !dto.IsAnonymized)
                {
                    await WriteCustomerCsvRowAsync(writer, dto, ct);
                }
            }
        }

        await writer.FlushAsync(ct);
    }

    private static async Task WriteCustomerCsvHeaderAsync(StreamWriter writer, CancellationToken ct)
    {
        string[] headers =
        [
            "CustomerId",
            "Email",
            "FirstName",
            "LastName",
            "Phone",
            "CountryCode",
            "Country",
            "City",
            "OrderCount",
            "TotalSpend",
            "AverageOrderValue",
            "CurrencyCode",
            "LastOrderDateUtc",
            "AcceptsMarketing",
            "MarketingOptInLevel",
            "MarketingConsentSource",
            "MarketingConsentUpdatedAtUtc",
            "Tags",
            "TaxExempt",
            "HasAccountTerms",
            "PaymentTermsDays",
            "CreditLimit",
            "IsFlagged",
            "PreferredCulture",
            "IsRegisteredMember",
            "DateCreatedUtc"
        ];

        await writer.WriteLineAsync(string.Join(",", headers.Select(CsvSanitizer.EscapeCsvField)).AsMemory(), ct);
    }

    private async Task WriteCustomerCsvRowAsync(StreamWriter writer, CustomerListItemDto c, CancellationToken ct)
    {
        var decimalPlaces = !string.IsNullOrWhiteSpace(c.CurrencyCode) && currencyService != null
            ? currencyService.GetDecimalPlaces(c.CurrencyCode)
            : 2;
        var moneyFormat = $"F{decimalPlaces}";

        var fields = new[]
        {
            CsvSanitizer.EscapeCsvField(c.Id.ToString("D")),
            CsvSanitizer.EscapeCsvField(c.Email),
            CsvSanitizer.EscapeCsvField(c.FirstName),
            CsvSanitizer.EscapeCsvField(c.LastName),
            CsvSanitizer.EscapeCsvField(c.Phone),
            CsvSanitizer.EscapeCsvField(c.CountryCode),
            CsvSanitizer.EscapeCsvField(c.Country),
            CsvSanitizer.EscapeCsvField(c.TownCity),
            c.OrderCount.ToString(CultureInfo.InvariantCulture),
            c.TotalSpend.ToString(moneyFormat, CultureInfo.InvariantCulture),
            c.AverageOrderValue.ToString(moneyFormat, CultureInfo.InvariantCulture),
            CsvSanitizer.EscapeCsvField(c.CurrencyCode),
            c.LastOrderDate.HasValue ? c.LastOrderDate.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : string.Empty,
            c.AcceptsMarketing ? "true" : "false",
            CsvSanitizer.EscapeCsvField(c.MarketingOptInLevel.ToString()),
            CsvSanitizer.EscapeCsvField(c.MarketingConsentSource),
            c.AcceptsMarketingUpdatedAtUtc.HasValue ? c.AcceptsMarketingUpdatedAtUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : string.Empty,
            CsvSanitizer.EscapeCsvField(c.Tags.Count > 0 ? string.Join("; ", c.Tags) : string.Empty),
            c.TaxExempt ? "true" : "false",
            c.HasAccountTerms ? "true" : "false",
            c.PaymentTermsDays.HasValue ? c.PaymentTermsDays.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
            c.CreditLimit.HasValue ? c.CreditLimit.Value.ToString(moneyFormat, CultureInfo.InvariantCulture) : string.Empty,
            c.IsFlagged ? "true" : "false",
            CsvSanitizer.EscapeCsvField(c.PreferredCulture),
            c.MemberKey.HasValue ? "true" : "false",
            c.DateCreated.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        };

        await writer.WriteLineAsync(string.Join(",", fields).AsMemory(), ct);
    }

    private async Task<(decimal StoreCreditTotal, decimal GiftCardTotal)> ComputeConvertedCardBalancesAsync(
        List<(GiftCardType CardType, decimal CurrentBalance, string? CurrencyCode)> activeCards,
        string? reportingCurrencyCode,
        CancellationToken ct)
    {
        if (activeCards.Count == 0)
        {
            return (0m, 0m);
        }

        var targetCurrency = !string.IsNullOrWhiteSpace(reportingCurrencyCode)
            ? reportingCurrencyCode.Trim().ToUpperInvariant()
            : null;

        if (string.IsNullOrEmpty(targetCurrency) && storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                targetCurrency = runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        targetCurrency ??= activeCards
            .Select(c => c.CurrencyCode?.Trim().ToUpperInvariant())
            .FirstOrDefault(c => !string.IsNullOrEmpty(c));

        var decimalPlaces = !string.IsNullOrEmpty(targetCurrency) && currencyService != null
            ? currencyService.GetDecimalPlaces(targetCurrency)
            : 2;

        var distinctCurrencies = activeCards
            .Select(c => c.CurrencyCode?.Trim().ToUpperInvariant() ?? string.Empty)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var needsConversion = !string.IsNullOrEmpty(targetCurrency) &&
                              exchangeRateCache != null &&
                              distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase));

        var rates = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
        if (needsConversion)
        {
            foreach (var currency in distinctCurrencies)
            {
                if (string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    rates[currency] = 1m;
                    continue;
                }

                var rate = await exchangeRateCache!.GetRateAsync(currency, targetCurrency!, ct);
                rates[currency] = rate is > 0m ? rate.Value : null;
            }
        }

        decimal storeCreditTotal = 0m;
        decimal giftCardTotal = 0m;

        foreach (var card in activeCards)
        {
            var cardCurrency = card.CurrencyCode?.Trim().ToUpperInvariant() ?? string.Empty;
            decimal convertedAmount;

            if (!needsConversion ||
                string.IsNullOrEmpty(cardCurrency) ||
                string.Equals(cardCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            {
                convertedAmount = card.CurrentBalance;
            }
            else if (rates.TryGetValue(cardCurrency, out var rate) && rate.HasValue)
            {
                convertedAmount = card.CurrentBalance * rate.Value;
            }
            else
            {
                continue;
            }

            if (card.CardType == GiftCardType.StoreCredit)
            {
                storeCreditTotal += convertedAmount;
            }
            else
            {
                giftCardTotal += convertedAmount;
            }
        }

        return (
            Math.Round(storeCreditTotal, decimalPlaces, MidpointRounding.AwayFromZero),
            Math.Round(giftCardTotal, decimalPlaces, MidpointRounding.AwayFromZero));
    }

    private static bool? TryGetBool(Dictionary<string, object> ext, string key)
    {
        if (!ext.TryGetValue(key, out var raw)) return null;
        var val = raw.UnwrapJsonElement();
        if (val is bool b) return b;
        return bool.TryParse(val?.ToString(), out var parsed) ? parsed : null;
    }

    private static string? TryGetString(Dictionary<string, object> ext, string key)
    {
        if (!ext.TryGetValue(key, out var raw)) return null;
        var s = raw.UnwrapJsonElement()?.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string FormatSavedPaymentMethodType(SavedPaymentMethodType type) => type switch
    {
        SavedPaymentMethodType.Card => "Card",
        SavedPaymentMethodType.PayPal => "PayPal",
        SavedPaymentMethodType.BankAccount => "Bank account",
        _ => type.ToString()
    };

    private static string MapGiftCardTypeLabel(GiftCardType type) => type switch
    {
        GiftCardType.StoreCredit => "Store credit",
        GiftCardType.Physical => "Physical",
        _ => "Digital"
    };

    private static (string Label, string CssClass) MapGiftCardStatus(GiftCardStatus status) => status switch
    {
        GiftCardStatus.Active => ("Active", "positive"),
        GiftCardStatus.Inactive => ("Inactive", "default"),
        GiftCardStatus.Depleted => ("Depleted", "default"),
        GiftCardStatus.Expired => ("Expired", "warning"),
        GiftCardStatus.Suspended => ("Suspended", "warning"),
        GiftCardStatus.Cancelled => ("Cancelled", "danger"),
        _ => (status.ToString(), "default")
    };

    private static (string Label, string CssClass) MapSubscriptionStatus(SubscriptionStatus status, bool isPaused)
    {
        if (isPaused || status == SubscriptionStatus.Paused) return ("Paused", "warning");
        return status switch
        {
            SubscriptionStatus.Active => ("Active", "positive"),
            SubscriptionStatus.Trialing => ("Trialing", "positive"),
            SubscriptionStatus.PastDue => ("Past due", "warning"),
            SubscriptionStatus.Unpaid => ("Unpaid", "danger"),
            SubscriptionStatus.Cancelled => ("Cancelled", "default"),
            SubscriptionStatus.Ended => ("Ended", "default"),
            _ => (status.ToString(), "default")
        };
    }

    private static (string Label, string CssClass) MapAbandonedStatus(AbandonedCheckoutStatus status) => status switch
    {
        AbandonedCheckoutStatus.Active => ("Active", "default"),
        AbandonedCheckoutStatus.Abandoned => ("Abandoned", "warning"),
        AbandonedCheckoutStatus.Recovered => ("Recovered", "positive"),
        AbandonedCheckoutStatus.Converted => ("Converted", "positive"),
        AbandonedCheckoutStatus.Expired => ("Expired", "default"),
        _ => (status.ToString(), "default")
    };

    private static (string Label, string CssClass) MapDeliveryStatus(OutboundDeliveryStatus status) => status switch
    {
        OutboundDeliveryStatus.Succeeded => ("Sent", "positive"),
        OutboundDeliveryStatus.Pending => ("Pending", "warning"),
        OutboundDeliveryStatus.Retrying => ("Retrying", "warning"),
        OutboundDeliveryStatus.Failed => ("Failed", "danger"),
        OutboundDeliveryStatus.Abandoned => ("Abandoned", "danger"),
        _ => (status.ToString(), "default")
    };
}
