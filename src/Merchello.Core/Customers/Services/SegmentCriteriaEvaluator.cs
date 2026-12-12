using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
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
                SupportedOperators = GetNumericOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.TotalSpend,
                Label = "Total Spend",
                Description = "Lifetime spend amount",
                ValueType = CriteriaValueType.Currency,
                SupportedOperators = GetNumericOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.AverageOrderValue,
                Label = "Average Order Value",
                Description = "Average order amount",
                ValueType = CriteriaValueType.Currency,
                SupportedOperators = GetNumericOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.FirstOrderDate,
                Label = "First Order Date",
                Description = "Date of first order (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.LastOrderDate,
                Label = "Last Order Date",
                Description = "Date of most recent order (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.DaysSinceLastOrder,
                Label = "Days Since Last Order",
                Description = "Days since last purchase",
                ValueType = CriteriaValueType.Number,
                SupportedOperators = GetNumericOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.DateCreated,
                Label = "Customer Since",
                Description = "Account creation date (UTC)",
                ValueType = CriteriaValueType.Date,
                SupportedOperators = GetDateOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Email,
                Label = "Email",
                Description = "Customer email address",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetStringOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Country,
                Label = "Country",
                Description = "Billing/shipping country",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetStringOperators()
            },
            new CriteriaFieldMetadata
            {
                Field = SegmentCriteriaField.Tag,
                Label = "Customer Tag",
                Description = "Check if customer has specific tag",
                ValueType = CriteriaValueType.String,
                SupportedOperators = GetTagOperators()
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

            SegmentCriteriaField.Tag => GetTagOperators(),

            _ => []
        };
    }

    /// <summary>
    /// Gets customer metrics for criteria evaluation.
    /// All dates are stored and compared in UTC.
    /// </summary>
    private async Task<CustomerMetrics?> GetCustomerMetricsAsync(Guid customerId, CancellationToken ct)
    {
        var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;

        Customer? customer;
        List<(decimal Amount, DateTime DateCreated, string StoreCurrencyCode, string CurrencyCode, string? Country)> invoiceStats;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customer, invoiceStats) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundCustomer = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId && !c.IsAnonymized)
                    .OrderBy(c => c.Id)
                    .FirstOrDefaultAsync(ct);

                if (foundCustomer == null)
                    return ((Customer?)null, new List<(decimal, DateTime, string, string, string?)>());

                var invoiceQuery = db.Invoices
                    .AsNoTracking()
                    .Where(i => i.CustomerId == customerId && !i.IsDeleted && !i.IsCancelled);

                if (isConcreteStoreScope)
                {
                    invoiceQuery = invoiceQuery.ApplyStoreScope(storeContext, i => i.StoreId);
                }

                // Compute aggregates in memory because SQLite does not support EF's Min/Max/decimal Sum projections.
                var rows = await invoiceQuery
                    .Select(i => new
                    {
                        Amount = i.TotalInStoreCurrency ?? i.Total,
                        i.DateCreated,
                        i.StoreCurrencyCode,
                        i.CurrencyCode,
                        Country = i.BillingAddress.Country
                    })
                    .ToListAsync(ct);

                var mapped = rows
                    .Select(r => (r.Amount, r.DateCreated, r.StoreCurrencyCode, r.CurrencyCode, (string?)r.Country))
                    .ToList();

                return (foundCustomer, mapped);
            });
            scope.Complete();
        }

        if (customer == null)
            return null;

        var orderCount = invoiceStats.Count;
        decimal totalSpend;

        if (!isConcreteStoreScope && invoiceStats.Count > 0)
        {
            var distinctCurrencies = invoiceStats
                .Select(x => NormalizeCurrencyCode(x.StoreCurrencyCode, x.CurrencyCode))
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var targetCurrency = await ResolveTargetCurrencyCodeAsync(distinctCurrencies.FirstOrDefault(), ct);
            var needsConversion =
                !string.IsNullOrEmpty(targetCurrency) &&
                (distinctCurrencies.Count > 1 ||
                 distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase)));

            if (needsConversion && exchangeRateCache != null)
            {
                var rates = await ResolveConversionRatesAsync(distinctCurrencies, targetCurrency!, ct);
                totalSpend = invoiceStats.Sum(x => ConvertAmount(
                    x.Amount,
                    NormalizeCurrencyCode(x.StoreCurrencyCode, x.CurrencyCode),
                    targetCurrency!,
                    rates));
            }
            else
            {
                totalSpend = invoiceStats.Sum(x => x.Amount);
            }
        }
        else
        {
            totalSpend = invoiceStats.Sum(x => x.Amount);
        }

        var firstOrderDate = invoiceStats.Count > 0 ? invoiceStats.Min(x => x.DateCreated) : (DateTime?)null;
        var lastOrderDate = invoiceStats.Count > 0 ? invoiceStats.Max(x => x.DateCreated) : (DateTime?)null;
        var recentCountry = invoiceStats
            .OrderByDescending(x => x.DateCreated)
            .Select(x => x.Country)
            .FirstOrDefault();

        return new CustomerMetrics
        {
            OrderCount = orderCount,
            TotalSpend = totalSpend,
            FirstOrderDate = firstOrderDate,
            LastOrderDate = lastOrderDate,
            DaysSinceLastOrder = lastOrderDate != null
                ? (DateTime.UtcNow.Date - lastOrderDate.Value.Date).Days
                : null,
            DateCreated = customer.DateCreated,
            Email = customer.Email,
            Country = recentCountry,
            Tags = customer.Tags
        };
    }

    private bool EvaluateCriterion(SegmentCriteria criterion, CustomerMetrics metrics)
    {
        try
        {
            // Special handling for Tag criteria
            if (criterion.Field.Equals("Tag", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateTagCriterion(criterion, metrics);
            }

            // Parse field name to enum
            if (!Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
            {
                logger.LogWarning("Unknown segment criteria field: {Field}", criterion.Field);
                return false;
            }

            var fieldValue = GetFieldValue(field, metrics);
            return EvaluateOperator(criterion.Operator, fieldValue, criterion.Value, criterion.Value2);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error evaluating criterion for field {Field}", criterion.Field);
            return false;
        }
    }

    private static bool EvaluateTagCriterion(SegmentCriteria criterion, CustomerMetrics metrics)
    {
        var tagValue = criterion.Value.UnwrapJsonElement()?.ToString() ?? "";
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => metrics.Tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.NotContains => !metrics.Tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.IsEmpty => metrics.Tags.Count == 0,
            SegmentCriteriaOperator.IsNotEmpty => metrics.Tags.Count > 0,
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
                fieldValue?.ToString()?.Contains(unwrappedCriteriaValue?.ToString() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            SegmentCriteriaOperator.NotContains =>
                !(fieldValue?.ToString()?.Contains(unwrappedCriteriaValue?.ToString() ?? "", StringComparison.OrdinalIgnoreCase) ?? false),
            SegmentCriteriaOperator.StartsWith =>
                fieldValue?.ToString()?.StartsWith(unwrappedCriteriaValue?.ToString() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            SegmentCriteriaOperator.EndsWith =>
                fieldValue?.ToString()?.EndsWith(unwrappedCriteriaValue?.ToString() ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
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

        // Try numeric comparison
        if (TryConvertToDecimal(a, out var decA) && TryConvertToDecimal(b, out var decB))
            return decA == decB;

        // Try date comparison (aligned to UTC calendar date to match SQL .Date semantics)
        if (TryConvertToDateTime(a, out var dateA) && TryConvertToDateTime(b, out var dateB))
            return dateA.Date == dateB.Date;

        // String comparison
        return string.Equals(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCompare(object? a, object? b, out int comparison)
    {
        a = a.UnwrapJsonElement();
        b = b.UnwrapJsonElement();

        // Ordered comparisons against null must fail closed (never match < or <=)
        if (a == null || b == null)
        {
            comparison = 0;
            return false;
        }

        // Try numeric comparison
        if (TryConvertToDecimal(a, out var decA) && TryConvertToDecimal(b, out var decB))
        {
            comparison = decA.CompareTo(decB);
            return true;
        }

        // Try date comparison (aligned to calendar date to match SQL .Date semantics)
        if (TryConvertToDateTime(a, out var dateA) && TryConvertToDateTime(b, out var dateB))
        {
            comparison = dateA.Date.CompareTo(dateB.Date);
            return true;
        }

        // If either side is numeric or a date and the other failed to parse, fail closed
        if (a is decimal or int or long or double or float or DateTime or DateTimeOffset)
        {
            comparison = 0;
            return false;
        }

        // String comparison
        comparison = string.Compare(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static bool TryConvertToDecimal(object? value, out decimal result)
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

    private static bool TryConvertToDateTime(object? value, out DateTime result)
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

    private static List<SegmentCriteriaOperator> GetTagOperators() =>
    [
        SegmentCriteriaOperator.Contains,
        SegmentCriteriaOperator.NotContains,
        SegmentCriteriaOperator.IsEmpty,
        SegmentCriteriaOperator.IsNotEmpty
    ];

    // =====================================================
    // SQL-Based Criteria Evaluation (High Performance)
    // =====================================================

    /// <inheritdoc />
    public async Task<PaginatedList<Guid>> QueryMatchingCustomersAsync(
        SegmentCriteriaSet criteriaSet,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        if (criteriaSet.Criteria.Count == 0)
            return new PaginatedList<Guid>([], 0, page, pageSize);

        // In All-Stores mode with multi-currency invoices, normalize spend to a single target currency before evaluating spend criteria.
        var multiCurrencyMatches = await TryEvaluateMultiCurrencyAllStoresAsync(criteriaSet, ct);
        if (multiCurrencyMatches != null)
        {
            var pageIds = multiCurrencyMatches
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();
            return new PaginatedList<Guid>(pageIds, multiCurrencyMatches.Count, page, pageSize);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var utcNow = DateTime.UtcNow;

            // Split tag criteria (handled in-memory)
            var (nonTagCriteria, tagCriteria) = SplitTagCriteria(criteriaSet);

            // Fast path: tag-only criteria do not need invoice aggregate LEFT JOINs
            if (tagCriteria.Count > 0 && nonTagCriteria.Criteria.Count == 0)
            {
                var tagOnlyQuery = ApplyCoarseTagPreFilter(
                    db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
                    tagCriteria,
                    criteriaSet.MatchMode);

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

                var tagOnlyMatches = ApplyTagCriteria(tagOnlyCandidates, tagCriteria, criteriaSet.MatchMode);
                var tagOnlyIds = tagOnlyMatches
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(c => c.Id)
                    .ToList();

                return new PaginatedList<Guid>(tagOnlyIds, tagOnlyMatches.Count, page, pageSize);
            }

            // Build base query with LEFT JOIN aggregates
            var baseQuery = BuildCustomerWithMetricsQuery(db);
            var filteredQuery = ApplyCriteriaFilter(baseQuery, nonTagCriteria, utcNow);

            // Materialize candidates when tag criteria are present alongside non-tag criteria
            if (tagCriteria.Count > 0)
            {
                if (criteriaSet.MatchMode == SegmentMatchMode.Any)
                {
                    var nonTagMatches = await filteredQuery
                        .Select(c => new { c.Id, c.DateCreated })
                        .ToListAsync(ct);

                    var tagCandidateQuery = ApplyCoarseTagPreFilter(
                        db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
                        tagCriteria,
                        SegmentMatchMode.Any);

                    var tagCandidates = await tagCandidateQuery
                        .Select(c => new CustomerWithMetrics
                        {
                            Id = c.Id,
                            DateCreated = c.DateCreated,
                            TagsJson = c.TagsJson
                        })
                        .ToListAsync(ct);

                    foreach (var c in tagCandidates)
                    {
                        c.Tags = ParseTags(c.TagsJson);
                    }

                    var tagMatches = ApplyTagCriteria(tagCandidates, tagCriteria, SegmentMatchMode.Any);
                    var union = new Dictionary<Guid, DateTime>();

                    foreach (var m in nonTagMatches)
                    {
                        union[m.Id] = m.DateCreated;
                    }

                    foreach (var m in tagMatches)
                    {
                        union[m.Id] = m.DateCreated;
                    }

                    var ordered = union
                        .OrderBy(kv => kv.Value)
                        .ThenBy(kv => kv.Key)
                        .Select(kv => kv.Key)
                        .ToList();

                    var unionCount = ordered.Count;
                    var unionIds = ordered
                        .Skip((page - 1) * pageSize)
                        .Take(pageSize)
                        .ToList();

                    return new PaginatedList<Guid>(unionIds, unionCount, page, pageSize);
                }

                var preFilteredCandidatesQuery = ApplyCoarseTagPreFilter(
                    filteredQuery,
                    tagCriteria,
                    SegmentMatchMode.All);

                var candidates = await preFilteredCandidatesQuery
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .Select(c => new CustomerWithMetrics
                    {
                        Id = c.Id,
                        DateCreated = c.DateCreated,
                        TagsJson = c.TagsJson
                    })
                    .ToListAsync(ct);

                foreach (var c in candidates)
                {
                    c.Tags = ParseTags(c.TagsJson);
                }

                var filtered = ApplyTagCriteria(candidates, tagCriteria, SegmentMatchMode.All);
                var totalCount = filtered.Count;
                var customerIds = filtered
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(c => c.Id)
                    .ToList();

                return new PaginatedList<Guid>(customerIds, totalCount, page, pageSize);
            }

            // No tag criteria: keep SQL path
            var total = await filteredQuery.CountAsync(ct);
            var ids = await filteredQuery
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(c => c.Id)
                .ToListAsync(ct);

            return new PaginatedList<Guid>(ids, total, page, pageSize);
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

        var multiCurrencyMatches = await TryEvaluateMultiCurrencyAllStoresAsync(criteriaSet, ct);
        if (multiCurrencyMatches != null)
        {
            return multiCurrencyMatches.Count;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var utcNow = DateTime.UtcNow;
            var (nonTagCriteria, tagCriteria) = SplitTagCriteria(criteriaSet);

            // Fast path: tag-only criteria do not need invoice aggregate LEFT JOINs
            if (tagCriteria.Count > 0 && nonTagCriteria.Criteria.Count == 0)
            {
                var tagOnlyQuery = ApplyCoarseTagPreFilter(
                    db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
                    tagCriteria,
                    criteriaSet.MatchMode);

                var tagOnlyCandidates = await tagOnlyQuery
                    .Select(c => new CustomerWithMetrics { Id = c.Id, TagsJson = c.TagsJson })
                    .ToListAsync(ct);

                foreach (var c in tagOnlyCandidates)
                {
                    c.Tags = ParseTags(c.TagsJson);
                }

                return ApplyTagCriteria(tagOnlyCandidates, tagCriteria, criteriaSet.MatchMode).Count;
            }

            var baseQuery = BuildCustomerWithMetricsQuery(db);
            var filteredQuery = ApplyCriteriaFilter(baseQuery, nonTagCriteria, utcNow);

            if (tagCriteria.Count == 0)
            {
                return await filteredQuery.CountAsync(ct);
            }

            if (criteriaSet.MatchMode == SegmentMatchMode.Any)
            {
                var nonTagMatches = await filteredQuery.Select(c => c.Id).ToListAsync(ct);

                var tagCandidateQuery = ApplyCoarseTagPreFilter(
                    db.Customers.AsNoTracking().Where(c => !c.IsAnonymized),
                    tagCriteria,
                    SegmentMatchMode.Any);

                var tagCandidates = await tagCandidateQuery
                    .Select(c => new CustomerWithMetrics { Id = c.Id, TagsJson = c.TagsJson })
                    .ToListAsync(ct);

                foreach (var c in tagCandidates)
                {
                    c.Tags = ParseTags(c.TagsJson);
                }

                var tagMatches = ApplyTagCriteria(tagCandidates, tagCriteria, SegmentMatchMode.Any)
                    .Select(c => c.Id)
                    .ToList();

                return nonTagMatches.Union(tagMatches).Count();
            }

            var preFilteredCountQuery = ApplyCoarseTagPreFilter(
                filteredQuery,
                tagCriteria,
                SegmentMatchMode.All);

            var candidates = await preFilteredCountQuery
                .Select(c => new CustomerWithMetrics { Id = c.Id, TagsJson = c.TagsJson })
                .ToListAsync(ct);
            foreach (var c in candidates)
            {
                c.Tags = ParseTags(c.TagsJson);
            }
            return ApplyTagCriteria(candidates, tagCriteria, SegmentMatchMode.All).Count;
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Builds the base query that joins customers with their invoice aggregates.
    /// Uses LEFT JOIN so customers with no orders are included.
    /// </summary>
    private IQueryable<CustomerWithMetrics> BuildCustomerWithMetricsQuery(MerchelloDbContext db)
    {
        var activeInvoices = db.Invoices.AsNoTracking().Where(i => !i.IsDeleted && !i.IsCancelled);
        if (storeContext != null && !storeContext.IsAllStoresScope)
        {
            activeInvoices = activeInvoices.ApplyStoreScope(storeContext, i => i.StoreId);
        }

        // Subquery for invoice aggregates per customer
        // Keep TotalSpend as double throughout for SQLite compatibility
        // (SQLite stores decimal as TEXT and uses ef_compare which doesn't exist;
        //  double maps to REAL which SQLite handles natively)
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
        // so use correlated subqueries for first/last order dates and latest country.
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
                    .FirstOrDefault(),
                Country = activeInvoices
                    .Where(i => i.CustomerId == g.Key)
                    .OrderByDescending(i => i.DateCreated)
                    .Select(i => i.BillingAddress.Country)
                    .FirstOrDefault()
            });

        // Main query with LEFT JOINs
        // Use null-coalescing (??) instead of ternary (agg != null ? ... : ...) so EF Core
        // translates to COALESCE in SQL — this composes correctly with subsequent .Where() clauses.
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
                        Country = recent.Country
                    };

        return query;
    }

    /// <summary>
    /// Applies criteria filters to the query using LINQ expressions.
    /// Fails closed when criteria cannot be parsed or reference unknown fields.
    /// </summary>
    private IQueryable<CustomerWithMetrics> ApplyCriteriaFilter(
        IQueryable<CustomerWithMetrics> query,
        SegmentCriteriaSet criteriaSet,
        DateTime utcNow)
    {
        var nonTagCriteria = criteriaSet.Criteria
            .Where(c => !string.Equals(c.Field, nameof(SegmentCriteriaField.Tag), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (nonTagCriteria.Count == 0)
        {
            return query;
        }

        if (criteriaSet.MatchMode == SegmentMatchMode.All)
        {
            // AND mode: every criterion must be valid; any unbuildable criterion fails closed
            foreach (var criterion in nonTagCriteria)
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

        // OR mode: build combined predicate; if none could be built, fail closed
        var combinedPredicate = BuildOrCombinedPredicate(nonTagCriteria, utcNow);
        return combinedPredicate != null ? query.Where(combinedPredicate) : query.Where(_ => false);
    }

    private static (SegmentCriteriaSet NonTagCriteria, List<SegmentCriteria> TagCriteria) SplitTagCriteria(SegmentCriteriaSet criteriaSet)
    {
        var tagCriteria = criteriaSet.Criteria
            .Where(c => string.Equals(c.Field, nameof(SegmentCriteriaField.Tag), StringComparison.OrdinalIgnoreCase))
            .ToList();

        var nonTagCriteria = new SegmentCriteriaSet
        {
            MatchMode = criteriaSet.MatchMode,
            Criteria = criteriaSet.Criteria
                .Where(c => !string.Equals(c.Field, nameof(SegmentCriteriaField.Tag), StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        return (nonTagCriteria, tagCriteria);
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

    private static IQueryable<CustomerWithMetrics> ApplyCoarseTagPreFilter(
        IQueryable<CustomerWithMetrics> query,
        List<SegmentCriteria> tagCriteria,
        SegmentMatchMode matchMode)
        => ApplyCoarseTagPreFilterCore(query, c => c.TagsJson, tagCriteria, matchMode);

    /// <summary>
    /// Applies a coarse SQL pre-filter over <c>TagsJson</c> for positive tag criteria
    /// (<see cref="SegmentCriteriaOperator.Contains"/> and <see cref="SegmentCriteriaOperator.IsNotEmpty"/>)
    /// using <c>ToLower().Contains(...)</c> so matching remains case-insensitive on both SQLite and SQL Server.
    /// Exact JSON array tag equality is still enforced in memory via <see cref="ApplyTagCriteria"/>.
    /// </summary>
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
                var rawTag = criterion.Value.UnwrapJsonElement()?.ToString();
                if (string.IsNullOrWhiteSpace(rawTag))
                {
                    return null;
                }

                // Skip coarse SQL pre-filter if the tag contains characters that System.Text.Json
                // may escape as \uXXXX in TagsJson (including apostrophes encoded as \u0027 and control chars).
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

        // MatchMode.Any: only pre-filter when EVERY criterion in the OR group has a safe positive SQL pre-filter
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
        var tagValue = criterion.Value.UnwrapJsonElement()?.ToString() ?? "";
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.NotContains => !tags.Contains(tagValue, StringComparer.OrdinalIgnoreCase),
            SegmentCriteriaOperator.IsEmpty => tags.Count == 0,
            SegmentCriteriaOperator.IsNotEmpty => tags.Count > 0,
            _ => false
        };
    }

    /// <summary>
    /// Builds a combined OR predicate for Any match mode.
    /// Uses expression tree manipulation that EF Core can translate to SQL.
    /// </summary>
    private Expression<Func<CustomerWithMetrics, bool>>? BuildOrCombinedPredicate(
        List<SegmentCriteria> criteria,
        DateTime utcNow)
    {
        Expression<Func<CustomerWithMetrics, bool>>? combined = null;

        foreach (var criterion in criteria)
        {
            var predicate = BuildCriterionPredicate(criterion, utcNow);
            if (predicate == null) continue;

            if (combined == null)
            {
                combined = predicate;
            }
            else
            {
                // Combine with OR using proper parameter replacement (EF Core compatible)
                combined = CombineOr(combined, predicate);
            }
        }

        return combined;
    }

    /// <summary>
    /// Combines two predicate expressions with OR, using proper parameter replacement
    /// so EF Core can translate the expression to SQL.
    /// </summary>
    private static Expression<Func<CustomerWithMetrics, bool>> CombineOr(
        Expression<Func<CustomerWithMetrics, bool>> left,
        Expression<Func<CustomerWithMetrics, bool>> right)
    {
        // Use the parameter from the left expression as the unified parameter
        var parameter = left.Parameters[0];

        // Replace the parameter in the right expression's body with the left's parameter
        var rightBody = new ParameterReplacer(right.Parameters[0], parameter).Visit(right.Body);

        // Combine with OrElse
        var combinedBody = Expression.OrElse(left.Body, rightBody);
        return Expression.Lambda<Func<CustomerWithMetrics, bool>>(combinedBody, parameter);
    }

    /// <summary>
    /// Builds a predicate expression for a single criterion.
    /// </summary>
    private Expression<Func<CustomerWithMetrics, bool>>? BuildCriterionPredicate(
        SegmentCriteria criterion,
        DateTime utcNow)
    {
        try
        {
            // Parse field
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
                SegmentCriteriaField.Tag => BuildTagPredicate(criterion),
                _ => null
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error building predicate for criterion field {Field}", criterion.Field);
            return null;
        }
    }

    private static bool TryParseIntValue(object? raw, out int result)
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

        // Build expression tree directly (not using Compile) for SQL translation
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

    private static Expression<Func<CustomerWithMetrics, bool>>? BuildAverageOrderValuePredicate(SegmentCriteria criterion)
    {
        if (!TryParseDoubleValue(criterion.Value, out var value))
            return null;

        var value2 = 0.0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseDoubleValue(criterion.Value2, out value2))
            return null;

        // Effective AverageOrderValue is 0.0 when OrderCount == 0 (aligned with CustomerMetrics.AverageOrderValue)
        // Ternary compiles to SQL CASE WHEN OrderCount > 0 THEN TotalSpend / OrderCount ELSE 0.0 END (safe from divide-by-zero)
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Equals => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) == value,
            SegmentCriteriaOperator.NotEquals => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) != value,
            SegmentCriteriaOperator.GreaterThan => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) > value,
            SegmentCriteriaOperator.GreaterThanOrEqual => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) >= value,
            SegmentCriteriaOperator.LessThan => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) < value,
            SegmentCriteriaOperator.LessThanOrEqual => c => (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) <= value,
            SegmentCriteriaOperator.Between => c =>
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) >= value &&
                (c.OrderCount > 0 ? c.TotalSpend / c.OrderCount : 0.0) <= value2,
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

        // Get the .Value property and .Date property for comparisons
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

    /// <summary>
    /// Builds predicate for DaysSinceLastOrder by translating to date comparisons.
    /// This is cross-database compatible (works on SQLite and SQL Server).
    /// </summary>
    private static Expression<Func<CustomerWithMetrics, bool>>? BuildDaysSinceLastOrderPredicate(
        SegmentCriteria criterion,
        DateTime utcNow)
    {
        if (!TryParseIntValue(criterion.Value, out var days))
            return null;

        var days2 = 0;
        if (criterion.Operator == SegmentCriteriaOperator.Between && !TryParseIntValue(criterion.Value2, out days2))
            return null;

        // DaysSinceLastOrder > X means LastOrderDate < (utcNow - X days)
        // DaysSinceLastOrder < X means LastOrderDate > (utcNow - X days)
        var cutoffDate = utcNow.AddDays(-days).Date;
        var cutoffDate2 = utcNow.AddDays(-days2).Date;

        return criterion.Operator switch
        {
            // Days == X: LastOrderDate is exactly X days ago
            SegmentCriteriaOperator.Equals => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date == cutoffDate,
            SegmentCriteriaOperator.NotEquals => c => c.LastOrderDate == null || c.LastOrderDate.Value.Date != cutoffDate,
            // Days > X: LastOrderDate < cutoff (ordered longer ago)
            SegmentCriteriaOperator.GreaterThan => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date < cutoffDate,
            SegmentCriteriaOperator.GreaterThanOrEqual => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date <= cutoffDate,
            // Days < X: LastOrderDate > cutoff (ordered more recently)
            SegmentCriteriaOperator.LessThan => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date > cutoffDate,
            SegmentCriteriaOperator.LessThanOrEqual => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date >= cutoffDate,
            // Between X and Y: LastOrderDate between (utcNow - Y) and (utcNow - X)
            SegmentCriteriaOperator.Between => c => c.LastOrderDate != null && c.LastOrderDate.Value.Date <= cutoffDate && c.LastOrderDate.Value.Date >= cutoffDate2,
            _ => _ => false
        };
    }

    private static Expression<Func<CustomerWithMetrics, bool>> BuildStringPredicate(
        Expression<Func<CustomerWithMetrics, string>> selector,
        SegmentCriteria criterion)
    {
        var value = criterion.Value.UnwrapJsonElement()?.ToString() ?? "";
        var valueLower = value.ToLowerInvariant();

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(valueLower);

        // Use ToLower for case-insensitive comparison (SQL translatable)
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
        var value = criterion.Value.UnwrapJsonElement()?.ToString() ?? "";
        var valueLower = value.ToLowerInvariant();

        var param = selector.Parameters[0];
        var property = selector.Body;
        var valueExpr = Expression.Constant(valueLower);
        var nullExpr = Expression.Constant(null, typeof(string));

        var isNotNull = Expression.NotEqual(property, nullExpr);
        var isNull = Expression.Equal(property, nullExpr);

        // Use ToLower for case-insensitive comparison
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

    private static Expression<Func<CustomerWithMetrics, bool>> BuildTagPredicate(SegmentCriteria criterion)
    {
        var tagValue = criterion.Value.UnwrapJsonElement()?.ToString() ?? "";

        // For tags stored as JSON List<string>, EF Core can translate Contains
        // Use simple lambda expressions that EF Core can handle
        return criterion.Operator switch
        {
            SegmentCriteriaOperator.Contains => c => c.Tags.Contains(tagValue),
            SegmentCriteriaOperator.NotContains => c => !c.Tags.Contains(tagValue),
            SegmentCriteriaOperator.IsEmpty => c => c.Tags.Count == 0,
            SegmentCriteriaOperator.IsNotEmpty => c => c.Tags.Count > 0,
            _ => _ => false
        };
    }

    private async Task<List<Guid>?> TryEvaluateMultiCurrencyAllStoresAsync(
        SegmentCriteriaSet criteriaSet,
        CancellationToken ct)
    {
        if (exchangeRateCache == null || (storeContext != null && !storeContext.IsAllStoresScope))
        {
            return null;
        }

        var hasSpendCriterion = criteriaSet.Criteria.Any(c =>
            string.Equals(c.Field, nameof(SegmentCriteriaField.TotalSpend), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Field, nameof(SegmentCriteriaField.AverageOrderValue), StringComparison.OrdinalIgnoreCase));
        if (!hasSpendCriterion)
        {
            return null;
        }

        List<string> distinctCurrencies;
        using (var currencyScope = efCoreScopeProvider.CreateScope())
        {
            var pairs = await currencyScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => !i.IsDeleted && !i.IsCancelled)
                    .Select(i => new { i.StoreCurrencyCode, i.CurrencyCode })
                    .Distinct()
                    .ToListAsync(ct));
            currencyScope.Complete();

            distinctCurrencies = pairs
                .Select(p => NormalizeCurrencyCode(p.StoreCurrencyCode, p.CurrencyCode))
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (distinctCurrencies.Count == 0)
        {
            return null;
        }

        var targetCurrency = await ResolveTargetCurrencyCodeAsync(distinctCurrencies[0], ct);
        if (string.IsNullOrEmpty(targetCurrency))
        {
            return null;
        }

        var needsConversion = distinctCurrencies.Count > 1 ||
            distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase));
        if (!needsConversion)
        {
            return null;
        }

        var rates = await ResolveConversionRatesAsync(distinctCurrencies, targetCurrency, ct);

        List<(Guid Id, string Email, DateTime DateCreated, string? TagsJson)> customers;
        List<(Guid CustomerId, decimal Amount, DateTime DateCreated, string StoreCurrencyCode, string CurrencyCode, string? Country)> invoices;

        using (var dataScope = efCoreScopeProvider.CreateScope())
        {
            (customers, invoices) = await dataScope.ExecuteWithContextAsync(async db =>
            {
                var customerRows = await db.Customers
                    .AsNoTracking()
                    .Where(c => !c.IsAnonymized)
                    .OrderBy(c => c.DateCreated)
                    .ThenBy(c => c.Id)
                    .Select(c => new { c.Id, c.Email, c.DateCreated, c.TagsJson })
                    .ToListAsync(ct);

                var invoiceRows = await db.Invoices
                    .AsNoTracking()
                    .Where(i => !i.IsDeleted && !i.IsCancelled)
                    .Select(i => new
                    {
                        i.CustomerId,
                        Amount = i.TotalInStoreCurrency ?? i.Total,
                        i.DateCreated,
                        i.StoreCurrencyCode,
                        i.CurrencyCode,
                        Country = i.BillingAddress.Country
                    })
                    .ToListAsync(ct);

                return (
                    customerRows.Select(c => (c.Id, c.Email, c.DateCreated, c.TagsJson)).ToList(),
                    invoiceRows.Select(i => (i.CustomerId, i.Amount, i.DateCreated, i.StoreCurrencyCode, i.CurrencyCode, (string?)i.Country)).ToList());
            });
            dataScope.Complete();
        }

        var invoicesByCustomer = invoices
            .GroupBy(i => i.CustomerId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var utcToday = DateTime.UtcNow.Date;
        List<Guid> matchedIds = [];

        foreach (var c in customers)
        {
            invoicesByCustomer.TryGetValue(c.Id, out var custInvoices);
            var orderCount = custInvoices?.Count ?? 0;
            var totalSpend = custInvoices != null
                ? custInvoices.Sum(x => ConvertAmount(
                    x.Amount,
                    NormalizeCurrencyCode(x.StoreCurrencyCode, x.CurrencyCode),
                    targetCurrency,
                    rates))
                : 0m;
            var firstOrderDate = custInvoices is { Count: > 0 } ? custInvoices.Min(x => x.DateCreated) : (DateTime?)null;
            var lastOrderDate = custInvoices is { Count: > 0 } ? custInvoices.Max(x => x.DateCreated) : (DateTime?)null;
            var recentCountry = custInvoices?
                .OrderByDescending(x => x.DateCreated)
                .Select(x => x.Country)
                .FirstOrDefault();

            var metrics = new CustomerMetrics
            {
                OrderCount = orderCount,
                TotalSpend = totalSpend,
                FirstOrderDate = firstOrderDate,
                LastOrderDate = lastOrderDate,
                DaysSinceLastOrder = lastOrderDate != null ? (utcToday - lastOrderDate.Value.Date).Days : null,
                DateCreated = c.DateCreated,
                Email = c.Email,
                Country = recentCountry,
                Tags = ParseTags(c.TagsJson)
            };

            if (EvaluateCriteriaSet(criteriaSet, metrics))
            {
                matchedIds.Add(c.Id);
            }
        }

        return matchedIds;
    }

    private static string NormalizeCurrencyCode(string? storeCurrencyCode, string? currencyCode)
    {
        var raw = !string.IsNullOrWhiteSpace(storeCurrencyCode) ? storeCurrencyCode : currencyCode;
        return string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToUpperInvariant();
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

    private static decimal ConvertAmount(
        decimal amount,
        string currency,
        string targetCurrency,
        Dictionary<string, decimal?> rates)
    {
        if (string.IsNullOrWhiteSpace(currency) ||
            string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return amount;
        }

        return rates.TryGetValue(currency, out var rate) && rate is > 0m
            ? amount * rate.Value
            : 0m;
    }
}
