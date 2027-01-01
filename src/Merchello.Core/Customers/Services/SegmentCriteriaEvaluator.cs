using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Evaluates customer segment criteria for automated segments.
/// </summary>
public class SegmentCriteriaEvaluator(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SegmentCriteriaEvaluator> logger,
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ISegmentCriteriaEvaluator
{
    private const int SqlInClauseChunkSize = 500;
    private const double DoubleComparisonEpsilon = 0.0001;

    private sealed record SpecialCriterionResult(bool IsValid, bool IsNegated, HashSet<Guid> CustomerIds);

    /// <inheritdoc />
    public async Task<bool> EvaluateAsync(Guid customerId, SegmentCriteriaSet criteriaSet, CancellationToken ct = default)
    {
        if (criteriaSet.Criteria.Count == 0)
            return false;

        var metrics = await GetCustomerMetricsAsync(customerId, ct);
        if (metrics == null)
            return false;

        return EvaluateCriteriaSet(criteriaSet, metrics);
    }

    /// <inheritdoc />
    public async Task<List<Guid>> EvaluateMultipleAsync(
        Guid customerId,
        IReadOnlyList<(Guid SegmentId, SegmentCriteriaSet CriteriaSet)> segments,
        CancellationToken ct = default)
    {
        if (segments.Count == 0)
            return [];

        var metrics = await GetCustomerMetricsAsync(customerId, ct);
        if (metrics == null)
            return [];

        List<Guid> matchingSegmentIds = [];
        foreach (var (segmentId, criteriaSet) in segments)
        {
            if (EvaluateCriteriaSet(criteriaSet, metrics))
            {
                matchingSegmentIds.Add(segmentId);
            }
        }

        return matchingSegmentIds;
    }

    private bool EvaluateCriteriaSet(SegmentCriteriaSet criteriaSet, CustomerMetrics metrics)
    {
        if (criteriaSet.Criteria.Count == 0)
            return false;

        return criteriaSet.MatchMode == SegmentMatchMode.All
            ? criteriaSet.Criteria.All(c => EvaluateCriterion(c, metrics))
            : criteriaSet.Criteria.Any(c => EvaluateCriterion(c, metrics));
    }

    /// <inheritdoc />
    public List<CriteriaFieldMetadata> GetAvailableFields()
    {
        return
        [
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.OrderCount,
                Label = "Order Count",
                Description = "Total number of completed orders",
                ValueType = CriteriaValueType.Number,
                SupportedOperators = GetNumericOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.TotalSpend,
                Label = "Total Spend",
                Description = "Lifetime spend amount",
                ValueType = CriteriaValueType.Currency,
                SupportedOperators = GetNumericOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.AverageOrderValue,
                Label = "Average Order Value",
                Description = "Average order amount",
                ValueType = CriteriaValueType.Currency,
                SupportedOperators = GetNumericOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.FirstOrderDate,
                Label = "First Order Date",
                Description = "Date of first order (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.LastOrderDate,
                Label = "Last Order Date",
                Description = "Date of most recent order (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.DaysSinceLastOrder,
                Label = "Days Since Last Order",
                Description = "Days since last purchase",
                ValueType = CriteriaValueType.Number,
                SupportedOperators = GetNumericOperators(),
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.OrderCurrency,
                Label = "Order Currency",
                Description = "Currency used on placed orders",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "currency",
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.OrderChannel,
                Label = "Sales Channel",
                Description = "Channel used to place orders (e.g., Online Store, POS)",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetChannelOperators(),
                InputHint = "channel",
                Category = "Orders"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.PurchasedProduct,
                Label = "Purchased Product",
                Description = "Customer has purchased a specific product",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetMembershipOperators(),
                InputHint = "product",
                Category = "Purchases"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.PurchasedSku,
                Label = "Purchased SKU",
                Description = "Customer has purchased a specific SKU",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetSkuOperators(),
                InputHint = "sku",
                Category = "Purchases"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.PurchasedCollection,
                Label = "Purchased Collection",
                Description = "Customer has purchased a product from a specific collection",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetMembershipOperators(),
                InputHint = "collection",
                Category = "Purchases"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.DateCreated,
                Label = "Customer Since",
                Description = "Account creation date (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators(),
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Email,
                Label = "Email",
                Description = "Customer email address",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetStringOperators(),
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.CountryCode,
                Label = "Country",
                Description = "Billing/shipping or saved address country",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetSelectStringOperators(),
                InputHint = "country",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Country,
                Label = "Country (Legacy Name)",
                Description = "Legacy billing country text match",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetStringOperators(),
                Category = "Customer",
                IsDeprecated = true
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Tag,
                Label = "Customer Tag",
                Description = "Check if customer has specific tag",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetTagOperators(),
                InputHint = "tag",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.PreferredCulture,
                Label = "Preferred Language / Culture",
                Description = "Customer's preferred language or culture code",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetSelectStringOperators(),
                InputHint = "culture",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.AcceptsMarketing,
                Label = "Accepts Marketing",
                Description = "Whether the customer is opted in to marketing communications",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Engagement"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.HasActiveSubscription,
                Label = "Has Active Subscription",
                Description = "Whether the customer currently has an active subscription",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Engagement"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.HasAbandonedCheckout,
                Label = "Has Abandoned Checkout",
                Description = "Whether the customer has an unconverted abandoned checkout",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Engagement"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.IsRegisteredMember,
                Label = "Registered Member",
                Description = "Whether the customer has a linked member account (vs guest)",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.TaxExempt,
                Label = "Tax Exempt",
                Description = "Whether the customer is marked tax-exempt",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.HasAccountTerms,
                Label = "Account Terms",
                Description = "Whether the customer has approved account payment terms",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Customer"
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.IsFlagged,
                Label = "Flagged Customer",
                Description = "Whether the customer is flagged for manual review",
                ValueType = CriteriaValueType.Boolean,
                SupportedOperators = GetEqualityOperators(),
                InputHint = "boolean",
                Category = "Customer"
            }
        ];
    }

    /// <inheritdoc />
    public List<SegmentCriteriaOperator> GetOperatorsForField(SegmentCriteriaField field)
    {
        return field switch
        {
            SegmentCriteriaField.OrderCount or
            SegmentCriteriaField.TotalSpend or
            SegmentCriteriaField.AverageOrderValue or
            SegmentCriteriaField.DaysSinceLastOrder => GetNumericOperators(),

            SegmentCriteriaField.FirstOrderDate or
            SegmentCriteriaField.LastOrderDate or
            SegmentCriteriaField.DateCreated => GetDateOperators(),

            SegmentCriteriaField.Email or
            SegmentCriteriaField.Country => GetStringOperators(),

            SegmentCriteriaField.CountryCode or
            SegmentCriteriaField.PreferredCulture => GetSelectStringOperators(),

            SegmentCriteriaField.Tag => GetTagOperators(),

            SegmentCriteriaField.AcceptsMarketing or
            SegmentCriteriaField.TaxExempt or
            SegmentCriteriaField.HasAccountTerms or
            SegmentCriteriaField.IsFlagged or
            SegmentCriteriaField.IsRegisteredMember or
            SegmentCriteriaField.HasActiveSubscription or
            SegmentCriteriaField.HasAbandonedCheckout or
            SegmentCriteriaField.OrderCurrency => GetEqualityOperators(),

            SegmentCriteriaField.PurchasedProduct or
            SegmentCriteriaField.PurchasedCollection => GetMembershipOperators(),

            SegmentCriteriaField.PurchasedSku => GetSkuOperators(),

            SegmentCriteriaField.OrderChannel => GetChannelOperators(),

            _ => []
        };
    }

    /// <summary>
    /// Gets customer metrics for criteria evaluation.
    /// All dates are stored and compared in UTC.
    /// </summary>
    private async Task<CustomerMetrics?> GetCustomerMetricsAsync(Guid customerId, CancellationToken ct)
    {
        Customer? customer;
        List<(Guid InvoiceId, decimal NetAmount, DateTime DateCreated, string SpendCurrency, string CurrencyCode, string? Channel, string? Country, string? CountryCode, string? ShippingCountry, string? ShippingCountryCode, bool IsOrderWithSpend)> invoiceStats;
        (string? Country, string? CountryCode) savedAddressLocation;
        bool hasActiveSubscription;
        bool hasAbandonedCheckout;
        HashSet<Guid> purchasedProductIds;
        HashSet<string> purchasedSkus;
        HashSet<Guid> purchasedCollectionIds;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customer, invoiceStats, savedAddressLocation, hasActiveSubscription, hasAbandonedCheckout, purchasedProductIds, purchasedSkus, purchasedCollectionIds) =
                await scope.ExecuteWithContextAsync(async db =>
            {
                var foundCustomer = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId && !c.IsAnonymized)
                    .OrderBy(c => c.Id)
                    .FirstOrDefaultAsync(ct);

                if (foundCustomer == null)
                {
                    return (
                        (Customer?)null,
                        new List<(Guid, decimal, DateTime, string, string, string?, string?, string?, string?, string?, bool)>(),
                        ((string?)null, (string?)null),
                        false,
                        false,
                        new HashSet<Guid>(),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        new HashSet<Guid>());
                }

                var invoiceQuery = BuildActiveInvoicesQuery(db)
                    .Where(i => i.CustomerId == customerId);

                // Compute aggregates in memory because SQLite does not support EF's Min/Max/decimal Sum projections.
                var rows = await invoiceQuery
                    .Select(i => new
                    {
                        i.Id,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.DateCreated,
                        i.StoreCurrencyCode,
                        i.CurrencyCode,
                        i.Channel,
                        Country = i.BillingAddress.Country,
                        CountryCode = i.BillingAddress.CountryCode,
                        ShippingCountry = i.ShippingAddress.Country,
                        ShippingCountryCode = i.ShippingAddress.CountryCode
                    })
                    .ToListAsync(ct);

                var invoiceIds = rows.Select(r => r.Id).ToList();
                var refundsByInvoice = await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(db, invoiceIds, ct);

                var mapped = rows
                    .Select(r =>
                    {
                        refundsByInvoice.TryGetValue(r.Id, out var refunds);
                        var netAmount = CustomerSpendMathHelper.ComputeNetInvoiceSpend(
                            r.Total,
                            r.TotalInStoreCurrency,
                            r.StoreCurrencyCode,
                            r.CurrencyCode,
                            refunds);
                        var spendCurrency = CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                            r.TotalInStoreCurrency.HasValue,
                            r.StoreCurrencyCode,
                            r.CurrencyCode);
                        return (
                            r.Id,
                            netAmount,
                            r.DateCreated,
                            spendCurrency,
                            r.CurrencyCode,
                            (string?)r.Channel,
                            (string?)r.Country,
                            (string?)r.CountryCode,
                            (string?)r.ShippingCountry,
                            (string?)r.ShippingCountryCode,
                            CustomerSpendMathHelper.IsOrderWithSpend(refunds));
                    })
                    .ToList();

                var fallbackAddress = await db.CustomerAddresses
                    .AsNoTracking()
                    .Where(a => a.CustomerId == customerId)
                    .OrderByDescending(a => a.IsDefault)
                    .ThenByDescending(a => a.DateUpdated)
                    .Select(a => new { a.Country, a.CountryCode })
                    .FirstOrDefaultAsync(ct);

                var activeSub = await BuildActiveSubscriptionsQuery(db)
                    .AnyAsync(s => s.CustomerId == customerId, ct);

                var normalizedEmail = foundCustomer.Email?.Trim().ToLowerInvariant();
                var abandonedQuery = BuildUnconvertedAbandonedCheckoutsQuery(db);
                var activeAbandoned = await abandonedQuery.AnyAsync(
                    ac => ac.CustomerId == customerId ||
                          (ac.CustomerId == null && !string.IsNullOrEmpty(normalizedEmail) && ac.Email != null && ac.Email.ToLower() == normalizedEmail),
                    ct);

                var productIds = new HashSet<Guid>();
                var skus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var collectionIds = new HashSet<Guid>();

                if (invoiceIds.Count > 0)
                {
                    var purchasedVariantIds = new HashSet<Guid>();
                    foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var lineRows = await db.LineItems
                            .AsNoTracking()
                            .Where(li => li.Order != null &&
                                         li.Order.Status != OrderStatus.Cancelled &&
                                         chunkIds.Contains(li.Order.InvoiceId) &&
                                         (li.LineItemType == LineItemType.Product ||
                                          li.LineItemType == LineItemType.Custom ||
                                          li.LineItemType == LineItemType.Addon ||
                                          li.LineItemType == LineItemType.GiftCard))
                            .Select(li => new { li.ProductId, li.Sku })
                            .ToListAsync(ct);

                        foreach (var line in lineRows)
                        {
                            if (line.ProductId.HasValue && line.ProductId.Value != Guid.Empty)
                            {
                                purchasedVariantIds.Add(line.ProductId.Value);
                                productIds.Add(line.ProductId.Value);
                            }

                            if (!string.IsNullOrWhiteSpace(line.Sku))
                            {
                                skus.Add(line.Sku.Trim());
                            }
                        }
                    }

                    if (purchasedVariantIds.Count > 0)
                    {
                        var rootIds = new HashSet<Guid>();
                        foreach (var chunk in purchasedVariantIds.Chunk(SqlInClauseChunkSize))
                        {
                            var chunkIds = chunk.ToList();
                            var foundRoots = await db.Products
                                .AsNoTracking()
                                .Where(p => chunkIds.Contains(p.Id))
                                .Select(p => p.ProductRootId)
                                .Distinct()
                                .ToListAsync(ct);

                            foreach (var rootId in foundRoots)
                            {
                                rootIds.Add(rootId);
                                productIds.Add(rootId);
                            }
                        }

                        foreach (var chunk in rootIds.Chunk(SqlInClauseChunkSize))
                        {
                            var chunkIds = chunk.ToList();
                            var foundCols = await db.ProductRootCollections
                                .AsNoTracking()
                                .Where(prc => chunkIds.Contains(prc.ProductRootId))
                                .Select(prc => prc.CollectionId)
                                .Distinct()
                                .ToListAsync(ct);

                            foreach (var colId in foundCols)
                            {
                                collectionIds.Add(colId);
                            }
                        }
                    }
                }

                return (
                    foundCustomer,
                    mapped,
                    (fallbackAddress?.Country, fallbackAddress?.CountryCode),
                    activeSub,
                    activeAbandoned,
                    productIds,
                    skus,
                    collectionIds);
            });
            scope.Complete();
        }

        if (customer == null)
            return null;

        var orderCount = invoiceStats.Count;
        decimal totalSpend = 0m;
        var convertibleOrderCount = invoiceStats.Count(x => x.IsOrderWithSpend);

        if (invoiceStats.Count > 0)
        {
            var distinctCurrencies = invoiceStats
                .Select(x => x.SpendCurrency)
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var targetCurrency = await ResolveTargetCurrencyCodeAsync(distinctCurrencies.FirstOrDefault(), ct);
            var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;
            var needsConversion =
                !string.IsNullOrEmpty(targetCurrency) &&
                (distinctCurrencies.Count > 1 ||
                 (!isConcreteStoreScope && distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase))));

            if (needsConversion && exchangeRateCache != null)
            {
                var rates = await ResolveConversionRatesAsync(distinctCurrencies, targetCurrency!, ct);
                convertibleOrderCount = 0;
                foreach (var x in invoiceStats.Where(x => x.IsOrderWithSpend))
                {
                    if (TryConvertAmount(x.NetAmount, x.SpendCurrency, targetCurrency!, rates, out var converted))
                    {
                        totalSpend += converted;
                        convertibleOrderCount++;
                    }
                }
            }
            else
            {
                totalSpend = invoiceStats.Sum(x => x.NetAmount);
            }
        }

        var firstOrderDate = invoiceStats.Count > 0 ? invoiceStats.Min(x => x.DateCreated) : (DateTime?)null;
        var lastOrderDate = invoiceStats.Count > 0 ? invoiceStats.Max(x => x.DateCreated) : (DateTime?)null;
        var latestInvoice = invoiceStats.OrderByDescending(x => x.DateCreated).FirstOrDefault();

        var recentCountry = FirstNonEmpty(latestInvoice.Country, latestInvoice.ShippingCountry, savedAddressLocation.Country);
        var recentCountryCode = FirstNonEmpty(latestInvoice.CountryCode, latestInvoice.ShippingCountryCode, savedAddressLocation.CountryCode);

        var orderCurrencies = invoiceStats
            .Select(x => x.CurrencyCode?.Trim().ToUpperInvariant())
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => c!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orderChannels = invoiceStats
            .Select(x => x.Channel?.Trim())
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => c!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new CustomerMetrics
        {
            OrderCount = orderCount,
            ConvertibleOrderCount = convertibleOrderCount,
            TotalSpend = totalSpend,
            FirstOrderDate = firstOrderDate,
            LastOrderDate = lastOrderDate,
            DaysSinceLastOrder = lastOrderDate != null
                ? (DateTime.UtcNow.Date - lastOrderDate.Value.Date).Days
                : null,
            DateCreated = customer.DateCreated,
            Email = customer.Email,
            Country = recentCountry,
            CountryCode = recentCountryCode,
            Tags = customer.Tags,
            AcceptsMarketing = customer.AcceptsMarketing,
            TaxExempt = customer.TaxExempt,
            HasAccountTerms = customer.HasAccountTerms,
            IsFlagged = customer.IsFlagged,
            IsRegisteredMember = customer.MemberKey.HasValue,
            PreferredCulture = customer.PreferredCulture,
            HasActiveSubscription = hasActiveSubscription,
            HasAbandonedCheckout = hasAbandonedCheckout,
            PurchasedProductIds = purchasedProductIds,
            PurchasedSkus = purchasedSkus,
            PurchasedCollectionIds = purchasedCollectionIds,
            OrderCurrencies = orderCurrencies,
            OrderChannels = orderChannels
        };
    }

    private bool EvaluateCriterion(SegmentCriteria criterion, CustomerMetrics metrics)
    {
        try
        {
            if (!Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
            {
                logger.LogWarning("Unknown segment criteria field: {Field}", criterion.Field);
                return false;
            }

            return field switch
            {
                SegmentCriteriaField.Tag => EvaluateTagCriterion(criterion, metrics.Tags),
                SegmentCriteriaField.AcceptsMarketing => EvaluateBooleanCriterion(criterion, metrics.AcceptsMarketing),
                SegmentCriteriaField.TaxExempt => EvaluateBooleanCriterion(criterion, metrics.TaxExempt),
                SegmentCriteriaField.HasAccountTerms => EvaluateBooleanCriterion(criterion, metrics.HasAccountTerms),
                SegmentCriteriaField.IsFlagged => EvaluateBooleanCriterion(criterion, metrics.IsFlagged),
                SegmentCriteriaField.IsRegisteredMember => EvaluateBooleanCriterion(criterion, metrics.IsRegisteredMember),
                SegmentCriteriaField.HasActiveSubscription => EvaluateBooleanCriterion(criterion, metrics.HasActiveSubscription),
                SegmentCriteriaField.HasAbandonedCheckout => EvaluateBooleanCriterion(criterion, metrics.HasAbandonedCheckout),
                SegmentCriteriaField.PurchasedProduct => EvaluateGuidSetCriterion(criterion, metrics.PurchasedProductIds),
                SegmentCriteriaField.PurchasedCollection => EvaluateGuidSetCriterion(criterion, metrics.PurchasedCollectionIds),
                SegmentCriteriaField.PurchasedSku => EvaluateStringSetCriterion(criterion, metrics.PurchasedSkus),
                SegmentCriteriaField.OrderCurrency => EvaluateStringSetCriterion(criterion, metrics.OrderCurrencies),
                SegmentCriteriaField.OrderChannel => EvaluateStringSetCriterion(criterion, metrics.OrderChannels),
                _ => EvaluateOperator(criterion.Operator, GetFieldValue(field, metrics), criterion.Value, criterion.Value2)
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error evaluating criterion for field {Field}", criterion.Field);
            return false;
        }
    }

    private static bool EvaluateTagCriterion(SegmentCriteria criterion, List<string> tags)
    {
        var tagValue = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim() ?? string.Empty;
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => !string.IsNullOrEmpty(tagValue) && tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.NotContains => string.IsNullOrEmpty(tagValue) ? false : !tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.IsEmpty => tags.Count == 0,
            SegmentCriteriaOperator.IsNotEmpty => tags.Count > 0,
            _ => false
        };
    }

    private static bool EvaluateBooleanCriterion(SegmentCriteria criterion, bool actualValue)
    {
        if (!TryConvertToBool(criterion.Value, out var expectedValue))
        {
            return false;
        }

        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => actualValue == expectedValue,
            SegmentCriteriaOperator.NotEquals => actualValue != expectedValue,
            _ => false
        };
    }

    private static bool EvaluateGuidSetCriterion(SegmentCriteria criterion, HashSet<Guid> values)
    {
        if (!TryConvertToGuid(criterion.Value, out var targetId))
        {
            return false;
        }

        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => values.Contains(targetId),
            SegmentCriteriaOperator.NotContains => !values.Contains(targetId),
            _ => false
        };
    }

    private static bool EvaluateStringSetCriterion(SegmentCriteria criterion, HashSet<string> values)
    {
        var target = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => values.Any(v => string.Equals(v, target, StringComparison.OrdinalIgnoreCase)),
            SegmentCriteriaOperator.NotEquals => !values.Any(v => string.Equals(v, target, StringComparison.OrdinalIgnoreCase)),
            SegmentCriteriaOperator.Contains => values.Any(v => v.Contains(target, StringComparison.OrdinalIgnoreCase)),
            SegmentCriteriaOperator.NotContains => !values.Any(v => v.Contains(target, StringComparison.OrdinalIgnoreCase)),
            SegmentCriteriaOperator.StartsWith => values.Any(v => v.StartsWith(target, StringComparison.OrdinalIgnoreCase)),
            SegmentCriteriaOperator.EndsWith => values.Any(v => v.EndsWith(target, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static object? GetFieldValue(SegmentCriteriaField field, CustomerMetrics metrics)
    {
        return field switch
        {
            SegmentCriteriaField.OrderCount => metrics.OrderCount,
            SegmentCriteriaField.TotalSpend => metrics.TotalSpend,
            SegmentCriteriaField.AverageOrderValue => metrics.AverageOrderValue,
            SegmentCriteriaField.FirstOrderDate => metrics.FirstOrderDate,
            SegmentCriteriaField.LastOrderDate => metrics.LastOrderDate,
            SegmentCriteriaField.DaysSinceLastOrder => metrics.DaysSinceLastOrder,
            SegmentCriteriaField.DateCreated => metrics.DateCreated,
            SegmentCriteriaField.Email => metrics.Email,
            SegmentCriteriaField.Country => metrics.Country,
            SegmentCriteriaField.CountryCode => metrics.CountryCode,
            SegmentCriteriaField.PreferredCulture => metrics.PreferredCulture,
            _ => null
        };
    }

    private static bool EvaluateOperator(SegmentCriteriaOperator op, object? fieldValue, object? criteriaValue, object? criteriaValue2)
    {
        var unwrappedCriteriaValue = criteriaValue.UnwrapJsonElement();
        var unwrappedCriteriaValue2 = criteriaValue2.UnwrapJsonElement();

        return op switch
        {
            SegmentCriteriaOperator.Equals => AreEqual(fieldValue, unwrappedCriteriaValue),
            SegmentCriteriaOperator.NotEquals => !AreEqual(fieldValue, unwrappedCriteriaValue),
            SegmentCriteriaOperator.GreaterThan => TryCompare(fieldValue, unwrappedCriteriaValue, out var gt) && gt > 0,
            SegmentCriteriaOperator.GreaterThanOrEqual => TryCompare(fieldValue, unwrappedCriteriaValue, out var gte) && gte >= 0,
            SegmentCriteriaOperator.LessThan => TryCompare(fieldValue, unwrappedCriteriaValue, out var lt) && lt < 0,
            SegmentCriteriaOperator.LessThanOrEqual => TryCompare(fieldValue, unwrappedCriteriaValue, out var lte) && lte <= 0,
            SegmentCriteriaOperator.Between =>
                TryCompare(fieldValue, unwrappedCriteriaValue, out var low) && low >= 0 &&
                TryCompare(fieldValue, unwrappedCriteriaValue2, out var high) && high <= 0,
            SegmentCriteriaOperator.Contains =>
                fieldValue?.ToString()?.Contains(unwrappedCriteriaValue?.ToString()?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            SegmentCriteriaOperator.NotContains =>
                !(fieldValue?.ToString()?.Contains(unwrappedCriteriaValue?.ToString()?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? false),
            SegmentCriteriaOperator.StartsWith =>
                fieldValue?.ToString()?.StartsWith(unwrappedCriteriaValue?.ToString()?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            SegmentCriteriaOperator.EndsWith =>
                fieldValue?.ToString()?.EndsWith(unwrappedCriteriaValue?.ToString()?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            SegmentCriteriaOperator.IsEmpty => fieldValue == null || string.IsNullOrEmpty(fieldValue.ToString()),
            SegmentCriteriaOperator.IsNotEmpty => fieldValue != null && !string.IsNullOrEmpty(fieldValue.ToString()),
            _ => false
        };
    }

    private static bool AreEqual(object? a, object? b)
    {
        a = a.UnwrapJsonElement();
        b = b.UnwrapJsonElement();

        if (a == null && b == null) return true;
        if (a == null || b == null) return false;

        if (TryConvertToBool(a, out var boolA) && TryConvertToBool(b, out var boolB))
            return boolA == boolB;

        if (TryConvertToDecimal(a, out var decA) && TryConvertToDecimal(b, out var decB))
            return decA == decB;

        if (TryConvertToDateTime(a, out var dateA) && TryConvertToDateTime(b, out var dateB))
            return dateA.Date == dateB.Date;

        return string.Equals(a.ToString()?.Trim(), b.ToString()?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCompare(object? a, object? b, out int comparison)
    {
        a = a.UnwrapJsonElement();
        b = b.UnwrapJsonElement();

        if (a == null || b == null)
        {
            comparison = 0;
            return false;
        }

        if (TryConvertToDecimal(a, out var decA) && TryConvertToDecimal(b, out var decB))
        {
            comparison = decA.CompareTo(decB);
            return true;
        }

        if (TryConvertToDateTime(a, out var dateA) && TryConvertToDateTime(b, out var dateB))
        {
            comparison = dateA.Date.CompareTo(dateB.Date);
            return true;
        }

        if (a is decimal or int or long or double or float or DateTime or DateTimeOffset)
        {
            comparison = 0;
            return false;
        }

        comparison = string.Compare(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase);
        return true;
    }

    internal static bool TryConvertToBool(object? value, out bool result)
    {
        result = false;
        value = value.UnwrapJsonElement();
        if (value == null) return false;

        if (value is bool b) { result = b; return true; }
        if (value is int i && (i == 0 || i == 1)) { result = i == 1; return true; }

        var str = value.ToString()?.Trim();
        if (string.IsNullOrEmpty(str)) return false;

        if (bool.TryParse(str, out result)) return true;
        if (string.Equals(str, "yes", StringComparison.OrdinalIgnoreCase) || str == "1") { result = true; return true; }
        if (string.Equals(str, "no", StringComparison.OrdinalIgnoreCase) || str == "0") { result = false; return true; }

        return false;
    }

    internal static bool TryConvertToGuid(object? value, out Guid result)
    {
        result = Guid.Empty;
        value = value.UnwrapJsonElement();
        if (value == null) return false;

        if (value is Guid g && g != Guid.Empty)
        {
            result = g;
            return true;
        }

        return Guid.TryParse(value.ToString()?.Trim(), out result) && result != Guid.Empty;
    }

    internal static bool TryConvertToDecimal(object? value, out decimal result)
    {
        result = 0;
        value = value.UnwrapJsonElement();
        if (value == null) return false;

        if (value is decimal d) { result = d; return true; }
        if (value is int i) { result = i; return true; }
        if (value is long l) { result = l; return true; }
        if (value is double dbl) { result = (decimal)dbl; return true; }
        if (value is float f) { result = (decimal)f; return true; }

        return decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
    }

    internal static bool TryConvertToDateTime(object? value, out DateTime result)
    {
        result = DateTime.MinValue;
        value = value.UnwrapJsonElement();
        if (value == null) return false;

        if (value is DateTime dt) { result = dt; return true; }
        if (value is DateTimeOffset dto) { result = dto.UtcDateTime; return true; }

        return DateTime.TryParse(
            value.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out result);
    }

    private static List<SegmentCriteriaOperator> GetNumericOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.GreaterThan,
        SegmentCriteriaOperator.GreaterThanOrEqual,
        SegmentCriteriaOperator.LessThan,
        SegmentCriteriaOperator.LessThanOrEqual,
        SegmentCriteriaOperator.Between
    ];

    private static List<SegmentCriteriaOperator> GetDateOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.GreaterThan,
        SegmentCriteriaOperator.GreaterThanOrEqual,
        SegmentCriteriaOperator.LessThan,
        SegmentCriteriaOperator.LessThanOrEqual,
        SegmentCriteriaOperator.Between
    ];

    private static List<SegmentCriteriaOperator> GetStringOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains,
        SegmentCriteriaOperator.StartsWith,
        SegmentCriteriaOperator.EndsWith,
        SegmentCriteriaOperator.IsEmpty,
        SegmentCriteriaOperator.IsNotEmpty
    ];

    private static List<SegmentCriteriaOperator> GetSelectStringOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.IsEmpty,
        SegmentCriteriaOperator.IsNotEmpty
    ];

    private static List<SegmentCriteriaOperator> GetTagOperators() =>
    [
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains,
        SegmentCriteriaOperator.IsEmpty,
        SegmentCriteriaOperator.IsNotEmpty
    ];

    private static List<SegmentCriteriaOperator> GetEqualityOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals
    ];

    private static List<SegmentCriteriaOperator> GetMembershipOperators() =>
    [
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains
    ];

    private static List<SegmentCriteriaOperator> GetSkuOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains,
        SegmentCriteriaOperator.StartsWith,
        SegmentCriteriaOperator.EndsWith
    ];

    private static List<SegmentCriteriaOperator> GetChannelOperators() =>
    [
        SegmentCriteriaOperator.Equals,
        SegmentCriteriaOperator.NotEquals,
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains
    ];

    // =====================================================
    // SQL & Hybrid Bulk Criteria Evaluation (High Performance)
    // =====================================================

    /// <inheritdoc />
    public async Task<PaginatedList<Guid>> QueryMatchingCustomersAsync(
        SegmentCriteriaSet criteriaSet,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 1000);

        if (criteriaSet.Criteria.Count == 0)
            return new PaginatedList<Guid>([], 0, page, pageSize);

        var inMemoryMatches = await TryEvaluateSpendCriteriaInMemoryAsync(criteriaSet, ct);
        if (inMemoryMatches != null)
        {
            var pageIds = inMemoryMatches
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();
            return new PaginatedList<Guid>(pageIds, inMemoryMatches.Count, page, pageSize);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var utcNow = DateTime.UtcNow;
            var (sqlCriteria, specialCriteria) = SplitCriteria(criteriaSet);

            // Fast SQL-only path when no special/relational/tag/address-fallback criteria exist
            if (specialCriteria.Count == 0)
            {
                var baseQuery = IsCustomerColumnOnlyCriteria(sqlCriteria)
                    ? BuildCustomerColumnOnlyQuery(db)
                    : BuildCustomerWithMetricsQuery(db);
                var filteredQuery = ApplyCriteriaFilter(baseQuery, sqlCriteria, utcNow);

                var total = await filteredQuery.CountAsync(ct);
                var ids = await filteredQuery
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(c => c.Id)
                    .ToListAsync(ct);

                return new PaginatedList<Guid>(ids, total, page, pageSize);
            }

            var matched = await EvaluateHybridCriteriaAsync(db, sqlCriteria, specialCriteria, criteriaSet.MatchMode, utcNow, ct);
            var pagedIds = matched
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return new PaginatedList<Guid>(pagedIds, matched.Count, page, pageSize);
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<int> CountMatchingCustomersAsync(
        SegmentCriteriaSet criteriaSet,
        CancellationToken ct = default)
    {
        if (criteriaSet.Criteria.Count == 0)
            return 0;

        var inMemoryMatches = await TryEvaluateSpendCriteriaInMemoryAsync(criteriaSet, ct);
        if (inMemoryMatches != null)
        {
            return inMemoryMatches.Count;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var utcNow = DateTime.UtcNow;
            var (sqlCriteria, specialCriteria) = SplitCriteria(criteriaSet);

            if (specialCriteria.Count == 0)
            {
                var baseQuery = IsCustomerColumnOnlyCriteria(sqlCriteria)
                    ? BuildCustomerColumnOnlyQuery(db)
                    : BuildCustomerWithMetricsQuery(db);
                var filteredQuery = ApplyCriteriaFilter(baseQuery, sqlCriteria, utcNow);
                return await filteredQuery.CountAsync(ct);
            }

            var matched = await EvaluateHybridCriteriaAsync(db, sqlCriteria, specialCriteria, criteriaSet.MatchMode, utcNow, ct);
            return matched.Count;
        });

        scope.Complete();
        return result;
    }

    private static bool IsSpecialField(string fieldName)
    {
        if (!Enum.TryParse<SegmentCriteriaField>(fieldName, ignoreCase: true, out var field))
        {
            return false; // Unknown field will fail closed in SQL filter
        }

        return field is
            SegmentCriteriaField.Tag or
            SegmentCriteriaField.Country or
            SegmentCriteriaField.CountryCode or
            SegmentCriteriaField.HasActiveSubscription or
            SegmentCriteriaField.HasAbandonedCheckout or
            SegmentCriteriaField.PurchasedProduct or
            SegmentCriteriaField.PurchasedSku or
            SegmentCriteriaField.PurchasedCollection or
            SegmentCriteriaField.OrderCurrency or
            SegmentCriteriaField.OrderChannel;
    }

    private static (SegmentCriteriaSet SqlCriteria, List<SegmentCriteria> SpecialCriteria) SplitCriteria(SegmentCriteriaSet criteriaSet)
    {
        List<SegmentCriteria> sqlList = [];
        List<SegmentCriteria> specialList = [];

        foreach (var c in criteriaSet.Criteria)
        {
            if (IsSpecialField(c.Field))
            {
                specialList.Add(c);
            }
            else
            {
                sqlList.Add(c);
            }
        }

        return (new SegmentCriteriaSet { MatchMode = criteriaSet.MatchMode, Criteria = sqlList }, specialList);
    }

    private async Task<List<Guid>> EvaluateHybridCriteriaAsync(
        MerchelloDbContext db,
        SegmentCriteriaSet sqlCriteria,
        List<SegmentCriteria> specialCriteria,
        SegmentMatchMode matchMode,
        DateTime utcNow,
        CancellationToken ct)
    {
        // Fast path: Tag-only criteria keeps coarse SQL pre-filter without loading unrelated tables
        if (sqlCriteria.Criteria.Count == 0 &&
            specialCriteria.All(c => string.Equals(c.Field, nameof(SegmentCriteriaField.Tag), StringComparison.OrdinalIgnoreCase)))
        {
            var tagOnlyQuery = ApplyCoarseTagPreFilter(
                db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
                specialCriteria,
                matchMode);

            var tagOnlyCandidates = await tagOnlyQuery
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.Id)
                .Select(c => new CustomerWithMetrics
                {
                    Id = c.Id,
                    DateCreated = c.DateCreated,
                    TagsJson = c.TagsJson
                })
                .ToListAsync(ct);

            foreach (var c in tagOnlyCandidates)
            {
                c.Tags = ParseTags(c.TagsJson);
            }

            return ApplyTagCriteria(tagOnlyCandidates, specialCriteria, matchMode)
                .Select(c => c.Id)
                .ToList();
        }

        if (matchMode == SegmentMatchMode.All)
        {
            // Start with SQL-filtered candidates (or all active customers if no SQL criteria)
            List<(Guid Id, DateTime DateCreated)> candidates;
            if (sqlCriteria.Criteria.Count > 0)
            {
                var baseQuery = IsCustomerColumnOnlyCriteria(sqlCriteria)
                    ? BuildCustomerColumnOnlyQuery(db)
                    : BuildCustomerWithMetricsQuery(db);
                var filtered = ApplyCriteriaFilter(baseQuery, sqlCriteria, utcNow);
                var rows = await filtered
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .Select(c => new { c.Id, c.DateCreated })
                    .ToListAsync(ct);
                candidates = rows.Select(r => (r.Id, r.DateCreated)).ToList();
            }
            else
            {
                var rows = await db.Customers
                    .AsNoTracking()
                    .Where(c => !c.IsAnonymized)
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .Select(c => new { c.Id, c.DateCreated })
                    .ToListAsync(ct);
                candidates = rows.Select(r => (r.Id, r.DateCreated)).ToList();
            }

            if (candidates.Count == 0)
            {
                return [];
            }

            var currentSet = candidates.Select(c => c.Id).ToHashSet();

            foreach (var criterion in specialCriteria)
            {
                var eval = await EvaluateSpecialCriterionAsync(db, criterion, currentSet, ct);
                if (!eval.IsValid)
                {
                    return [];
                }

                if (eval.IsNegated)
                {
                    currentSet.ExceptWith(eval.CustomerIds);
                }
                else
                {
                    currentSet.IntersectWith(eval.CustomerIds);
                }

                if (currentSet.Count == 0)
                {
                    return [];
                }
            }

            return candidates
                .Where(c => currentSet.Contains(c.Id))
                .Select(c => c.Id)
                .ToList();
        }

        // MatchMode.Any (OR): union across SQL criteria and every special criterion
        var unionIds = new HashSet<Guid>();

        if (sqlCriteria.Criteria.Count > 0)
        {
            var baseQuery = IsCustomerColumnOnlyCriteria(sqlCriteria)
                ? BuildCustomerColumnOnlyQuery(db)
                : BuildCustomerWithMetricsQuery(db);
            var filtered = ApplyCriteriaFilter(baseQuery, sqlCriteria, utcNow);
            var sqlMatchedIds = await filtered.Select(c => c.Id).ToListAsync(ct);
            unionIds.UnionWith(sqlMatchedIds);
        }

        List<(Guid Id, DateTime DateCreated)>? allCustomersCache = null;

        async Task<List<(Guid Id, DateTime DateCreated)>> GetAllActiveCustomersAsync()
        {
            if (allCustomersCache != null)
            {
                return allCustomersCache;
            }

            var rows = await db.Customers
                .AsNoTracking()
                .Where(c => !c.IsAnonymized)
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.DateCreated })
                .ToListAsync(ct);
            allCustomersCache = rows.Select(r => (r.Id, r.DateCreated)).ToList();
            return allCustomersCache;
        }

        foreach (var criterion in specialCriteria)
        {
            var eval = await EvaluateSpecialCriterionAsync(db, criterion, candidateCustomerIds: null, ct);
            if (!eval.IsValid)
            {
                continue;
            }

            if (eval.IsNegated)
            {
                var all = await GetAllActiveCustomersAsync();
                foreach (var c in all)
                {
                    if (!eval.CustomerIds.Contains(c.Id))
                    {
                        unionIds.Add(c.Id);
                    }
                }
            }
            else
            {
                unionIds.UnionWith(eval.CustomerIds);
            }
        }

        if (unionIds.Count == 0)
        {
            return [];
        }

        if (allCustomersCache != null)
        {
            return allCustomersCache
                .Where(c => unionIds.Contains(c.Id))
                .Select(c => c.Id)
                .ToList();
        }

        // Load minimal (Id, DateCreated) in chunks to preserve deterministic (DateCreated, Id) order
        var orderedResults = new List<(Guid Id, DateTime DateCreated)>(unionIds.Count);
        foreach (var chunk in unionIds.Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var batch = await db.Customers
                .AsNoTracking()
                .Where(c => !c.IsAnonymized && chunkIds.Contains(c.Id))
                .Select(c => new { c.Id, c.DateCreated })
                .ToListAsync(ct);

            foreach (var row in batch)
            {
                orderedResults.Add((row.Id, row.DateCreated));
            }
        }

        return orderedResults
            .OrderBy(c => c.DateCreated)
            .ThenBy(c => c.Id)
            .Select(c => c.Id)
            .ToList();
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialCriterionAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        HashSet<Guid>? candidateCustomerIds,
        CancellationToken ct)
    {
        if (!Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        return field switch
        {
            SegmentCriteriaField.Tag => await EvaluateSpecialTagAsync(db, criterion, ct),
            SegmentCriteriaField.Country => await EvaluateSpecialCountryAsync(db, criterion, useCode: false, candidateCustomerIds, ct),
            SegmentCriteriaField.CountryCode => await EvaluateSpecialCountryAsync(db, criterion, useCode: true, candidateCustomerIds, ct),
            SegmentCriteriaField.HasActiveSubscription => await EvaluateSpecialActiveSubscriptionAsync(db, criterion, ct),
            SegmentCriteriaField.HasAbandonedCheckout => await EvaluateSpecialAbandonedCheckoutAsync(db, criterion, ct),
            SegmentCriteriaField.PurchasedProduct => await EvaluateSpecialPurchasedProductAsync(db, criterion, ct),
            SegmentCriteriaField.PurchasedSku => await EvaluateSpecialPurchasedSkuAsync(db, criterion, ct),
            SegmentCriteriaField.PurchasedCollection => await EvaluateSpecialPurchasedCollectionAsync(db, criterion, ct),
            SegmentCriteriaField.OrderCurrency => await EvaluateSpecialOrderCurrencyAsync(db, criterion, ct),
            SegmentCriteriaField.OrderChannel => await EvaluateSpecialOrderChannelAsync(db, criterion, ct),
            _ => new SpecialCriterionResult(false, false, [])
        };
    }

    private static async Task<SpecialCriterionResult> EvaluateSpecialTagAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        var rawTag = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim() ?? string.Empty;

        if (criterion.Operator is SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains &&
            string.IsNullOrEmpty(rawTag))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var isNegated = criterion.Operator is SegmentCriteriaOperator.NotContains or SegmentCriteriaOperator.IsEmpty;
        var positiveOp = criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains => SegmentCriteriaOperator.Contains,
            SegmentCriteriaOperator.IsEmpty or SegmentCriteriaOperator.IsNotEmpty => SegmentCriteriaOperator.IsNotEmpty,
            _ => (SegmentCriteriaOperator?)null
        };

        if (!positiveOp.HasValue)
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var positiveCriterion = new SegmentCriteria
        {
            Field = criterion.Field,
            Operator = positiveOp.Value,
            Value = rawTag
        };

        var query = ApplyCoarseTagPreFilter(
            db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
            [positiveCriterion],
            SegmentMatchMode.All);

        var rows = await query
            .Select(c => new { c.Id, c.TagsJson })
            .ToListAsync(ct);

        var matched = new HashSet<Guid>();
        foreach (var row in rows)
        {
            var tags = ParseTags(row.TagsJson);
            if (MatchesTagCriterion(tags, positiveCriterion))
            {
                matched.Add(row.Id);
            }
        }

        return new SpecialCriterionResult(true, isNegated, matched);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialCountryAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        bool useCode,
        HashSet<Guid>? candidateCustomerIds,
        CancellationToken ct)
    {
        var activeInvoices = BuildActiveInvoicesQuery(db);

        var latestByCustomer = new Dictionary<Guid, (DateTime Date, string? Value)>();
        var bestAddressByCustomer = new Dictionary<Guid, (bool IsDefault, DateTime DateUpdated, string? Value)>();

        if (candidateCustomerIds is { Count: > 0 })
        {
            foreach (var chunk in candidateCustomerIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var invoiceLocations = await activeInvoices
                    .Where(i => chunkIds.Contains(i.CustomerId))
                    .Select(i => new
                    {
                        i.CustomerId,
                        i.DateCreated,
                        Country = i.BillingAddress.Country,
                        CountryCode = i.BillingAddress.CountryCode,
                        ShippingCountry = i.ShippingAddress.Country,
                        ShippingCountryCode = i.ShippingAddress.CountryCode
                    })
                    .ToListAsync(ct);

                foreach (var row in invoiceLocations)
                {
                    var val = useCode
                        ? FirstNonEmpty(row.CountryCode, row.ShippingCountryCode)
                        : FirstNonEmpty(row.Country, row.ShippingCountry);

                    if (!latestByCustomer.TryGetValue(row.CustomerId, out var existing) || row.DateCreated > existing.Date)
                    {
                        latestByCustomer[row.CustomerId] = (row.DateCreated, val);
                    }
                }

                var addressRows = await db.CustomerAddresses
                    .AsNoTracking()
                    .Where(a => chunkIds.Contains(a.CustomerId))
                    .Select(a => new { a.CustomerId, a.IsDefault, a.DateUpdated, a.Country, a.CountryCode })
                    .ToListAsync(ct);

                foreach (var addr in addressRows)
                {
                    var val = useCode ? addr.CountryCode : addr.Country;
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (!bestAddressByCustomer.TryGetValue(addr.CustomerId, out var cur) ||
                        (addr.IsDefault && !cur.IsDefault) ||
                        (addr.IsDefault == cur.IsDefault && addr.DateUpdated > cur.DateUpdated))
                    {
                        bestAddressByCustomer[addr.CustomerId] = (addr.IsDefault, addr.DateUpdated, val.Trim());
                    }
                }
            }
        }
        else
        {
            var invoiceLocations = await activeInvoices
                .Select(i => new
                {
                    i.CustomerId,
                    i.DateCreated,
                    Country = i.BillingAddress.Country,
                    CountryCode = i.BillingAddress.CountryCode,
                    ShippingCountry = i.ShippingAddress.Country,
                    ShippingCountryCode = i.ShippingAddress.CountryCode
                })
                .ToListAsync(ct);

            foreach (var row in invoiceLocations)
            {
                var val = useCode
                    ? FirstNonEmpty(row.CountryCode, row.ShippingCountryCode)
                    : FirstNonEmpty(row.Country, row.ShippingCountry);

                if (!latestByCustomer.TryGetValue(row.CustomerId, out var existing) || row.DateCreated > existing.Date)
                {
                    latestByCustomer[row.CustomerId] = (row.DateCreated, val);
                }
            }

            // Fill in fallback from saved CustomerAddresses for customers without invoice country
            var addressRows = await db.CustomerAddresses
                .AsNoTracking()
                .Select(a => new { a.CustomerId, a.IsDefault, a.DateUpdated, a.Country, a.CountryCode })
                .ToListAsync(ct);

            foreach (var addr in addressRows)
            {
                var val = useCode ? addr.CountryCode : addr.Country;
                if (string.IsNullOrWhiteSpace(val)) continue;

                if (!bestAddressByCustomer.TryGetValue(addr.CustomerId, out var cur) ||
                    (addr.IsDefault && !cur.IsDefault) ||
                    (addr.IsDefault == cur.IsDefault && addr.DateUpdated > cur.DateUpdated))
                {
                    bestAddressByCustomer[addr.CustomerId] = (addr.IsDefault, addr.DateUpdated, val.Trim());
                }
            }
        }

        var effectiveValueByCustomer = new Dictionary<Guid, string>();
        foreach (var (cid, (_, val)) in latestByCustomer)
        {
            if (!string.IsNullOrWhiteSpace(val))
            {
                effectiveValueByCustomer[cid] = val.Trim();
            }
        }

        foreach (var (cid, (_, _, val)) in bestAddressByCustomer)
        {
            if (!effectiveValueByCustomer.ContainsKey(cid) && !string.IsNullOrWhiteSpace(val))
            {
                effectiveValueByCustomer[cid] = val;
            }
        }

        if (criterion.Operator == SegmentCriteriaOperator.IsNotEmpty)
        {
            return new SpecialCriterionResult(true, IsNegated: false, effectiveValueByCustomer.Keys.ToHashSet());
        }

        if (criterion.Operator == SegmentCriteriaOperator.IsEmpty)
        {
            return new SpecialCriterionResult(true, IsNegated: true, effectiveValueByCustomer.Keys.ToHashSet());
        }

        var target = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var isNegated = criterion.Operator is SegmentCriteriaOperator.NotEquals or SegmentCriteriaOperator.NotContains;
        var positiveOp = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals => SegmentCriteriaOperator.Equals,
            SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains => SegmentCriteriaOperator.Contains,
            SegmentCriteriaOperator.StartsWith => SegmentCriteriaOperator.StartsWith,
            SegmentCriteriaOperator.EndsWith => SegmentCriteriaOperator.EndsWith,
            _ => (SegmentCriteriaOperator?)null
        };

        if (!positiveOp.HasValue)
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var positiveIds = new HashSet<Guid>();
        foreach (var (cid, val) in effectiveValueByCustomer)
        {
            if (EvaluateOperator(positiveOp.Value, val, target, null))
            {
                positiveIds.Add(cid);
            }
        }

        return new SpecialCriterionResult(true, isNegated, positiveIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialActiveSubscriptionAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        if (!TryConvertToBool(criterion.Value, out var expected) ||
            criterion.Operator is not (SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var wantTrue = criterion.Operator == SegmentCriteriaOperator.Equals ? expected : !expected;

        var activeIds = (await BuildActiveSubscriptionsQuery(db)
            .Select(s => s.CustomerId)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet();

        return new SpecialCriterionResult(true, IsNegated: !wantTrue, activeIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialAbandonedCheckoutAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        if (!TryConvertToBool(criterion.Value, out var expected) ||
            criterion.Operator is not (SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var wantTrue = criterion.Operator == SegmentCriteriaOperator.Equals ? expected : !expected;

        var rows = await BuildUnconvertedAbandonedCheckoutsQuery(db)
            .Select(ac => new { ac.CustomerId, ac.Email })
            .ToListAsync(ct);

        var matchedIds = new HashSet<Guid>();
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (row.CustomerId.HasValue && row.CustomerId.Value != Guid.Empty)
            {
                matchedIds.Add(row.CustomerId.Value);
            }
            else if (!string.IsNullOrWhiteSpace(row.Email))
            {
                emails.Add(row.Email.Trim().ToLowerInvariant());
            }
        }

        if (emails.Count > 0)
        {
            foreach (var chunk in emails.Chunk(SqlInClauseChunkSize))
            {
                var chunkEmails = chunk.ToList();
                var emailCustomerIds = await db.Customers
                    .AsNoTracking()
                    .Where(c => !c.IsAnonymized && chunkEmails.Contains(c.Email.ToLower()))
                    .Select(c => c.Id)
                    .ToListAsync(ct);

                matchedIds.UnionWith(emailCustomerIds);
            }
        }

        return new SpecialCriterionResult(true, IsNegated: !wantTrue, matchedIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialPurchasedProductAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        if (!TryConvertToGuid(criterion.Value, out var targetId) ||
            criterion.Operator is not (SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        // Resolve matching variant Product IDs (supports selecting either a ProductRootId OR a specific Product variant ID)
        var variantIds = await db.Products
            .AsNoTracking()
            .Where(p => p.Id == targetId || p.ProductRootId == targetId)
            .Select(p => p.Id)
            .Distinct()
            .ToListAsync(ct);

        if (!variantIds.Contains(targetId))
        {
            variantIds.Add(targetId);
        }

        var activeInvoices = BuildActiveInvoicesQuery(db);
        var matchedIds = new HashSet<Guid>();

        foreach (var chunk in variantIds.Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var batch = await (
                from li in db.LineItems.AsNoTracking()
                join o in db.Orders.AsNoTracking() on li.OrderId equals o.Id
                join i in activeInvoices on o.InvoiceId equals i.Id
                where o.Status != OrderStatus.Cancelled && li.ProductId.HasValue && chunkIds.Contains(li.ProductId.Value)
                select i.CustomerId)
                .Distinct()
                .ToListAsync(ct);

            matchedIds.UnionWith(batch);
        }

        return new SpecialCriterionResult(
            true,
            IsNegated: criterion.Operator == SegmentCriteriaOperator.NotContains,
            matchedIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialPurchasedSkuAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        var target = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var targetLower = target.ToLowerInvariant();
        var activeInvoices = BuildActiveInvoicesQuery(db);

        var lineQuery =
            from li in db.LineItems.AsNoTracking()
            join o in db.Orders.AsNoTracking() on li.OrderId equals o.Id
            join i in activeInvoices on o.InvoiceId equals i.Id
            where o.Status != OrderStatus.Cancelled &&
                  li.Sku != null && li.Sku != "" &&
                  (li.LineItemType == LineItemType.Product ||
                   li.LineItemType == LineItemType.Custom ||
                   li.LineItemType == LineItemType.Addon ||
                   li.LineItemType == LineItemType.GiftCard)
            select new { i.CustomerId, SkuLower = li.Sku!.ToLower() };

        IQueryable<Guid>? matchedQuery = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals =>
                lineQuery.Where(x => x.SkuLower == targetLower).Select(x => x.CustomerId),
            SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains =>
                lineQuery.Where(x => x.SkuLower.Contains(targetLower)).Select(x => x.CustomerId),
            SegmentCriteriaOperator.StartsWith =>
                lineQuery.Where(x => x.SkuLower.StartsWith(targetLower)).Select(x => x.CustomerId),
            SegmentCriteriaOperator.EndsWith =>
                lineQuery.Where(x => x.SkuLower.EndsWith(targetLower)).Select(x => x.CustomerId),
            _ => null
        };

        if (matchedQuery == null)
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var matchedIds = (await matchedQuery.Distinct().ToListAsync(ct)).ToHashSet();
        var isNegated = criterion.Operator is SegmentCriteriaOperator.NotEquals or SegmentCriteriaOperator.NotContains;

        return new SpecialCriterionResult(true, isNegated, matchedIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialPurchasedCollectionAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        if (!TryConvertToGuid(criterion.Value, out var collectionId) ||
            criterion.Operator is not (SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var variantIds = await (
            from prc in db.ProductRootCollections.AsNoTracking()
            join p in db.Products.AsNoTracking() on prc.ProductRootId equals p.ProductRootId
            where prc.CollectionId == collectionId
            select p.Id)
            .Distinct()
            .ToListAsync(ct);

        var matchedIds = new HashSet<Guid>();
        if (variantIds.Count > 0)
        {
            var activeInvoices = BuildActiveInvoicesQuery(db);
            foreach (var chunk in variantIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await (
                    from li in db.LineItems.AsNoTracking()
                    join o in db.Orders.AsNoTracking() on li.OrderId equals o.Id
                    join i in activeInvoices on o.InvoiceId equals i.Id
                    where o.Status != OrderStatus.Cancelled && li.ProductId.HasValue && chunkIds.Contains(li.ProductId.Value)
                    select i.CustomerId)
                    .Distinct()
                    .ToListAsync(ct);

                matchedIds.UnionWith(batch);
            }
        }

        return new SpecialCriterionResult(
            true,
            IsNegated: criterion.Operator == SegmentCriteriaOperator.NotContains,
            matchedIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialOrderCurrencyAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        var target = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
        if (string.IsNullOrEmpty(target) ||
            criterion.Operator is not (SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var targetLower = target.ToLowerInvariant();
        var matchedIds = (await BuildActiveInvoicesQuery(db)
            .Where(i => i.CurrencyCode != null && i.CurrencyCode.ToLower() == targetLower)
            .Select(i => i.CustomerId)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet();

        return new SpecialCriterionResult(true, IsNegated: criterion.Operator == SegmentCriteriaOperator.NotEquals, matchedIds);
    }

    private async Task<SpecialCriterionResult> EvaluateSpecialOrderChannelAsync(
        MerchelloDbContext db,
        SegmentCriteria criterion,
        CancellationToken ct)
    {
        var target = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var targetLower = target.ToLowerInvariant();
        var activeInvoices = BuildActiveInvoicesQuery(db);

        IQueryable<Guid>? matchedQuery = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals or SegmentCriteriaOperator.NotEquals =>
                activeInvoices.Where(i => i.Channel != null && i.Channel.ToLower() == targetLower).Select(i => i.CustomerId),
            SegmentCriteriaOperator.Contains or SegmentCriteriaOperator.NotContains =>
                activeInvoices.Where(i => i.Channel != null && i.Channel.ToLower().Contains(targetLower)).Select(i => i.CustomerId),
            _ => null
        };

        if (matchedQuery == null)
        {
            return new SpecialCriterionResult(false, false, []);
        }

        var matchedIds = (await matchedQuery.Distinct().ToListAsync(ct)).ToHashSet();
        var isNegated = criterion.Operator is SegmentCriteriaOperator.NotEquals or SegmentCriteriaOperator.NotContains;

        return new SpecialCriterionResult(true, isNegated, matchedIds);
    }

    private IQueryable<Invoice> BuildActiveInvoicesQuery(MerchelloDbContext db)
    {
        var query = db.Invoices.AsNoTracking().Where(i => !i.IsDeleted && !i.IsCancelled);
        if (storeContext != null)
        {
            query = query.ApplyStoreScope(storeContext, i => i.StoreId);
        }

        return query;
    }

    private IQueryable<Subscription> BuildActiveSubscriptionsQuery(MerchelloDbContext db)
    {
        var query = db.Subscriptions
            .AsNoTracking()
            .Where(s => !s.IsPaused &&
                        (s.Status == SubscriptionStatus.Active ||
                         s.Status == SubscriptionStatus.Trialing ||
                         s.Status == SubscriptionStatus.PastDue));

        if (storeContext != null)
        {
            query = query.ApplyStoreScope(storeContext, s => s.StoreId);
        }

        return query;
    }

    private IQueryable<AbandonedCheckout> BuildUnconvertedAbandonedCheckoutsQuery(MerchelloDbContext db)
    {
        var query = db.AbandonedCheckouts
            .AsNoTracking()
            .Where(ac => ac.Status == AbandonedCheckoutStatus.Abandoned ||
                         ac.Status == AbandonedCheckoutStatus.Recovered);

        if (storeContext != null)
        {
            query = query.ApplyStoreScope(storeContext, ac => ac.StoreId);
        }

        return query;
    }

    private static bool IsCustomerColumnOnlyCriteria(SegmentCriteriaSet criteriaSet)
    {
        if (criteriaSet.Criteria.Count == 0)
        {
            return true;
        }

        foreach (var criterion in criteriaSet.Criteria)
        {
            if (!Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
            {
                return true; // Unknown fields fail closed regardless of invoice joins
            }

            var isCustomerColumn = field is
                SegmentCriteriaField.DateCreated or
                SegmentCriteriaField.Email or
                SegmentCriteriaField.PreferredCulture or
                SegmentCriteriaField.AcceptsMarketing or
                SegmentCriteriaField.TaxExempt or
                SegmentCriteriaField.HasAccountTerms or
                SegmentCriteriaField.IsFlagged or
                SegmentCriteriaField.IsRegisteredMember;

            if (!isCustomerColumn)
            {
                return false;
            }
        }

        return true;
    }

    private static IQueryable<CustomerWithMetrics> BuildCustomerColumnOnlyQuery(MerchelloDbContext db)
    {
        return db.Customers
            .AsNoTracking()
            .Where(c => !c.IsAnonymized)
            .Select(c => new CustomerWithMetrics
            {
                Id = c.Id,
                Email = c.Email,
                DateCreated = c.DateCreated,
                TagsJson = c.TagsJson,
                OrderCount = 0,
                TotalSpend = 0.0,
                FirstOrderDate = null,
                LastOrderDate = null,
                Country = null,
                CountryCode = null,
                AcceptsMarketing = c.AcceptsMarketing,
                TaxExempt = c.TaxExempt,
                HasAccountTerms = c.HasAccountTerms,
                IsFlagged = c.IsFlagged,
                IsRegisteredMember = c.MemberKey != null,
                PreferredCulture = c.PreferredCulture
            });
    }

    /// <summary>
    /// Builds the base query that joins customers with their invoice aggregates.
    /// Uses LEFT JOIN so customers with no orders are included.
    /// </summary>
    private IQueryable<CustomerWithMetrics> BuildCustomerWithMetricsQuery(MerchelloDbContext db)
    {
        var activeInvoices = BuildActiveInvoicesQuery(db);

        // Keep TotalSpend as double throughout for SQLite compatibility
        var invoiceAggregates = activeInvoices
            .Select(i => new { i.CustomerId, Amount = (double)(i.TotalInStoreCurrency ?? i.Total), i.DateCreated })
            .GroupBy(i => i.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                OrderCount = g.Count(),
                TotalSpend = g.Sum(x => x.Amount)
            });

        // SQLite does not support EF's Min/Max aggregate projection translation,
        // so use correlated subqueries for first/last order dates.
        var latestInvoiceData = activeInvoices
            .GroupBy(i => i.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                FirstOrderDate = activeInvoices
                    .Where(i => i.CustomerId == g.Key)
                    .OrderBy(i => i.DateCreated)
                    .Select(i => (DateTime?)i.DateCreated)
                    .FirstOrDefault(),
                LastOrderDate = activeInvoices
                    .Where(i => i.CustomerId == g.Key)
                    .OrderByDescending(i => i.DateCreated)
                    .Select(i => (DateTime?)i.DateCreated)
                    .FirstOrDefault()
            });

        var query = from c in db.Customers.AsNoTracking().Where(c => !c.IsAnonymized)
                    join agg in invoiceAggregates on c.Id equals agg.CustomerId into aggJoin
                    from agg in aggJoin.DefaultIfEmpty()
                    join recent in latestInvoiceData on c.Id equals recent.CustomerId into recentJoin
                    from recent in recentJoin.DefaultIfEmpty()
                    select new CustomerWithMetrics
                    {
                        Id = c.Id,
                        Email = c.Email,
                        DateCreated = c.DateCreated,
                        TagsJson = c.TagsJson,
                        OrderCount = (int?)agg.OrderCount ?? 0,
                        TotalSpend = (double?)agg.TotalSpend ?? 0.0,
                        FirstOrderDate = recent.FirstOrderDate,
                        LastOrderDate = recent.LastOrderDate,
                        Country = null,
                        CountryCode = null,
                        AcceptsMarketing = c.AcceptsMarketing,
                        TaxExempt = c.TaxExempt,
                        HasAccountTerms = c.HasAccountTerms,
                        IsFlagged = c.IsFlagged,
                        IsRegisteredMember = c.MemberKey != null,
                        PreferredCulture = c.PreferredCulture
                    };

        return query;
    }

    /// <summary>
    /// Applies SQL-translatable criteria filters to the query using LINQ expressions.
    /// Fails closed when criteria cannot be parsed or reference unknown fields.
    /// </summary>
    private IQueryable<CustomerWithMetrics> ApplyCriteriaFilter(
        IQueryable<CustomerWithMetrics> query,
        SegmentCriteriaSet criteriaSet,
        DateTime utcNow)
    {
        if (criteriaSet.Criteria.Count == 0)
        {
            return query;
        }

        if (criteriaSet.MatchMode == SegmentMatchMode.All)
        {
            foreach (var criterion in criteriaSet.Criteria)
            {
                var predicate = BuildCriterionPredicate(criterion, utcNow);
                if (predicate == null)
                {
                    return query.Where(_ => false);
                }

                query = query.Where(predicate);
            }
            return query;
        }

        var combinedPredicate = BuildOrCombinedPredicate(criteriaSet.Criteria, utcNow);
        return combinedPredicate != null ? query.Where(combinedPredicate) : query.Where(_ => false);
    }

    private static List<string> ParseTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(tagsJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IQueryable<Customer> ApplyCoarseTagPreFilter(
        IQueryable<Customer> query,
        List<SegmentCriteria> tagCriteria,
        SegmentMatchMode matchMode)
        => ApplyCoarseTagPreFilterCore(query, c => c.TagsJson, tagCriteria, matchMode);

    private static IQueryable<T> ApplyCoarseTagPreFilterCore<T>(
        IQueryable<T> query,
        Expression<Func<T, string?>> tagsJsonSelector,
        List<SegmentCriteria> tagCriteria,
        SegmentMatchMode matchMode)
    {
        if (tagCriteria.Count == 0)
        {
            return query;
        }

        var param = tagsJsonSelector.Parameters[0];
        var tagsJsonExpr = tagsJsonSelector.Body;
        var toLowerMethod = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
        var containsMethod = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
        var nullConst = Expression.Constant(null, typeof(string));
        var emptyConst = Expression.Constant(string.Empty, typeof(string));
        var emptyArrayConst = Expression.Constant("[]", typeof(string));

        Expression? BuildPositiveSqlPredicate(SegmentCriteria criterion)
        {
            if (criterion.Operator == SegmentCriteriaOperator.Contains)
            {
                var rawTag = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(rawTag))
                {
                    return null;
                }

                if (rawTag.Any(ch => ch < 32 || ch > 127 || ch is '"' or '\'' or '\\' or '<' or '>' or '&' or '+'))
                {
                    return null;
                }

                var loweredTag = Expression.Constant(rawTag.ToLowerInvariant(), typeof(string));
                var notNull = Expression.NotEqual(tagsJsonExpr, nullConst);
                var loweredCol = Expression.Call(tagsJsonExpr, toLowerMethod);
                var containsCall = Expression.Call(loweredCol, containsMethod, loweredTag);
                return Expression.AndAlso(notNull, containsCall);
            }

            if (criterion.Operator == SegmentCriteriaOperator.IsNotEmpty)
            {
                var notNull = Expression.NotEqual(tagsJsonExpr, nullConst);
                var notEmpty = Expression.NotEqual(tagsJsonExpr, emptyConst);
                var notEmptyArray = Expression.NotEqual(tagsJsonExpr, emptyArrayConst);
                return Expression.AndAlso(Expression.AndAlso(notNull, notEmpty), notEmptyArray);
            }

            return null;
        }

        if (matchMode == SegmentMatchMode.All)
        {
            foreach (var criterion in tagCriteria)
            {
                var predicate = BuildPositiveSqlPredicate(criterion);
                if (predicate != null)
                {
                    query = query.Where(Expression.Lambda<Func<T, bool>>(predicate, param));
                }
            }

            return query;
        }

        Expression? combined = null;
        foreach (var criterion in tagCriteria)
        {
            var predicate = BuildPositiveSqlPredicate(criterion);
            if (predicate == null)
            {
                return query;
            }

            combined = combined == null ? predicate : Expression.OrElse(combined, predicate);
        }

        return combined != null
            ? query.Where(Expression.Lambda<Func<T, bool>>(combined, param))
            : query;
    }

    private static List<CustomerWithMetrics> ApplyTagCriteria(
        List<CustomerWithMetrics> candidates,
        List<SegmentCriteria> tagCriteria,
        SegmentMatchMode matchMode)
    {
        if (tagCriteria.Count == 0)
        {
            return candidates;
        }

        bool Matches(CustomerWithMetrics customer)
        {
            return matchMode == SegmentMatchMode.All
                ? tagCriteria.All(c => MatchesTagCriterion(customer.Tags, c))
                : tagCriteria.Any(c => MatchesTagCriterion(customer.Tags, c));
        }

        return candidates.Where(Matches).ToList();
    }

    private static bool MatchesTagCriterion(List<string> tags, SegmentCriteria criterion)
    {
        var tagValue = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim() ?? string.Empty;
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => !string.IsNullOrEmpty(tagValue) && tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.NotContains => !string.IsNullOrEmpty(tagValue) && !tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.IsEmpty => tags.Count == 0,
            SegmentCriteriaOperator.IsNotEmpty => tags.Count > 0,
            _ => false
        };
    }

    private Expression<Func<CustomerWithMetrics, bool>>? BuildOrCombinedPredicate(
        List<SegmentCriteria> criteria,
        DateTime utcNow)
    {
        Expression<Func<CustomerWithMetrics, bool>>? combined = null;

        foreach (var criterion in criteria)
        {
            var predicate = BuildCriterionPredicate(criterion, utcNow);
            if (predicate == null) continue;

            combined = combined == null ? predicate : CombineOr(combined, predicate);
        }

        return combined;
    }

    private static Expression<Func<CustomerWithMetrics, bool>> CombineOr(
        Expression<Func<CustomerWithMetrics, bool>> left,
        Expression<Func<CustomerWithMetrics, bool>> right)
    {
        var parameter = left.Parameters[0];
        var rightBody = new ParameterReplacer(right.Parameters[0], parameter).Visit(right.Body);
        var combinedBody = Expression.OrElse(left.Body, rightBody);
        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(combinedBody, parameter);
    }

    private Expression<Func<CustomerWithMetrics, bool>>? BuildCriterionPredicate(
        SegmentCriteria criterion,
        DateTime utcNow)
    {
        try
        {
            if (!Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
            {
                logger.LogWarning("Unknown segment criteria field: {Field}", criterion.Field);
                return null;
            }

            return field switch
            {
                SegmentCriteriaField.OrderCount => BuildNumericPredicate(c => c.OrderCount, criterion),
                SegmentCriteriaField.TotalSpend => BuildDecimalPredicate(c => c.TotalSpend, criterion),
                SegmentCriteriaField.AverageOrderValue => BuildAverageOrderValuePredicate(criterion),
                SegmentCriteriaField.FirstOrderDate => BuildDatePredicate(c => c.FirstOrderDate, criterion),
                SegmentCriteriaField.LastOrderDate => BuildDatePredicate(c => c.LastOrderDate, criterion),
                SegmentCriteriaField.DaysSinceLastOrder => BuildDaysSinceLastOrderPredicate(criterion, utcNow),
                SegmentCriteriaField.DateCreated => BuildNonNullableDatePredicate(c => c.DateCreated, criterion),
                SegmentCriteriaField.Email => BuildStringPredicate(c => c.Email, criterion),
                SegmentCriteriaField.Country => BuildNullableStringPredicate(c => c.Country, criterion),
                SegmentCriteriaField.CountryCode => BuildNullableStringPredicate(c => c.CountryCode, criterion),
                SegmentCriteriaField.PreferredCulture => BuildNullableStringPredicate(c => c.PreferredCulture, criterion),
                SegmentCriteriaField.AcceptsMarketing => BuildBooleanPredicate(c => c.AcceptsMarketing, criterion),
                SegmentCriteriaField.TaxExempt => BuildBooleanPredicate(c => c.TaxExempt, criterion),
                SegmentCriteriaField.HasAccountTerms => BuildBooleanPredicate(c => c.HasAccountTerms, criterion),
                SegmentCriteriaField.IsFlagged => BuildBooleanPredicate(c => c.IsFlagged, criterion),
                SegmentCriteriaField.IsRegisteredMember => BuildBooleanPredicate(c => c.IsRegisteredMember, criterion),
                _ => null
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error building predicate for criterion field {Field}", criterion.Field);
            return null;
        }
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildBooleanPredicate(
        Expression<Func<CustomerWithMetrics, bool>> selector,
        SegmentCriteria criterion)
    {
        if (!TryConvertToBool(criterion.Value, out var expected))
            return null;

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(expected);

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.Equal(property, valueExpr),
            SegmentCriteriaOperator.NotEquals => Expression.NotEqual(property, valueExpr),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    internal static bool TryParseIntValue(object? raw, out int result)
    {
        result = 0;
        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped == null) return false;

        if (unwrapped is int i) { result = i; return true; }
        if (unwrapped is long l && l >= int.MinValue && l <= int.MaxValue) { result = (int)l; return true; }
        if (unwrapped is decimal dec && dec >= int.MinValue && dec <= int.MaxValue) { result = Convert.ToInt32(dec, CultureInfo.InvariantCulture); return true; }
        if (unwrapped is double dbl && dbl >= int.MinValue && dbl <= int.MaxValue) { result = Convert.ToInt32(dbl, CultureInfo.InvariantCulture); return true; }

        if (int.TryParse(unwrapped.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
            return true;

        if (decimal.TryParse(unwrapped.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedDec) &&
            parsedDec >= int.MinValue && parsedDec <= int.MaxValue)
        {
            result = Convert.ToInt32(parsedDec, CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static bool TryParseDoubleValue(object? raw, out double result)
    {
        result = 0.0;
        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped == null) return false;

        if (unwrapped is double d) { result = d; return true; }
        if (unwrapped is float f) { result = f; return true; }
        if (unwrapped is decimal dec) { result = (double)dec; return true; }
        if (unwrapped is int i) { result = i; return true; }
        if (unwrapped is long l) { result = l; return true; }

        return double.TryParse(unwrapped.ToString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildNumericPredicate(
        Expression<Func<CustomerWithMetrics, int>> selector,
        SegmentCriteria criterion)
    {
        if (!TryParseIntValue(criterion.Value, out var value))
            return null;

        var value2 = 0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseIntValue(criterion.Value2, out value2))
            return null;

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(value);
        var value2Expr = Expression.Constant(value2);

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.Equal(property, valueExpr),
            SegmentCriteriaOperator.NotEquals => Expression.NotEqual(property, valueExpr),
            SegmentCriteriaOperator.GreaterThan => Expression.GreaterThan(property, valueExpr),
            SegmentCriteriaOperator.GreaterThanOrEqual => Expression.GreaterThanOrEqual(property, valueExpr),
            SegmentCriteriaOperator.LessThan => Expression.LessThan(property, valueExpr),
            SegmentCriteriaOperator.LessThanOrEqual => Expression.LessThanOrEqual(property, valueExpr),
            SegmentCriteriaOperator.Between => Expression.AndAlso(
                Expression.GreaterThanOrEqual(property, valueExpr),
                Expression.LessThanOrEqual(property, value2Expr)),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildDecimalPredicate(
        Expression<Func<CustomerWithMetrics, double>> selector,
        SegmentCriteria criterion)
    {
        if (!TryParseDoubleValue(criterion.Value, out var value))
            return null;

        var value2 = 0.0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseDoubleValue(criterion.Value2, out value2))
            return null;

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueLowExpr = Expression.Constant(value - DoubleComparisonEpsilon);
        var valueHighExpr = Expression.Constant(value + DoubleComparisonEpsilon);
        var value2HighExpr = Expression.Constant(value2 + DoubleComparisonEpsilon);

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.AndAlso(
                Expression.GreaterThanOrEqual(property, valueLowExpr),
                Expression.LessThanOrEqual(property, valueHighExpr)),
            SegmentCriteriaOperator.NotEquals => Expression.OrElse(
                Expression.LessThan(property, valueLowExpr),
                Expression.GreaterThan(property, valueHighExpr)),
            SegmentCriteriaOperator.GreaterThan => Expression.GreaterThan(property, valueHighExpr),
            SegmentCriteriaOperator.GreaterThanOrEqual => Expression.GreaterThanOrEqual(property, valueLowExpr),
            SegmentCriteriaOperator.LessThan => Expression.LessThan(property, valueLowExpr),
            SegmentCriteriaOperator.LessThanOrEqual => Expression.LessThanOrEqual(property, valueHighExpr),
            SegmentCriteriaOperator.Between => Expression.AndAlso(
                Expression.GreaterThanOrEqual(property, valueLowExpr),
                Expression.LessThanOrEqual(property, value2HighExpr)),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildAverageOrderValuePredicate(SegmentCriteria criterion)
    {
        if (!TryParseDoubleValue(criterion.Value, out var value))
            return null;

        var value2 = 0.0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseDoubleValue(criterion.Value2, out value2))
            return null;

        var low = value - DoubleComparisonEpsilon;
        var high = value + DoubleComparisonEpsilon;
        var high2 = value2 + DoubleComparisonEpsilon;

        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => c =>
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) >= low &&
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) <= high,
            SegmentCriteriaOperator.NotEquals => c =>
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) < low ||
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) > high,
            SegmentCriteriaOperator.GreaterThan => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) > high,
            SegmentCriteriaOperator.GreaterThanOrEqual => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) >= low,
            SegmentCriteriaOperator.LessThan => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) < low,
            SegmentCriteriaOperator.LessThanOrEqual => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) <= high,
            SegmentCriteriaOperator.Between => c =>
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) >= low &&
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) <= high2,
            _ => _ => false
        };
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildDatePredicate(
        Expression<Func<CustomerWithMetrics, DateTime?>> selector,
        SegmentCriteria criterion)
    {
        var param = selector.Parameters[0];
        var property = selector.Body;
        var hasValueProp = Expression.Property(property, "HasValue");

        if (criterion.Operator == SegmentCriteriaOperator.IsEmpty)
        {
            return Expression.Lambda<Func<CustomerWithMetrics, bool>>(Expression.Not(hasValueProp), param);
        }

        if (criterion.Operator == SegmentCriteriaOperator.IsNotEmpty)
        {
            return Expression.Lambda<Func<CustomerWithMetrics, bool>>(hasValueProp, param);
        }

        if (!TryConvertToDateTime(criterion.Value, out var parsedDate))
            return null;

        var value = parsedDate.Date;
        var value2 = DateTime.MinValue;
        if (criterion.Operator == SegmentCriteriaOperator.Between)
        {
            if (!TryConvertToDateTime(criterion.Value2, out var parsedDate2))
                return null;
            value2 = parsedDate2.Date;
        }

        var valueExpr = Expression.Constant(value);
        var value2Expr = Expression.Constant(value2);
        var valueProp = Expression.Property(property, "Value");
        var dateProp = Expression.Property(valueProp, "Date");

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.AndAlso(hasValueProp, Expression.Equal(dateProp, valueExpr)),
            SegmentCriteriaOperator.NotEquals => Expression.OrElse(Expression.Not(hasValueProp), Expression.NotEqual(dateProp, valueExpr)),
            SegmentCriteriaOperator.GreaterThan => Expression.AndAlso(hasValueProp, Expression.GreaterThan(dateProp, valueExpr)),
            SegmentCriteriaOperator.GreaterThanOrEqual => Expression.AndAlso(hasValueProp, Expression.GreaterThanOrEqual(dateProp, valueExpr)),
            SegmentCriteriaOperator.LessThan => Expression.AndAlso(hasValueProp, Expression.LessThan(dateProp, valueExpr)),
            SegmentCriteriaOperator.LessThanOrEqual => Expression.AndAlso(hasValueProp, Expression.LessThanOrEqual(dateProp, valueExpr)),
            SegmentCriteriaOperator.Between => Expression.AndAlso(
                hasValueProp,
                Expression.AndAlso(
                    Expression.GreaterThanOrEqual(dateProp, valueExpr),
                    Expression.LessThanOrEqual(dateProp, value2Expr))),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildNonNullableDatePredicate(
        Expression<Func<CustomerWithMetrics, DateTime>> selector,
        SegmentCriteria criterion)
    {
        if (!TryConvertToDateTime(criterion.Value, out var parsedDate))
            return null;

        var value = parsedDate.Date;
        var value2 = DateTime.MinValue;
        if (criterion.Operator == SegmentCriteriaOperator.Between)
        {
            if (!TryConvertToDateTime(criterion.Value2, out var parsedDate2))
                return null;
            value2 = parsedDate2.Date;
        }

        var param = selector.Parameters[0];
        var property = selector.Body;
        var dateProp = Expression.Property(property, "Date");
        var valueExpr = Expression.Constant(value);
        var value2Expr = Expression.Constant(value2);

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.Equal(dateProp, valueExpr),
            SegmentCriteriaOperator.NotEquals => Expression.NotEqual(dateProp, valueExpr),
            SegmentCriteriaOperator.GreaterThan => Expression.GreaterThan(dateProp, valueExpr),
            SegmentCriteriaOperator.GreaterThanOrEqual => Expression.GreaterThanOrEqual(dateProp, valueExpr),
            SegmentCriteriaOperator.LessThan => Expression.LessThan(dateProp, valueExpr),
            SegmentCriteriaOperator.LessThanOrEqual => Expression.LessThanOrEqual(dateProp, valueExpr),
            SegmentCriteriaOperator.Between => Expression.AndAlso(
                Expression.GreaterThanOrEqual(dateProp, valueExpr),
                Expression.LessThanOrEqual(dateProp, value2Expr)),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildDaysSinceLastOrderPredicate(
        SegmentCriteria criterion,
        DateTime utcNow)
    {
        if (!TryParseIntValue(criterion.Value, out var days))
            return null;

        var days2 = 0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseIntValue(criterion.Value2, out days2))
            return null;

        var cutoffDate = utcNow.AddDays(-days).Date;
        var cutoffDate2 = utcNow.AddDays(-days2).Date;

        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date == cutoffDate,
            SegmentCriteriaOperator.NotEquals => c => c.LastOrderDate == null || c.LastOrderDate.Value.Date != cutoffDate,
            SegmentCriteriaOperator.GreaterThan => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date < cutoffDate,
            SegmentCriteriaOperator.GreaterThanOrEqual => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date <= cutoffDate,
            SegmentCriteriaOperator.LessThan => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date > cutoffDate,
            SegmentCriteriaOperator.LessThanOrEqual => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date >= cutoffDate,
            SegmentCriteriaOperator.Between => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date <= cutoffDate && c.LastOrderDate.Value.Date >= cutoffDate2,
            _ => _ => false
        };
    }

    private static Expression<Func<CustomerWithMetrics, bool>> BuildStringPredicate(
        Expression<Func<CustomerWithMetrics, string>> selector,
        SegmentCriteria criterion)
    {
        var value = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim() ?? "";
        var valueLower = value.ToLowerInvariant();

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(valueLower);

        var toLowerMethod = typeof(string).GetMethod("ToLower", Type.EmptyTypes)!;
        var propertyLower = Expression.Call(property, toLowerMethod);

        var containsMethod = typeof(string).GetMethod("Contains", [typeof(string)])!;
        var startsWithMethod = typeof(string).GetMethod("StartsWith", [typeof(string)])!;
        var endsWithMethod = typeof(string).GetMethod("EndsWith", [typeof(string)])!;
        var isNullOrEmptyMethod = typeof(string).GetMethod("IsNullOrEmpty", [typeof(string)])!;

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.Equal(propertyLower, valueExpr),
            SegmentCriteriaOperator.NotEquals => Expression.NotEqual(propertyLower, valueExpr),
            SegmentCriteriaOperator.Contains => Expression.Call(propertyLower, containsMethod, valueExpr),
            SegmentCriteriaOperator.NotContains => Expression.Not(Expression.Call(propertyLower, containsMethod, valueExpr)),
            SegmentCriteriaOperator.StartsWith => Expression.Call(propertyLower, startsWithMethod, valueExpr),
            SegmentCriteriaOperator.EndsWith => Expression.Call(propertyLower, endsWithMethod, valueExpr),
            SegmentCriteriaOperator.IsEmpty => Expression.Call(isNullOrEmptyMethod, property),
            SegmentCriteriaOperator.IsNotEmpty => Expression.Not(Expression.Call(isNullOrEmptyMethod, property)),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private static Expression<Func<CustomerWithMetrics, bool>> BuildNullableStringPredicate(
        Expression<Func<CustomerWithMetrics, string?>> selector,
        SegmentCriteria criterion)
    {
        var value = criterion.Value.UnwrapJsonElement()?.ToString()?.Trim() ?? "";
        var valueLower = value.ToLowerInvariant();

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(valueLower);
        var nullExpr = Expression.Constant(null, typeof(string));

        var isNotNull = Expression.NotEqual(property, nullExpr);
        var isNull = Expression.Equal(property, nullExpr);

        var toLowerMethod = typeof(string).GetMethod("ToLower", Type.EmptyTypes)!;
        var propertyLower = Expression.Call(property, toLowerMethod);

        var containsMethod = typeof(string).GetMethod("Contains", [typeof(string)])!;
        var startsWithMethod = typeof(string).GetMethod("StartsWith", [typeof(string)])!;
        var endsWithMethod = typeof(string).GetMethod("EndsWith", [typeof(string)])!;
        var isNullOrEmptyMethod = typeof(string).GetMethod("IsNullOrEmpty", [typeof(string)])!;

        Expression body = criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => Expression.AndAlso(isNotNull, Expression.Equal(propertyLower, valueExpr)),
            SegmentCriteriaOperator.NotEquals => Expression.OrElse(isNull, Expression.NotEqual(propertyLower, valueExpr)),
            SegmentCriteriaOperator.Contains => Expression.AndAlso(isNotNull, Expression.Call(propertyLower, containsMethod, valueExpr)),
            SegmentCriteriaOperator.NotContains => Expression.OrElse(isNull, Expression.Not(Expression.Call(propertyLower, containsMethod, valueExpr))),
            SegmentCriteriaOperator.StartsWith => Expression.AndAlso(isNotNull, Expression.Call(propertyLower, startsWithMethod, valueExpr)),
            SegmentCriteriaOperator.EndsWith => Expression.AndAlso(isNotNull, Expression.Call(propertyLower, endsWithMethod, valueExpr)),
            SegmentCriteriaOperator.IsEmpty => Expression.Call(isNullOrEmptyMethod, property),
            SegmentCriteriaOperator.IsNotEmpty => Expression.Not(Expression.Call(isNullOrEmptyMethod, property)),
            _ => Expression.Constant(false)
        };

        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(body, param);
    }

    private async Task<List<Guid>?> TryEvaluateSpendCriteriaInMemoryAsync(
        SegmentCriteriaSet criteriaSet,
        CancellationToken ct)
    {
        var hasSpendCriterion = criteriaSet.Criteria.Any(c =>
            string.Equals(c.Field, nameof(SegmentCriteriaField.TotalSpend), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Field, nameof(SegmentCriteriaField.AverageOrderValue), StringComparison.OrdinalIgnoreCase));
        if (!hasSpendCriterion)
        {
            return null;
        }

        List<string> distinctCurrencies;
        bool hasRefunds;
        using (var probeScope = efCoreScopeProvider.CreateScope())
        {
            (distinctCurrencies, hasRefunds) = await probeScope.ExecuteWithContextAsync(async db =>
            {
                var scopedInvoices = BuildActiveInvoicesQuery(db);
                var pairs = await scopedInvoices
                    .Select(i => new
                    {
                        HasStoreTotal = i.TotalInStoreCurrency != null,
                        i.StoreCurrencyCode,
                        i.CurrencyCode
                    })
                    .Distinct()
                    .ToListAsync(ct);

                var currencies = pairs
                    .Select(p => CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                        p.HasStoreTotal,
                        p.StoreCurrencyCode,
                        p.CurrencyCode))
                    .Where(c => !string.IsNullOrEmpty(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var anyRefunds = await CustomerSpendMathHelper.HasAnyRefundsOnInvoicesAsync(db, scopedInvoices, ct);
                return (currencies, anyRefunds);
            });
            probeScope.Complete();
        }

        var targetCurrency = await ResolveTargetCurrencyCodeAsync(distinctCurrencies.FirstOrDefault(), ct);
        var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;
        var needsConversion =
            !string.IsNullOrEmpty(targetCurrency) &&
            exchangeRateCache != null &&
            (distinctCurrencies.Count > 1 ||
             (!isConcreteStoreScope && distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase))));

        if (!needsConversion && !hasRefunds)
        {
            return null;
        }

        var rates = needsConversion
            ? await ResolveConversionRatesAsync(distinctCurrencies, targetCurrency!, ct)
            : new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);

        var needsSubscriptions = criteriaSet.Criteria.Any(c =>
            string.Equals(c.Field, nameof(SegmentCriteriaField.HasActiveSubscription), StringComparison.OrdinalIgnoreCase));
        var needsAbandoned = criteriaSet.Criteria.Any(c =>
            string.Equals(c.Field, nameof(SegmentCriteriaField.HasAbandonedCheckout), StringComparison.OrdinalIgnoreCase));
        var needsPurchases = criteriaSet.Criteria.Any(c =>
            string.Equals(c.Field, nameof(SegmentCriteriaField.PurchasedProduct), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Field, nameof(SegmentCriteriaField.PurchasedSku), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Field, nameof(SegmentCriteriaField.PurchasedCollection), StringComparison.OrdinalIgnoreCase));

        using var dataScope = efCoreScopeProvider.CreateScope();
        var matchedIds = await dataScope.ExecuteWithContextAsync(async db =>
        {
            var customerRows = await db.Customers
                .AsNoTracking()
                .Where(c => !c.IsAnonymized)
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.Id)
                .Select(c => new
                {
                    c.Id,
                    c.Email,
                    c.DateCreated,
                    c.TagsJson,
                    c.AcceptsMarketing,
                    c.TaxExempt,
                    c.HasAccountTerms,
                    c.IsFlagged,
                    HasMember = c.MemberKey != null,
                    c.PreferredCulture
                })
                .ToListAsync(ct);

            var scopedInvoices = BuildActiveInvoicesQuery(db);
            var invoiceRows = await scopedInvoices
                .Select(i => new
                {
                    i.Id,
                    i.CustomerId,
                    i.Total,
                    i.TotalInStoreCurrency,
                    i.DateCreated,
                    i.StoreCurrencyCode,
                    i.CurrencyCode,
                    i.Channel,
                    Country = i.BillingAddress.Country,
                    CountryCode = i.BillingAddress.CountryCode,
                    ShippingCountry = i.ShippingAddress.Country,
                    ShippingCountryCode = i.ShippingAddress.CountryCode
                })
                .ToListAsync(ct);

            var refundsByInvoice = hasRefunds
                ? await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(
                    db,
                    invoiceRows.Select(i => i.Id).ToList(),
                    ct)
                : new Dictionary<Guid, List<CustomerSpendMathHelper.RefundPaymentRow>>();

            var addressRows = await db.CustomerAddresses
                .AsNoTracking()
                .Select(a => new { a.CustomerId, a.IsDefault, a.DateUpdated, a.Country, a.CountryCode })
                .ToListAsync(ct);

            var bestAddress = addressRows
                .GroupBy(a => a.CustomerId)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(a => a.IsDefault).ThenByDescending(a => a.DateUpdated).First());

            HashSet<Guid> activeSubCustomers = needsSubscriptions
                ? (await BuildActiveSubscriptionsQuery(db).Select(s => s.CustomerId).Distinct().ToListAsync(ct)).ToHashSet()
                : [];

            HashSet<Guid> abandonedCustomerIds = [];
            HashSet<string> abandonedEmails = new(StringComparer.OrdinalIgnoreCase);
            if (needsAbandoned)
            {
                var abRows = await BuildUnconvertedAbandonedCheckoutsQuery(db)
                    .Select(a => new { a.CustomerId, a.Email })
                    .ToListAsync(ct);
                foreach (var ab in abRows)
                {
                    if (ab.CustomerId.HasValue && ab.CustomerId.Value != Guid.Empty)
                    {
                        abandonedCustomerIds.Add(ab.CustomerId.Value);
                    }
                    else if (!string.IsNullOrWhiteSpace(ab.Email))
                    {
                        abandonedEmails.Add(ab.Email.Trim().ToLowerInvariant());
                    }
                }
            }

            var purchasedProductsByCustomer = new Dictionary<Guid, HashSet<Guid>>();
            var purchasedSkusByCustomer = new Dictionary<Guid, HashSet<string>>();
            var purchasedCollectionsByCustomer = new Dictionary<Guid, HashSet<Guid>>();

            if (needsPurchases)
            {
                var lineRows = await (
                    from li in db.LineItems.AsNoTracking()
                    join o in db.Orders.AsNoTracking() on li.OrderId equals o.Id
                    join i in scopedInvoices on o.InvoiceId equals i.Id
                    where o.Status != OrderStatus.Cancelled &&
                          (li.LineItemType == LineItemType.Product ||
                           li.LineItemType == LineItemType.Custom ||
                           li.LineItemType == LineItemType.Addon ||
                           li.LineItemType == LineItemType.GiftCard)
                    select new { i.CustomerId, li.ProductId, li.Sku })
                    .ToListAsync(ct);

                var allProductIds = lineRows.Where(x => x.ProductId.HasValue).Select(x => x.ProductId!.Value).Distinct().ToList();
                var productToRoot = new Dictionary<Guid, Guid>();
                foreach (var chunk in allProductIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var map = await db.Products.AsNoTracking()
                        .Where(p => chunkIds.Contains(p.Id))
                        .Select(p => new { p.Id, p.ProductRootId })
                        .ToListAsync(ct);
                    foreach (var m in map) productToRoot[m.Id] = m.ProductRootId;
                }

                var allRootIds = productToRoot.Values.Distinct().ToList();
                var rootToCollections = new Dictionary<Guid, List<Guid>>();
                foreach (var chunk in allRootIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var map = await db.ProductRootCollections.AsNoTracking()
                        .Where(prc => chunkIds.Contains(prc.ProductRootId))
                        .Select(prc => new { prc.ProductRootId, prc.CollectionId })
                        .ToListAsync(ct);
                    foreach (var m in map)
                    {
                        if (!rootToCollections.TryGetValue(m.ProductRootId, out var list))
                        {
                            list = [];
                            rootToCollections[m.ProductRootId] = list;
                        }
                        list.Add(m.CollectionId);
                    }
                }

                foreach (var row in lineRows)
                {
                    if (row.ProductId.HasValue && row.ProductId.Value != Guid.Empty)
                    {
                        if (!purchasedProductsByCustomer.TryGetValue(row.CustomerId, out var set))
                        {
                            set = [];
                            purchasedProductsByCustomer[row.CustomerId] = set;
                        }
                        set.Add(row.ProductId.Value);

                        if (productToRoot.TryGetValue(row.ProductId.Value, out var rootId))
                        {
                            set.Add(rootId);
                            if (rootToCollections.TryGetValue(rootId, out var cols))
                            {
                                if (!purchasedCollectionsByCustomer.TryGetValue(row.CustomerId, out var cset))
                                {
                                    cset = [];
                                    purchasedCollectionsByCustomer[row.CustomerId] = cset;
                                }
                                cset.UnionWith(cols);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(row.Sku))
                    {
                        if (!purchasedSkusByCustomer.TryGetValue(row.CustomerId, out var sset))
                        {
                            sset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            purchasedSkusByCustomer[row.CustomerId] = sset;
                        }
                        sset.Add(row.Sku.Trim());
                    }
                }
            }

            var invoicesByCustomer = invoiceRows
                .GroupBy(i => i.CustomerId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var utcToday = DateTime.UtcNow.Date;
            List<Guid> matches = [];

            foreach (var c in customerRows)
            {
                invoicesByCustomer.TryGetValue(c.Id, out var custInvoices);
                var orderCount = custInvoices?.Count ?? 0;
                decimal totalSpend = 0m;
                var convertibleOrderCount = 0;

                if (custInvoices is { Count: > 0 })
                {
                    foreach (var x in custInvoices)
                    {
                        refundsByInvoice.TryGetValue(x.Id, out var refunds);
                        var netAmount = CustomerSpendMathHelper.ComputeNetInvoiceSpend(
                            x.Total,
                            x.TotalInStoreCurrency,
                            x.StoreCurrencyCode,
                            x.CurrencyCode,
                            refunds);

                        if (!CustomerSpendMathHelper.IsOrderWithSpend(refunds))
                        {
                            continue;
                        }

                        if (!needsConversion || string.IsNullOrEmpty(targetCurrency))
                        {
                            totalSpend += netAmount;
                            convertibleOrderCount++;
                        }
                        else
                        {
                            var spendCurrency = CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                                x.TotalInStoreCurrency.HasValue,
                                x.StoreCurrencyCode,
                                x.CurrencyCode);
                            if (TryConvertAmount(netAmount, spendCurrency, targetCurrency, rates, out var converted))
                            {
                                totalSpend += converted;
                                convertibleOrderCount++;
                            }
                        }
                    }
                }

                var firstOrderDate = custInvoices is { Count: > 0 } ? custInvoices.Min(x => x.DateCreated) : (DateTime?)null;
                var lastOrderDate = custInvoices is { Count: > 0 } ? custInvoices.Max(x => x.DateCreated) : (DateTime?)null;
                var latestInv = custInvoices?.OrderByDescending(x => x.DateCreated).FirstOrDefault();
                bestAddress.TryGetValue(c.Id, out var fallbackAddr);

                var normalizedEmail = c.Email?.Trim().ToLowerInvariant();
                var hasAb = abandonedCustomerIds.Contains(c.Id) ||
                            (!string.IsNullOrEmpty(normalizedEmail) && abandonedEmails.Contains(normalizedEmail));

                var metrics = new CustomerMetrics
                {
                    OrderCount = orderCount,
                    ConvertibleOrderCount = convertibleOrderCount,
                    TotalSpend = totalSpend,
                    FirstOrderDate = firstOrderDate,
                    LastOrderDate = lastOrderDate,
                    DaysSinceLastOrder = lastOrderDate != null ? (utcToday - lastOrderDate.Value.Date).Days : null,
                    DateCreated = c.DateCreated,
                    Email = c.Email,
                    Country = FirstNonEmpty(latestInv?.Country, latestInv?.ShippingCountry, fallbackAddr?.Country),
                    CountryCode = FirstNonEmpty(latestInv?.CountryCode, latestInv?.ShippingCountryCode, fallbackAddr?.CountryCode),
                    Tags = ParseTags(c.TagsJson),
                    AcceptsMarketing = c.AcceptsMarketing,
                    TaxExempt = c.TaxExempt,
                    HasAccountTerms = c.HasAccountTerms,
                    IsFlagged = c.IsFlagged,
                    IsRegisteredMember = c.HasMember,
                    PreferredCulture = c.PreferredCulture,
                    HasActiveSubscription = activeSubCustomers.Contains(c.Id),
                    HasAbandonedCheckout = hasAb,
                    PurchasedProductIds = purchasedProductsByCustomer.GetValueOrDefault(c.Id) ?? [],
                    PurchasedSkus = purchasedSkusByCustomer.GetValueOrDefault(c.Id) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    PurchasedCollectionIds = purchasedCollectionsByCustomer.GetValueOrDefault(c.Id) ?? [],
                    OrderCurrencies = custInvoices != null
                        ? custInvoices.Select(i => i.CurrencyCode?.Trim().ToUpperInvariant()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    OrderChannels = custInvoices != null
                        ? custInvoices.Select(i => i.Channel?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                };

                if (EvaluateCriteriaSet(criteriaSet, metrics))
                {
                    matches.Add(c.Id);
                }
            }

            return matches;
        });
        dataScope.Complete();

        return matchedIds;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private async Task<string?> ResolveTargetCurrencyCodeAsync(string? fallbackCurrency, CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        return string.IsNullOrWhiteSpace(fallbackCurrency) ? null : fallbackCurrency.Trim().ToUpperInvariant();
    }

    private async Task<Dictionary<string, decimal?>> ResolveConversionRatesAsync(
        IReadOnlyCollection<string> currencies,
        string targetCurrency,
        CancellationToken ct)
    {
        var rates = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
        foreach (var currency in currencies)
        {
            if (string.IsNullOrWhiteSpace(currency) ||
                string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            {
                rates[currency] = 1m;
                continue;
            }

            if (exchangeRateCache == null)
            {
                rates[currency] = null;
                continue;
            }

            var rate = await exchangeRateCache.GetRateAsync(currency, targetCurrency, ct);
            if (rate is null or <= 0m)
            {
                logger.LogWarning(
                    "Unable to convert segment spend from {FromCurrency} to {ToCurrency}: exchange rate unavailable; excluding unconvertible foreign spend.",
                    currency,
                    targetCurrency);
                rates[currency] = null;
            }
            else
            {
                rates[currency] = rate.Value;
            }
        }

        return rates;
    }

    private static bool TryConvertAmount(
        decimal amount,
        string currency,
        string targetCurrency,
        Dictionary<string, decimal?> rates,
        out decimal converted)
    {
        if (string.IsNullOrWhiteSpace(currency) ||
            string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            converted = amount;
            return true;
        }

        if (rates.TryGetValue(currency, out var rate) && rate is > 0m)
        {
            converted = amount * rate.Value;
            return true;
        }

        converted = 0m;
        return false;
    }
}
