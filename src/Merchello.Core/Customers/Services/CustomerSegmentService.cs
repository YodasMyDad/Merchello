using System.Text.Json;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.CustomerSegmentNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Service for managing customer segments.
/// </summary>
public class CustomerSegmentService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomerSegmentFactory segmentFactory,
    ISegmentCriteriaEvaluator criteriaEvaluator,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<CustomerSegmentService> logger,
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null) : ICustomerSegmentService
{
    private const int SqlInClauseChunkSize = 500;
    private const int AutomatedStatsPageSize = 1000;

    #region CRUD Operations

    /// <inheritdoc />
    public async Task<List<CustomerSegment>> GetAllAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomerSegments
                .AsNoTracking()
                .OrderBy(s => s.Name)
                .ToListAsync(ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CustomerSegment?> GetByIdAsync(Guid segmentId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomerSegments
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == segmentId, ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<CustomerSegment>> GetByIdsAsync(List<Guid> segmentIds, CancellationToken ct = default)
    {
        if (segmentIds.Count == 0)
            return [];

        var distinctIds = segmentIds.Distinct().ToList();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            List<CustomerSegment> segments = [];
            foreach (var chunk in distinctIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.CustomerSegments
                    .AsNoTracking()
                    .Where(s => chunkIds.Contains(s.Id))
                    .ToListAsync(ct);
                segments.AddRange(batch);
            }

            return segments;
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomerSegment>> CreateAsync(CreateSegmentParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerSegment>();

        // Validate name
        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Segment name is required.");
            return result;
        }

        // Validate criteria for automated segments
        if (parameters.SegmentType == CustomerSegmentType.Automated)
        {
            if (parameters.Criteria == null || parameters.Criteria.Count == 0)
            {
                result.AddErrorMessage("Automated segments require at least one criterion.");
                return result;
            }

            var validationResult = await ValidateCriteriaAsync(parameters.Criteria, ct);
            if (!validationResult.IsValid)
            {
                foreach (var error in validationResult.Errors)
                {
                    result.AddErrorMessage(error);
                }
                return result;
            }
        }

        // Check for duplicate name
        bool exists;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            exists = await readScope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegments.AsNoTracking().AnyAsync(s => s.Name == parameters.Name.Trim(), ct));
            readScope.Complete();
        }

        if (exists)
        {
            result.AddErrorMessage($"A segment with name '{parameters.Name}' already exists.");
            return result;
        }

        // Create segment
        var segment = segmentFactory.Create(parameters);

        // Publish "Before" notification - handlers can modify or cancel
        var creatingNotification = new CustomerSegmentCreatingNotification(segment);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Segment creation cancelled.");
            return result;
        }

        var duplicateDetected = false;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            duplicateDetected = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                if (await db.CustomerSegments.AsNoTracking().AnyAsync(s => s.Name == segment.Name, ct))
                {
                    return true;
                }

                db.CustomerSegments.Add(segment);
                await db.SaveChangesAsync(ct);
                return false;
            });
            writeScope.Complete();
        }

        if (duplicateDetected)
        {
            result.AddErrorMessage($"A segment with name '{segment.Name}' already exists.");
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new CustomerSegmentCreatedNotification(segment), ct);

        result.ResultObject = segment;
        result.AddSuccessMessage($"Segment '{segment.Name}' created successfully.");
        logger.LogInformation("Created customer segment {SegmentId} - {SegmentName}", segment.Id, segment.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CustomerSegment>> UpdateAsync(Guid segmentId, UpdateSegmentParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerSegment>();

        CustomerSegment? segment;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            segment = await readScope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegments.AsNoTracking().FirstOrDefaultAsync(s => s.Id == segmentId, ct));
            readScope.Complete();
        }

        if (segment == null)
        {
            result.AddErrorMessage("Segment not found.");
            return result;
        }

        // Validate criteria for automated segments
        if (segment.SegmentType == CustomerSegmentType.Automated && parameters.Criteria != null)
        {
            if (parameters.Criteria.Count == 0)
            {
                result.AddErrorMessage("Automated segments require at least one criterion.");
                return result;
            }

            var validationResult = await ValidateCriteriaAsync(parameters.Criteria, ct);
            if (!validationResult.IsValid)
            {
                foreach (var error in validationResult.Errors)
                {
                    result.AddErrorMessage(error);
                }
                return result;
            }
        }

        // Publish "Before" notification - handlers can modify or cancel
        var savingNotification = new CustomerSegmentSavingNotification(segment);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Segment update cancelled.");
            return result;
        }

        var trimmedName = !string.IsNullOrWhiteSpace(parameters.Name) ? parameters.Name.Trim() : null;
        if (trimmedName != null)
        {
            segment.Name = trimmedName;
        }

        if (parameters.Description != null)
            segment.Description = parameters.Description.Trim();

        if (parameters.Criteria != null && segment.SegmentType == CustomerSegmentType.Automated)
            segment.CriteriaJson = JsonSerializer.Serialize(parameters.Criteria);

        if (parameters.MatchMode.HasValue)
            segment.MatchMode = parameters.MatchMode.Value;

        if (parameters.IsActive.HasValue)
            segment.IsActive = parameters.IsActive.Value;

        segment.DateUpdated = DateTime.UtcNow;

        string? writeError;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            writeError = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                if (trimmedName != null &&
                    await db.CustomerSegments.AsNoTracking().AnyAsync(s => s.Name == trimmedName && s.Id != segmentId, ct))
                {
                    return $"A segment with name '{parameters.Name}' already exists.";
                }

                db.CustomerSegments.Update(segment);
                await db.SaveChangesAsync(ct);
                return (string?)null;
            });
            writeScope.Complete();
        }

        if (writeError != null)
        {
            result.AddErrorMessage(writeError);
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new CustomerSegmentSavedNotification(segment), ct);

        result.ResultObject = segment;
        result.AddSuccessMessage($"Segment '{segment.Name}' updated successfully.");
        logger.LogInformation("Updated customer segment {SegmentId} - {SegmentName}", segment.Id, segment.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid segmentId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        CustomerSegment? segment;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            segment = await readScope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegments.AsNoTracking().FirstOrDefaultAsync(s => s.Id == segmentId, ct));
            readScope.Complete();
        }

        if (segment == null)
        {
            result.AddErrorMessage("Segment not found.");
            return result;
        }

        if (segment.IsSystemSegment)
        {
            result.AddErrorMessage("System segments cannot be deleted.");
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var deletingNotification = new CustomerSegmentDeletingNotification(segment);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, ct))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Segment deletion cancelled.");
            return result;
        }

        bool deleted;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            deleted = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.CustomerSegments.FirstOrDefaultAsync(s => s.Id == segmentId, ct);
                if (tracked == null)
                {
                    return false;
                }

                // Members will be cascade deleted
                db.CustomerSegments.Remove(tracked);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        if (!deleted)
        {
            result.AddErrorMessage("Segment not found.");
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new CustomerSegmentDeletedNotification(segment), ct);

        result.ResultObject = true;
        result.AddSuccessMessage($"Segment '{segment.Name}' deleted successfully.");
        logger.LogInformation("Deleted customer segment {SegmentId} - {SegmentName}", segment.Id, segment.Name);

        return result;
    }

    #endregion

    #region Membership - Manual Segments

    /// <inheritdoc />
    public async Task<List<Guid>> GetMemberIdsAsync(Guid segmentId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomerSegmentMembers
                .AsNoTracking()
                .Where(m => m.SegmentId == segmentId)
                .Select(m => m.CustomerId)
                .ToListAsync(ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<PaginatedList<CustomerSegmentMember>> GetMembersAsync(GetSegmentMembersParameters parameters, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.CustomerSegmentMembers
                .AsNoTracking()
                .Where(m => m.SegmentId == parameters.SegmentId)
                .OrderByDescending(m => m.DateAdded);

            var totalCount = await query.CountAsync(ct);
            var items = await query
                .Skip((parameters.Page - 1) * parameters.PageSize)
                .Take(parameters.PageSize)
                .ToListAsync(ct);

            return new PaginatedList<CustomerSegmentMember>(items, totalCount, parameters.Page, parameters.PageSize);
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> AddMembersAsync(AddSegmentMembersParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        if (parameters.CustomerIds.Count == 0)
        {
            result.AddErrorMessage("No customer IDs provided.");
            return result;
        }

        var distinctCustomerIds = parameters.CustomerIds.Distinct().ToList();

        try
        {
            string? errorMessage = null;
            string? segmentName = null;
            var addedCount = 0;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Verify segment exists and is manual
                    var segment = await db.CustomerSegments.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Id == parameters.SegmentId, ct);

                    if (segment == null)
                    {
                        errorMessage = "Segment not found.";
                        return false;
                    }

                    if (segment.SegmentType != CustomerSegmentType.Manual)
                    {
                        errorMessage = "Cannot add members to automated segments. Membership is determined by criteria.";
                        return false;
                    }

                    segmentName = segment.Name;

                    // Get existing member IDs to avoid duplicates (chunked for SQL Server parameter limit)
                    HashSet<Guid> existingMemberIds = [];
                    foreach (var chunk in distinctCustomerIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var batch = await db.CustomerSegmentMembers
                            .AsNoTracking()
                            .Where(m => m.SegmentId == parameters.SegmentId && chunkIds.Contains(m.CustomerId))
                            .Select(m => m.CustomerId)
                            .ToListAsync(ct);

                        foreach (var id in batch)
                        {
                            existingMemberIds.Add(id);
                        }
                    }

                    var newCustomerIds = distinctCustomerIds.Where(id => !existingMemberIds.Contains(id)).ToList();
                    if (newCustomerIds.Count == 0)
                    {
                        return true;
                    }

                    // Create membership records
                    var newMembers = newCustomerIds.Select(customerId =>
                        segmentFactory.CreateMember(parameters.SegmentId, customerId, parameters.AddedBy, parameters.Notes)).ToList();

                    db.CustomerSegmentMembers.AddRange(newMembers);
                    await db.SaveChangesAsync(ct);
                    addedCount = newMembers.Count;
                    return true;
                });
                scope.Complete();
            }

            if (errorMessage != null)
            {
                result.AddErrorMessage(errorMessage);
                return result;
            }

            if (addedCount == 0)
            {
                result.AddWarningMessage("All specified customers are already members of this segment.");
                result.ResultObject = true;
                return result;
            }

            result.ResultObject = true;
            result.AddSuccessMessage($"Added {addedCount} customer(s) to segment '{segmentName}'.");
            logger.LogInformation("Added {Count} customers to segment {SegmentId}", addedCount, parameters.SegmentId);

            return result;
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            logger.LogWarning(ex, "Concurrent duplicate member addition detected for segment {SegmentId}", parameters.SegmentId);
            result.AddWarningMessage("One or more specified customers were concurrently added to this segment.");
            result.ResultObject = true;
            return result;
        }
        catch (DbUpdateException ex) when (IsForeignKeyViolation(ex))
        {
            logger.LogWarning(ex, "Foreign key violation while adding members to segment {SegmentId}", parameters.SegmentId);
            result.AddErrorMessage("Segment or one or more specified customers do not exist.");
            return result;
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> RemoveMembersAsync(Guid segmentId, List<Guid> customerIds, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        if (customerIds.Count == 0)
        {
            result.AddErrorMessage("No customer IDs provided.");
            return result;
        }

        var distinctCustomerIds = customerIds.Distinct().ToList();

        string? errorMessage = null;
        string? segmentName = null;
        int removedCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            removedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Verify segment exists and is manual
                var segment = await db.CustomerSegments.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == segmentId, ct);

                if (segment == null)
                {
                    errorMessage = "Segment not found.";
                    return 0;
                }

                if (segment.SegmentType != CustomerSegmentType.Manual)
                {
                    errorMessage = "Cannot remove members from automated segments. Membership is determined by criteria.";
                    return 0;
                }

                segmentName = segment.Name;

                var totalRemoved = 0;
                foreach (var chunk in distinctCustomerIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var membersToRemove = await db.CustomerSegmentMembers
                        .Where(m => m.SegmentId == segmentId && chunkIds.Contains(m.CustomerId))
                        .ToListAsync(ct);

                    if (membersToRemove.Count > 0)
                    {
                        db.CustomerSegmentMembers.RemoveRange(membersToRemove);
                        totalRemoved += membersToRemove.Count;
                    }
                }

                if (totalRemoved > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                return totalRemoved;
            });
            scope.Complete();
        }

        if (errorMessage != null)
        {
            result.AddErrorMessage(errorMessage);
            return result;
        }

        result.ResultObject = true;
        result.AddSuccessMessage($"Removed {removedCount} customer(s) from segment '{segmentName}'.");
        logger.LogInformation("Removed {Count} customers from segment {SegmentId}", removedCount, segmentId);

        return result;
    }

    #endregion

    #region Membership - Evaluation

    /// <inheritdoc />
    public async Task<bool> IsCustomerInSegmentAsync(Guid segmentId, Guid customerId, CancellationToken ct = default)
    {
        var segment = await GetByIdAsync(segmentId, ct);
        if (segment == null || !segment.IsActive)
            return false;

        if (segment.SegmentType == CustomerSegmentType.Manual)
        {
            // Check membership table
            using var scope = efCoreScopeProvider.CreateScope();
            var isMember = await scope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegmentMembers
                    .AsNoTracking()
                    .AnyAsync(m => m.SegmentId == segmentId && m.CustomerId == customerId, ct));
            scope.Complete();
            return isMember;
        }
        else
        {
            // Evaluate criteria
            var criteriaSet = ParseCriteria(segment);
            if (criteriaSet.Criteria.Count == 0)
                return false;

            return await criteriaEvaluator.EvaluateAsync(customerId, criteriaSet, ct);
        }
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetCustomerSegmentIdsAsync(Guid customerId, CancellationToken ct = default)
    {
        var activeSegments = (await GetAllAsync(ct))
            .Where(s => s.IsActive)
            .ToList();

        if (activeSegments.Count == 0)
            return [];

        var manualSegmentIds = activeSegments
            .Where(s => s.SegmentType == CustomerSegmentType.Manual)
            .Select(s => s.Id)
            .ToHashSet();

        var automatedCriteria = activeSegments
            .Where(s => s.SegmentType == CustomerSegmentType.Automated)
            .Select(s => (SegmentId: s.Id, CriteriaSet: ParseCriteria(s)))
            .Where(x => x.CriteriaSet.Criteria.Count > 0)
            .ToList();

        var matchingSet = new HashSet<Guid>();

        // Batch check all manual memberships in a single query
        if (manualSegmentIds.Count > 0)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var memberSegmentIds = await scope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegmentMembers
                    .AsNoTracking()
                    .Where(m => m.CustomerId == customerId)
                    .Select(m => m.SegmentId)
                    .ToListAsync(ct));
            scope.Complete();

            foreach (var segmentId in memberSegmentIds)
            {
                if (manualSegmentIds.Contains(segmentId))
                {
                    matchingSet.Add(segmentId);
                }
            }
        }

        // Batch evaluate all automated segments against one fetched CustomerMetrics instance
        if (automatedCriteria.Count > 0)
        {
            var matchedAutomatedIds = await criteriaEvaluator.EvaluateMultipleAsync(
                customerId,
                automatedCriteria,
                ct);

            foreach (var segmentId in matchedAutomatedIds)
            {
                matchingSet.Add(segmentId);
            }
        }

        return activeSegments
            .Where(s => matchingSet.Contains(s.Id))
            .Select(s => s.Id)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<PaginatedList<Guid>> GetMatchingCustomerIdsAsync(Guid segmentId, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var segment = await GetByIdAsync(segmentId, ct);
        if (segment == null)
            return new PaginatedList<Guid>([], 0, page, pageSize);

        if (segment.SegmentType == CustomerSegmentType.Manual)
        {
            // For manual segments, just return member IDs
            var members = await GetMembersAsync(new GetSegmentMembersParameters { SegmentId = segmentId, Page = page, PageSize = pageSize }, ct);
            return new PaginatedList<Guid>(
                members.Items.Select(m => m.CustomerId),
                members.TotalItems,
                page,
                pageSize);
        }

        // For automated segments, use SQL-based evaluation for scalability
        var criteriaSet = ParseCriteria(segment);
        if (criteriaSet.Criteria.Count == 0)
            return new PaginatedList<Guid>([], 0, page, pageSize);

        return await criteriaEvaluator.QueryMatchingCustomersAsync(criteriaSet, page, pageSize, ct);
    }

    #endregion

    #region Validation & Statistics

    /// <inheritdoc />
    public async Task<Dictionary<Guid, decimal>> GetCustomerSpendsAsync(List<Guid> customerIds, CancellationToken ct = default)
    {
        if (customerIds.Count == 0)
            return [];

        var distinctIds = customerIds.Distinct().ToList();

        Dictionary<Guid, Dictionary<string, decimal>> spendByCustomerAndCurrency;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            // Fetch data in chunks and aggregate client-side to avoid SQLite ef_sum and SQL Server 2100-param limits
            spendByCustomerAndCurrency = await scope.ExecuteWithContextAsync(async db =>
            {
                Dictionary<Guid, Dictionary<string, decimal>> perCustomer = [];
                foreach (var chunk in distinctIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var invoiceData = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => chunkIds.Contains(i.CustomerId) && !i.IsDeleted && !i.IsCancelled)
                        .Select(i => new
                        {
                            i.Id,
                            i.CustomerId,
                            i.Total,
                            i.TotalInStoreCurrency,
                            i.StoreCurrencyCode,
                            i.CurrencyCode
                        })
                        .ToListAsync(ct);

                    if (invoiceData.Count == 0)
                    {
                        continue;
                    }

                    var refundsByInvoice = await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(
                        db,
                        invoiceData.Select(i => i.Id).ToList(),
                        ct);

                    foreach (var item in invoiceData)
                    {
                        refundsByInvoice.TryGetValue(item.Id, out var refunds);
                        var netTotal = CustomerSpendMathHelper.ComputeNetInvoiceSpend(
                            item.Total,
                            item.TotalInStoreCurrency,
                            item.StoreCurrencyCode,
                            item.CurrencyCode,
                            refunds);
                        var currency = CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                            item.TotalInStoreCurrency.HasValue,
                            item.StoreCurrencyCode,
                            item.CurrencyCode);

                        if (!perCustomer.TryGetValue(item.CustomerId, out var byCurrency))
                        {
                            byCurrency = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                            perCustomer[item.CustomerId] = byCurrency;
                        }

                        byCurrency[currency] = byCurrency.TryGetValue(currency, out var current)
                            ? current + netTotal
                            : netTotal;
                    }
                }

                return perCustomer;
            });
            scope.Complete();
        }

        if (spendByCustomerAndCurrency.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, decimal> totals = new(spendByCustomerAndCurrency.Count);

        string? targetCurrency = null;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                targetCurrency = runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        var distinctCurrencies = spendByCustomerAndCurrency.Values
            .SelectMany(d => d.Keys)
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        targetCurrency ??= distinctCurrencies.FirstOrDefault();
        var decimalPlaces = !string.IsNullOrEmpty(targetCurrency) && currencyService != null
            ? currencyService.GetDecimalPlaces(targetCurrency)
            : 2;

        var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;
        var needsConversion = !string.IsNullOrEmpty(targetCurrency) &&
            (distinctCurrencies.Count > 1 ||
             (!isConcreteStoreScope && distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase))));

        Dictionary<string, decimal?> conversionRates = new(StringComparer.OrdinalIgnoreCase);
        if (needsConversion && exchangeRateCache != null)
        {
            foreach (var currency in distinctCurrencies)
            {
                if (string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    conversionRates[currency] = 1m;
                    continue;
                }

                var rate = await exchangeRateCache.GetRateAsync(currency, targetCurrency!, ct);
                if (rate is > 0m)
                {
                    conversionRates[currency] = rate.Value;
                }
                else
                {
                    conversionRates[currency] = null;
                    logger.LogWarning(
                        "Unable to convert customer spend from {FromCurrency} to {ToCurrency}: exchange rate unavailable; excluding unconvertible foreign spend.",
                        currency,
                        targetCurrency);
                }
            }
        }

        foreach (var (customerId, byCurrency) in spendByCustomerAndCurrency)
        {
            if (!needsConversion || exchangeRateCache == null)
            {
                totals[customerId] = Math.Round(byCurrency.Values.Sum(), decimalPlaces, MidpointRounding.AwayFromZero);
                continue;
            }

            decimal sum = 0m;
            foreach (var (currency, amount) in byCurrency)
            {
                if (string.IsNullOrEmpty(currency) ||
                    string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    sum += amount;
                }
                else if (conversionRates.TryGetValue(currency, out var rate) && rate.HasValue)
                {
                    sum += amount * rate.Value;
                }
            }

            totals[customerId] = Math.Round(sum, decimalPlaces, MidpointRounding.AwayFromZero);
        }

        return totals;
    }

    /// <inheritdoc />
    public Task<CriteriaValidationResult> ValidateCriteriaAsync(List<SegmentCriteria> criteria, CancellationToken ct = default)
    {
        var result = new CriteriaValidationResult { IsValid = true };

        if (criteria.Count == 0)
        {
            result.IsValid = false;
            result.Errors.Add("At least one criterion is required.");
            return Task.FromResult(result);
        }

        var availableFields = criteriaEvaluator.GetAvailableFields();
        var fieldLookup = availableFields.ToDictionary(f => f.Field.ToString(), StringComparer.OrdinalIgnoreCase);

        foreach (var criterion in criteria)
        {
            // Validate field
            if (string.IsNullOrWhiteSpace(criterion.Field))
            {
                result.IsValid = false;
                result.Errors.Add("Criterion field is required.");
                continue;
            }

            if (!fieldLookup.TryGetValue(criterion.Field, out var fieldMeta))
            {
                result.IsValid = false;
                result.Errors.Add($"Unknown field: {criterion.Field}");
                continue;
            }

            // Validate operator for field
            if (Enum.TryParse<SegmentCriteriaField>(criterion.Field, ignoreCase: true, out var field))
            {
                var validOperators = criteriaEvaluator.GetOperatorsForField(field);
                if (!validOperators.Contains(criterion.Operator))
                {
                    result.IsValid = false;
                    result.Errors.Add($"Operator '{criterion.Operator}' is not valid for field '{criterion.Field}'.");
                }
            }

            // Validate value (required for most operators)
            var requiresValue = criterion.Operator != SegmentCriteriaOperator.IsEmpty &&
                               criterion.Operator != SegmentCriteriaOperator.IsNotEmpty;

            var unwrappedValue = criterion.Value.UnwrapJsonElement();
            if (requiresValue && (unwrappedValue == null || string.IsNullOrWhiteSpace(unwrappedValue.ToString())))
            {
                result.IsValid = false;
                result.Errors.Add($"Value is required for operator '{criterion.Operator}'.");
                continue;
            }

            // Validate second value for Between
            var unwrappedValue2 = criterion.Value2.UnwrapJsonElement();
            var isBetween = criterion.Operator == SegmentCriteriaOperator.Between;
            if (isBetween && (unwrappedValue2 == null || string.IsNullOrWhiteSpace(unwrappedValue2.ToString())))
            {
                result.IsValid = false;
                result.Errors.Add("Second value is required for 'Between' operator.");
                continue;
            }

            if (requiresValue)
            {
                if (fieldMeta.ValueType == CriteriaValueType.Boolean)
                {
                    if (!SegmentCriteriaEvaluator.TryConvertToBool(unwrappedValue, out _))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"Field '{criterion.Field}' requires a boolean value (true or false).");
                    }
                }
                else if (fieldMeta.ValueType == CriteriaValueType.Number)
                {
                    var validVal1 = SegmentCriteriaEvaluator.TryParseIntValue(unwrappedValue, out var intVal1);
                    if (!validVal1)
                    {
                        result.IsValid = false;
                        result.Errors.Add($"Field '{criterion.Field}' requires a valid whole number.");
                    }
                    else if (isBetween)
                    {
                        if (!SegmentCriteriaEvaluator.TryParseIntValue(unwrappedValue2, out var intVal2))
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' requires a valid whole number for the upper bound.");
                        }
                        else if (intVal1 > intVal2)
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' range minimum ({intVal1}) must be less than or equal to maximum ({intVal2}).");
                        }
                    }
                }
                else if (fieldMeta.ValueType == CriteriaValueType.Currency)
                {
                    var validVal1 = SegmentCriteriaEvaluator.TryConvertToDecimal(unwrappedValue, out var decVal1);
                    if (!validVal1)
                    {
                        result.IsValid = false;
                        result.Errors.Add($"Field '{criterion.Field}' requires a valid numeric amount.");
                    }
                    else if (isBetween)
                    {
                        if (!SegmentCriteriaEvaluator.TryConvertToDecimal(unwrappedValue2, out var decVal2))
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' requires a valid numeric amount for the upper bound.");
                        }
                        else if (decVal1 > decVal2)
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' range minimum ({decVal1}) must be less than or equal to maximum ({decVal2}).");
                        }
                    }
                }
                else if (fieldMeta.ValueType == CriteriaValueType.Date)
                {
                    var validVal1 = SegmentCriteriaEvaluator.TryConvertToDateTime(unwrappedValue, out var dateVal1);
                    if (!validVal1)
                    {
                        result.IsValid = false;
                        result.Errors.Add($"Field '{criterion.Field}' requires a valid date.");
                    }
                    else if (isBetween)
                    {
                        if (!SegmentCriteriaEvaluator.TryConvertToDateTime(unwrappedValue2, out var dateVal2))
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' requires a valid end date.");
                        }
                        else if (dateVal1.Date > dateVal2.Date)
                        {
                            result.IsValid = false;
                            result.Errors.Add($"Field '{criterion.Field}' start date must be on or before the end date.");
                        }
                    }
                }
                else if (field is SegmentCriteriaField.PurchasedProduct or SegmentCriteriaField.PurchasedCollection &&
                         !SegmentCriteriaEvaluator.TryConvertToGuid(unwrappedValue, out _))
                {
                    result.IsValid = false;
                    result.Errors.Add($"Field '{criterion.Field}' requires a valid selection.");
                }
            }
        }

        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public async Task<int> GetMemberCountAsync(Guid segmentId, CancellationToken ct = default)
    {
        var segment = await GetByIdAsync(segmentId, ct);
        if (segment == null)
            return 0;

        if (segment.SegmentType == CustomerSegmentType.Manual)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var count = await scope.ExecuteWithContextAsync(async db =>
                await db.CustomerSegmentMembers.AsNoTracking().CountAsync(m => m.SegmentId == segmentId, ct));
            scope.Complete();
            return count;
        }
        else
        {
            // For automated segments, use SQL-based count
            var criteriaSet = ParseCriteria(segment);
            if (criteriaSet.Criteria.Count == 0)
                return 0;

            return await criteriaEvaluator.CountMatchingCustomersAsync(criteriaSet, ct);
        }
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, int>> GetMemberCountsAsync(List<Guid> segmentIds, CancellationToken ct = default)
    {
        if (segmentIds.Count == 0)
            return [];

        var distinctSegmentIds = segmentIds.Distinct().ToList();
        Dictionary<Guid, int> result = [];

        // Get all segments and batch count manual segments in a single scope/execution (chunked for SQL Server parameter limit)
        List<CustomerSegment> automatedSegments;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var (loadedAutomated, manualSegmentIds, manualCounts) = await scope.ExecuteWithContextAsync(async db =>
            {
                List<CustomerSegment> loaded = [];
                foreach (var chunk in distinctSegmentIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batch = await db.CustomerSegments
                        .AsNoTracking()
                        .Where(s => chunkIds.Contains(s.Id))
                        .ToListAsync(ct);
                    loaded.AddRange(batch);
                }

                var manualIds = loaded
                    .Where(s => s.SegmentType == CustomerSegmentType.Manual)
                    .Select(s => s.Id)
                    .ToList();

                var automated = loaded
                    .Where(s => s.SegmentType == CustomerSegmentType.Automated)
                    .ToList();

                Dictionary<Guid, int> counts = [];
                if (manualIds.Count > 0)
                {
                    foreach (var chunk in manualIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var batchCounts = await db.CustomerSegmentMembers
                            .AsNoTracking()
                            .Where(m => chunkIds.Contains(m.SegmentId))
                            .GroupBy(m => m.SegmentId)
                            .Select(g => new { SegmentId = g.Key, Count = g.Count() })
                            .ToListAsync(ct);

                        foreach (var entry in batchCounts)
                        {
                            counts[entry.SegmentId] = entry.Count;
                        }
                    }
                }

                return (automated, manualIds, counts);
            });
            scope.Complete();

            automatedSegments = loadedAutomated;
            foreach (var segmentId in manualSegmentIds)
            {
                result[segmentId] = manualCounts.GetValueOrDefault(segmentId, 0);
            }
        }

        // For automated segments, evaluate criteria per segment
        foreach (var segment in automatedSegments)
        {
            var criteriaSet = ParseCriteria(segment);
            if (criteriaSet.Criteria.Count == 0)
            {
                result[segment.Id] = 0;
            }
            else
            {
                result[segment.Id] = await criteriaEvaluator.CountMatchingCustomersAsync(criteriaSet, ct);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetAllMatchingCustomerIdsAsync(Guid segmentId, CancellationToken ct = default)
    {
        var segment = await GetByIdAsync(segmentId, ct);
        if (segment == null)
            return [];

        if (segment.SegmentType == CustomerSegmentType.Manual)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var ids = await scope.ExecuteWithContextAsync(async db =>
                await (
                    from m in db.CustomerSegmentMembers.AsNoTracking()
                    join c in db.Customers.AsNoTracking() on m.CustomerId equals c.Id
                    where m.SegmentId == segmentId && !c.IsAnonymized
                    orderby m.DateAdded descending
                    select m.CustomerId)
                    .ToListAsync(ct));
            scope.Complete();
            return ids;
        }

        var criteriaSet = ParseCriteria(segment);
        if (criteriaSet.Criteria.Count == 0)
            return [];

        return await CollectAllMatchingIdsForCriteriaAsync(criteriaSet, ct);
    }

    /// <inheritdoc />
    /// <inheritdoc />
    public async Task<SegmentStatisticsDto> GetStatisticsForCriteriaAsync(
        SegmentCriteriaSet criteriaSet,
        CancellationToken ct = default)
    {
        if (criteriaSet.Criteria.Count == 0)
            return new SegmentStatisticsDto { TotalMembers = 0 };

        var memberIds = await CollectAllMatchingIdsForCriteriaAsync(criteriaSet, ct);
        return await ComputeStatisticsForMemberIdsAsync(memberIds, memberIds.Count, ct);
    }

    /// <inheritdoc />
    public async Task<(PaginatedList<Guid> Page, SegmentStatisticsDto Statistics)> PreviewCriteriaAsync(
        SegmentCriteriaSet criteriaSet,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        if (criteriaSet.Criteria.Count == 0)
        {
            return (new PaginatedList<Guid>([], 0, page, pageSize), new SegmentStatisticsDto { TotalMembers = 0 });
        }

        var memberIds = await CollectAllMatchingIdsForCriteriaAsync(criteriaSet, ct);
        var stats = await ComputeStatisticsForMemberIdsAsync(memberIds, memberIds.Count, ct);
        var pageItems = memberIds
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        return (new PaginatedList<Guid>(pageItems, memberIds.Count, page, pageSize), stats);
    }

    /// <inheritdoc />
    public async Task<SegmentStatisticsDto> GetStatisticsAsync(Guid segmentId, CancellationToken ct = default)
    {
        var segment = await GetByIdAsync(segmentId, ct);
        if (segment == null)
            return new SegmentStatisticsDto();

        List<Guid> memberIds;
        int totalMembers;

        if (segment.SegmentType == CustomerSegmentType.Manual)
        {
            memberIds = await GetMemberIdsAsync(segmentId, ct);
            totalMembers = memberIds.Count;
        }
        else
        {
            var criteriaSet = ParseCriteria(segment);
            if (criteriaSet.Criteria.Count == 0)
                return new SegmentStatisticsDto { TotalMembers = 0 };

            memberIds = await CollectAllMatchingIdsForCriteriaAsync(criteriaSet, ct);
            totalMembers = memberIds.Count;
        }

        return await ComputeStatisticsForMemberIdsAsync(memberIds, totalMembers, ct);
    }

    private async Task<List<Guid>> CollectAllMatchingIdsForCriteriaAsync(
        SegmentCriteriaSet criteriaSet,
        CancellationToken ct)
    {
        List<Guid> memberIds = [];
        var page = 1;
        int totalPages;

        do
        {
            var matchResult = await criteriaEvaluator.QueryMatchingCustomersAsync(
                criteriaSet,
                page,
                AutomatedStatsPageSize,
                ct);

            memberIds.AddRange(matchResult.Items);
            totalPages = matchResult.TotalPages;
            page++;
        } while (page <= totalPages);

        return memberIds;
    }

    private async Task<SegmentStatisticsDto> ComputeStatisticsForMemberIdsAsync(
        List<Guid> memberIds,
        int totalMembers,
        CancellationToken ct)
    {
        if (totalMembers == 0 || memberIds.Count == 0)
            return new SegmentStatisticsDto { TotalMembers = totalMembers };

        // Fetch invoice data in chunks and aggregate client-side to avoid SQLite ef_sum and SQL Server 2100-param limits
        var distinctMemberIds = memberIds.Distinct().ToList();

        Dictionary<string, (decimal Amount, int OrderCount)> revenueByCurrency;
        int activeCustomers;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (revenueByCurrency, activeCustomers) = await scope.ExecuteWithContextAsync(async db =>
            {
                Dictionary<string, (decimal Amount, int OrderCount)> byCurrency = new(StringComparer.OrdinalIgnoreCase);
                HashSet<Guid> activeIds = [];

                foreach (var chunk in distinctMemberIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var invoiceQuery = db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => chunkIds.Contains(i.CustomerId) && !i.IsDeleted && !i.IsCancelled);

                    var invoiceData = await invoiceQuery
                        .Select(i => new
                        {
                            i.Id,
                            i.CustomerId,
                            i.Total,
                            i.TotalInStoreCurrency,
                            i.StoreCurrencyCode,
                            i.CurrencyCode
                        })
                        .ToListAsync(ct);

                    if (invoiceData.Count == 0)
                    {
                        continue;
                    }

                    var refundsByInvoice = await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(
                        db,
                        invoiceData.Select(i => i.Id).ToList(),
                        ct);

                    foreach (var item in invoiceData)
                    {
                        refundsByInvoice.TryGetValue(item.Id, out var refunds);
                        var netTotal = CustomerSpendMathHelper.ComputeNetInvoiceSpend(
                            item.Total,
                            item.TotalInStoreCurrency,
                            item.StoreCurrencyCode,
                            item.CurrencyCode,
                            refunds);
                        var currency = CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                            item.TotalInStoreCurrency.HasValue,
                            item.StoreCurrencyCode,
                            item.CurrencyCode);

                        var orderCount = CustomerSpendMathHelper.IsOrderWithSpend(refunds) ? 1 : 0;
                        byCurrency[currency] = byCurrency.TryGetValue(currency, out var current)
                            ? (current.Amount + netTotal, current.OrderCount + orderCount)
                            : (netTotal, orderCount);
                        activeIds.Add(item.CustomerId);
                    }
                }

                return (byCurrency, activeIds.Count);
            });
            scope.Complete();
        }

        string? targetCurrency = null;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                targetCurrency = runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        targetCurrency ??= revenueByCurrency.Keys.FirstOrDefault(k => !string.IsNullOrEmpty(k));
        var decimalPlaces = !string.IsNullOrEmpty(targetCurrency) && currencyService != null
            ? currencyService.GetDecimalPlaces(targetCurrency)
            : 2;

        decimal totalRevenue = 0m;
        int convertibleOrderCount = 0;

        if (revenueByCurrency.Count > 0)
        {
            var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;
            var needsConversion = !string.IsNullOrEmpty(targetCurrency) &&
                (revenueByCurrency.Count > 1 ||
                 (!isConcreteStoreScope && revenueByCurrency.Keys.Any(k => !string.IsNullOrEmpty(k) && !string.Equals(k, targetCurrency, StringComparison.OrdinalIgnoreCase))));

            if (needsConversion && exchangeRateCache != null)
            {
                foreach (var (currency, entry) in revenueByCurrency)
                {
                    if (string.IsNullOrEmpty(currency) ||
                        string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        totalRevenue += entry.Amount;
                        convertibleOrderCount += entry.OrderCount;
                        continue;
                    }

                    var rate = await exchangeRateCache.GetRateAsync(currency, targetCurrency!, ct);
                    if (rate is > 0m)
                    {
                        totalRevenue += entry.Amount * rate.Value;
                        convertibleOrderCount += entry.OrderCount;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Unable to convert segment statistics revenue from {FromCurrency} to {ToCurrency}: exchange rate unavailable; excluding unconvertible foreign spend.",
                            currency,
                            targetCurrency);
                    }
                }
            }
            else
            {
                totalRevenue = revenueByCurrency.Values.Sum(v => v.Amount);
                convertibleOrderCount = revenueByCurrency.Values.Sum(v => v.OrderCount);
            }
        }

        var roundedTotalRevenue = Math.Round(totalRevenue, decimalPlaces, MidpointRounding.AwayFromZero);
        var roundedAov = convertibleOrderCount > 0
            ? Math.Round(totalRevenue / convertibleOrderCount, decimalPlaces, MidpointRounding.AwayFromZero)
            : 0m;

        return new SegmentStatisticsDto
        {
            TotalMembers = totalMembers,
            ActiveMembers = activeCustomers,
            TotalRevenue = roundedTotalRevenue,
            AverageOrderValue = roundedAov
        };
    }

    #endregion

    #region Private Helpers

    private static SegmentCriteriaSet ParseCriteria(CustomerSegment segment)
    {
        if (string.IsNullOrWhiteSpace(segment.CriteriaJson))
            return new SegmentCriteriaSet { Criteria = [], MatchMode = segment.MatchMode };

        try
        {
            var criteria = JsonSerializer.Deserialize<List<SegmentCriteria>>(segment.CriteriaJson) ?? [];
            return new SegmentCriteriaSet
            {
                Criteria = criteria,
                MatchMode = segment.MatchMode
            };
        }
        catch (JsonException)
        {
            // Invalid JSON in criteria - return empty criteria set
            return new SegmentCriteriaSet { Criteria = [], MatchMode = segment.MatchMode };
        }
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("IX_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForeignKeyViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("FK_", StringComparison.OrdinalIgnoreCase);
    }

    #endregion
}
