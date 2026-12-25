using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Discounts.Factories;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// Service for managing discounts.
/// </summary>
public class DiscountService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    DiscountFactory discountFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<DiscountService> logger,
    IStoreContext? storeContext = null) : IDiscountService
{
    internal const string ChangedSinceLoadedMessage =
        "Somebody else changed this discount while you were editing it. Nothing was saved. Load the discount again and repeat your changes.";

    private const string CodeChars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int SqliteLockRetryAttempts = 4;
    private const int QueryChunkSize = 500;

    #region CRUD Operations

    /// <inheritdoc />
    public async Task<PaginatedList<Discount>> QueryAsync(DiscountQueryParameters parameters, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId);

            // Apply filters
            if (parameters.Status.HasValue)
            {
                query = query.Where(d => d.Status == parameters.Status.Value);
            }

            if (parameters.Category.HasValue)
            {
                query = query.Where(d => d.Category == parameters.Category.Value);
            }

            if (parameters.Method.HasValue)
            {
                query = query.Where(d => d.Method == parameters.Method.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.SearchTerm))
            {
                var search = parameters.SearchTerm.Trim().ToLowerInvariant();
                query = query.Where(d =>
                    d.Name.ToLower().Contains(search) ||
                    (d.Code != null && d.Code.ToLower().Contains(search)));
            }

            // Apply ordering
            query = parameters.OrderBy switch
            {
                DiscountOrderBy.Name => parameters.Descending
                    ? query.OrderByDescending(d => d.Name)
                    : query.OrderBy(d => d.Name),
                DiscountOrderBy.StartsAt => parameters.Descending
                    ? query.OrderByDescending(d => d.StartsAt)
                    : query.OrderBy(d => d.StartsAt),
                DiscountOrderBy.EndsAt => parameters.Descending
                    ? query.OrderByDescending(d => d.EndsAt)
                    : query.OrderBy(d => d.EndsAt),
                DiscountOrderBy.UsageCount => parameters.Descending
                    ? query.OrderByDescending(d => db.DiscountUsages.Count(u =>
                        u.DiscountId == d.Id &&
                        !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled))))
                        .ThenByDescending(d => d.DateCreated)
                    : query.OrderBy(d => db.DiscountUsages.Count(u =>
                        u.DiscountId == d.Id &&
                        !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled))))
                        .ThenBy(d => d.DateCreated),
                DiscountOrderBy.Priority => parameters.Descending
                    ? query.OrderByDescending(d => d.Priority)
                    : query.OrderBy(d => d.Priority),
                _ => parameters.Descending
                    ? query.OrderByDescending(d => d.DateCreated)
                    : query.OrderBy(d => d.DateCreated)
            };

            // Get total count
            var totalCount = await query.CountAsync(ct);

            // Apply pagination
            var items = await query
                .Skip((parameters.Page - 1) * parameters.PageSize)
                .Take(parameters.PageSize)
                .ToListAsync(ct);

            return new PaginatedList<Discount>(items, totalCount, parameters.Page, parameters.PageSize);
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<Discount?> GetByIdAsync(Guid discountId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .FirstOrDefaultAsync(d => d.Id == discountId, ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public Task<Discount?> GetByCodeAsync(string code, CancellationToken ct = default) =>
        GetByCodeAsync(code, excludeBasketId: null, ct);

    public async Task<Discount?> GetByCodeAsync(string code, Guid? excludeBasketId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var normalizedCode = code.Trim().ToUpperInvariant();
        var now = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var discountQuery = db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId);
            var poolQuery = db.DiscountCouponCodes
                .AsNoTracking()
                .Include(c => c.Discount)
                .ApplyStoreScope(storeContext, c => c.StoreId);

            var direct = await discountQuery
                .FirstOrDefaultAsync(d => d.Code == normalizedCode, ct);
            if (direct != null)
            {
                return direct;
            }

            var poolCode = await poolQuery
                .FirstOrDefaultAsync(c => c.Code == normalizedCode, ct);

            if (poolCode == null ||
                poolCode.Discount == null ||
                poolCode.IsRevoked ||
                (poolCode.ExpiresAtUtc.HasValue && poolCode.ExpiresAtUtc.Value < now))
            {
                return null;
            }

            if (poolCode.RedemptionCount < poolCode.MaxRedemptions)
            {
                return poolCode.Discount;
            }

            if (excludeBasketId is not { } basketId || basketId == Guid.Empty)
            {
                return null;
            }

            // An unpaid invoice of this very basket may hold a use. It gives that use back when the shopper pays for a
            // newer invoice, so it does not count against them. Older versions kept only the last invoice, on the code.
            var heldByThisBasket = await db.Invoices
                .AsNoTracking()
                .CountAsync(
                    i => i.BasketId == basketId &&
                         !i.IsDeleted &&
                         !i.IsCancelled &&
                         !i.Payments!.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment) &&
                         (i.Id == poolCode.RedeemedInvoiceId ||
                          db.DiscountUsages.Any(u => u.InvoiceId == i.Id && u.DiscountCouponCodeId == poolCode.Id)),
                    ct);

            return poolCode.RedemptionCount - heldByThisBasket < poolCode.MaxRedemptions ? poolCode.Discount : null;
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Discount>> CreateAsync(CreateDiscountParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Discount>();

        // Validate name
        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Discount name is required.");
            return result;
        }

        if (parameters.Name.Trim().Length > 300)
        {
            result.AddErrorMessage("Discount name cannot exceed 300 characters.");
            return result;
        }

        // Validate code for code-based discounts (bulk code pools can omit a single master code)
        if (parameters.Method == DiscountMethod.Code)
        {
            if (!parameters.IsBulkCodePool && string.IsNullOrWhiteSpace(parameters.Code))
            {
                result.AddErrorMessage("Discount code is required for code-based discounts.");
                return result;
            }

            if (!string.IsNullOrWhiteSpace(parameters.Code))
            {
                if (parameters.Code.Trim().Length > 50)
                {
                    result.AddErrorMessage("Discount code cannot exceed 50 characters.");
                    return result;
                }

                var codeAvailable = await IsCodeAvailableAsync(parameters.Code, null, ct);
                if (!codeAvailable)
                {
                    result.AddErrorMessage($"Discount code '{parameters.Code}' is already in use.");
                    return result;
                }
            }
        }

        // Preserve backward compatibility for programmatic callers creating FreeShipping discounts
        // without explicitly specifying ValueType (defaults to FixedAmount=0, Value=0).
        if (parameters.Category == DiscountCategory.FreeShipping &&
            parameters.ValueType == Accounting.Models.DiscountValueType.FixedAmount &&
            parameters.Value == 0m &&
            !(parameters.Tiers is { Count: > 0 } || parameters.CurrencyValues is { Count: > 0 }))
        {
            parameters.ValueType = Accounting.Models.DiscountValueType.Free;
        }

        // Validate value (BuyXGetY, Free value type, tiered discounts, and per-currency fixed pools do not require a positive top-level Value)
        var hasDynamicRewardValues = parameters.Tiers is { Count: > 0 } || parameters.CurrencyValues is { Count: > 0 };
        var requiresPositiveValue = parameters.Category is DiscountCategory.AmountOffProducts or DiscountCategory.AmountOffOrder or DiscountCategory.FreeShipping
            && parameters.ValueType != Accounting.Models.DiscountValueType.Free
            && !hasDynamicRewardValues;
        if (requiresPositiveValue && parameters.Value <= 0)
        {
            result.AddErrorMessage("Discount value must be greater than zero.");
            return result;
        }

        if (parameters.Value < 0)
        {
            result.AddErrorMessage("Discount value cannot be negative.");
            return result;
        }

        // Validate percentage doesn't exceed 100
        if (parameters.Category is DiscountCategory.AmountOffProducts or DiscountCategory.AmountOffOrder or DiscountCategory.FreeShipping &&
            parameters.ValueType == Accounting.Models.DiscountValueType.Percentage &&
            parameters.Value > 100)
        {
            result.AddErrorMessage("Percentage discount cannot exceed 100%.");
            return result;
        }

        if (parameters.MaxDiscountAmount.HasValue && parameters.MaxDiscountAmount.Value <= 0)
        {
            result.AddErrorMessage("Maximum discount amount cap must be greater than zero.");
            return result;
        }

        // Validate usage limits are positive when specified
        if (parameters.TotalUsageLimit.HasValue && parameters.TotalUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Total usage limit must be greater than zero.");
            return result;
        }

        if (parameters.PerCustomerUsageLimit.HasValue && parameters.PerCustomerUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Per-customer usage limit must be greater than zero.");
            return result;
        }

        if (parameters.PerOrderUsageLimit.HasValue && parameters.PerOrderUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Per-order usage limit must be greater than zero.");
            return result;
        }

        // Validate date range
        var effectiveCreateStartsAt = parameters.StartsAt ?? DateTime.UtcNow;
        if (parameters.EndsAt.HasValue && parameters.EndsAt.Value < effectiveCreateStartsAt)
        {
            result.AddErrorMessage("End date must be after start date.");
            return result;
        }

        // Validate BOGO config
        if (parameters.Category == DiscountCategory.BuyXGetY)
        {
            if (parameters.BuyXGetYConfig == null)
            {
                result.AddErrorMessage("Buy X Get Y configuration is required for BOGO discounts.");
                return result;
            }

            var bogoError = ValidateBuyXGetYConfig(parameters.BuyXGetYConfig);
            if (bogoError != null)
            {
                result.AddErrorMessage(bogoError);
                return result;
            }
        }

        // Validate Free Shipping config
        if (parameters.Category == DiscountCategory.FreeShipping)
        {
            if (parameters.FreeShippingConfig == null)
            {
                result.AddErrorMessage("Free shipping configuration is required for free shipping discounts.");
                return result;
            }

            if (parameters.FreeShippingConfig.ExcludeRatesOverAmount &&
                parameters.FreeShippingConfig.ExcludeRatesOverValue.HasValue &&
                parameters.FreeShippingConfig.ExcludeRatesOverValue.Value < 0)
            {
                result.AddErrorMessage("Shipping rate exclusion threshold cannot be negative.");
                return result;
            }
        }

        // Validate requirement value is non-negative
        if (parameters.RequirementValue.HasValue && parameters.RequirementValue.Value < 0)
        {
            result.AddErrorMessage("Requirement value cannot be negative.");
            return result;
        }

        // Validate eligibility rule references exist
        if (parameters.EligibilityRules != null)
        {
            var validationResult = await ValidateEligibilityRulesAsync(parameters.EligibilityRules, ct);
            if (!string.IsNullOrEmpty(validationResult))
            {
                result.AddErrorMessage(validationResult);
                return result;
            }
        }

        // Validate target rule references exist
        if (parameters.TargetRules != null)
        {
            var validationResult = await ValidateTargetRulesAsync(parameters.TargetRules, ct);
            if (!string.IsNullOrEmpty(validationResult))
            {
                result.AddErrorMessage(validationResult);
                return result;
            }
        }

        // Create discount and attach all rules/configs BEFORE DiscountCreatingNotification
        // so notification handlers can inspect or modify the complete entity.
        var discount = discountFactory.Create(parameters);
        if (discount.RequirementType == DiscountRequirementType.None)
        {
            discount.RequirementValue = null;
        }

        if (parameters.TargetRules != null)
        {
            var rules = parameters.TargetRules.Select(discountFactory.CreateTargetRule).ToList();
            discount.SetTargetRules(rules);
        }

        if (parameters.EligibilityRules != null)
        {
            var rules = parameters.EligibilityRules.Select(discountFactory.CreateEligibilityRule).ToList();
            discount.SetEligibilityRules(rules);
        }

        if (parameters.Category == DiscountCategory.BuyXGetY && parameters.BuyXGetYConfig != null)
        {
            var bogoConfig = discountFactory.CreateBuyXGetYConfig(parameters.BuyXGetYConfig);
            discount.SetBuyXGetYConfig(bogoConfig);
        }

        if (parameters.Category == DiscountCategory.FreeShipping && parameters.FreeShippingConfig != null)
        {
            var shippingConfig = discountFactory.CreateFreeShippingConfig(parameters.FreeShippingConfig);
            discount.SetFreeShippingConfig(shippingConfig);
        }

        // Publish "Before" notification - handlers can modify or cancel
        var creatingNotification = new DiscountCreatingNotification(discount);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Discount creation cancelled.");
            return result;
        }

        Discount? createdBefore = null;
        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    if (parameters.RequestedId.HasValue)
                    {
                        createdBefore = await db.Discounts.AsNoTracking().FirstOrDefaultAsync(d => d.Id == discount.Id, ct);
                        if (createdBefore != null)
                        {
                            return false;
                        }
                    }

                    discount.StoreId ??= storeContext?.GetStampStoreId();
                    db.Discounts.Add(discount);
                    await db.SaveChangesAsync(ct);
                    return true;
                });

                scope.Complete();
            }
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            result.AddErrorMessage($"Discount code '{discount.Code}' is already in use.");
            return result;
        }

        if (createdBefore != null)
        {
            result.ResultObject = createdBefore;
            result.AddWarningMessage("This discount was already created by an earlier attempt.");
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new DiscountCreatedNotification(discount), ct);

        result.ResultObject = discount;
        result.AddSuccessMessage($"Discount '{discount.Name}' created successfully.");
        logger.LogInformation("Created discount {DiscountId} - {DiscountName}", discount.Id, discount.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Discount>> UpdateAsync(Guid discountId, UpdateDiscountParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Discount>();

        Discount? discount;
        Discount? original = null;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            discount = await readScope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == discountId, ct);
                original = found == null ? null : (Discount)db.Entry(found).CurrentValues.ToObject();
                return found;
            });
            readScope.Complete();
        }

        if (discount == null || original == null)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        if (IsChangedSinceLoaded(discount, parameters))
        {
            result.AddErrorMessage(ChangedSinceLoadedMessage);
            return result;
        }

        // Validate updated fields before mutating or notifying
        if (parameters.Name != null)
        {
            if (string.IsNullOrWhiteSpace(parameters.Name))
            {
                result.AddErrorMessage("Discount name is required.");
                return result;
            }

            if (parameters.Name.Trim().Length > 300)
            {
                result.AddErrorMessage("Discount name cannot exceed 300 characters.");
                return result;
            }
        }

        var effectiveIsBulkCodePool = parameters.IsBulkCodePool ?? discount.IsBulkCodePool;
        if (discount.Method == DiscountMethod.Code && parameters.Code != null)
        {
            if (!effectiveIsBulkCodePool && string.IsNullOrWhiteSpace(parameters.Code))
            {
                result.AddErrorMessage("Discount code is required for code-based discounts.");
                return result;
            }

            if (!string.IsNullOrWhiteSpace(parameters.Code))
            {
                if (parameters.Code.Trim().Length > 50)
                {
                    result.AddErrorMessage("Discount code cannot exceed 50 characters.");
                    return result;
                }

                var normalizedNewCode = parameters.Code.Trim().ToUpperInvariant();
                if (!string.Equals(normalizedNewCode, discount.Code, StringComparison.OrdinalIgnoreCase))
                {
                    var codeAvailable = await IsCodeAvailableAsync(normalizedNewCode, discountId, ct);
                    if (!codeAvailable)
                    {
                        result.AddErrorMessage($"Discount code '{parameters.Code}' is already in use.");
                        return result;
                    }
                }
            }
        }

        var effectiveValueType = parameters.ValueType ?? discount.ValueType;
        var effectiveValue = parameters.Value ?? discount.Value;
        var hasDynamicRewardValues =
            (parameters.ClearTiers ? [] : parameters.Tiers ?? discount.Tiers).Count > 0 ||
            (parameters.ClearCurrencyValues ? [] : parameters.CurrencyValues ?? discount.CurrencyValues).Count > 0;
        var requiresPositiveValue = discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.AmountOffOrder or DiscountCategory.FreeShipping
            && effectiveValueType != Accounting.Models.DiscountValueType.Free
            && !hasDynamicRewardValues;
        if (parameters.Value.HasValue)
        {
            if (requiresPositiveValue && parameters.Value.Value <= 0)
            {
                result.AddErrorMessage("Discount value must be greater than zero.");
                return result;
            }

            if (parameters.Value.Value < 0)
            {
                result.AddErrorMessage("Discount value cannot be negative.");
                return result;
            }
        }

        if (discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.AmountOffOrder or DiscountCategory.FreeShipping &&
            (parameters.Value.HasValue || parameters.ValueType.HasValue) &&
            effectiveValueType == Accounting.Models.DiscountValueType.Percentage &&
            effectiveValue > 100)
        {
            result.AddErrorMessage("Percentage discount cannot exceed 100%.");
            return result;
        }

        if (parameters.MaxDiscountAmount.HasValue && parameters.MaxDiscountAmount.Value <= 0)
        {
            result.AddErrorMessage("Maximum discount amount cap must be greater than zero.");
            return result;
        }

        if (parameters.TotalUsageLimit.HasValue && parameters.TotalUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Total usage limit must be greater than zero.");
            return result;
        }

        if (parameters.PerCustomerUsageLimit.HasValue && parameters.PerCustomerUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Per-customer usage limit must be greater than zero.");
            return result;
        }

        if (parameters.PerOrderUsageLimit.HasValue && parameters.PerOrderUsageLimit.Value <= 0)
        {
            result.AddErrorMessage("Per-order usage limit must be greater than zero.");
            return result;
        }

        var effectiveStartsAt = parameters.StartsAt ?? discount.StartsAt;
        var effectiveEndsAt = parameters.ClearEndsAt
            ? null
            : parameters.EndsAt ?? discount.EndsAt;
        if (effectiveEndsAt.HasValue && effectiveEndsAt.Value < effectiveStartsAt)
        {
            result.AddErrorMessage("End date must be after start date.");
            return result;
        }

        if (parameters.RequirementValue.HasValue && parameters.RequirementValue.Value < 0)
        {
            result.AddErrorMessage("Requirement value cannot be negative.");
            return result;
        }

        if (parameters.BuyXGetYConfig != null && discount.Category == DiscountCategory.BuyXGetY)
        {
            var bogoError = ValidateBuyXGetYConfig(parameters.BuyXGetYConfig);
            if (bogoError != null)
            {
                result.AddErrorMessage(bogoError);
                return result;
            }
        }

        if (parameters.FreeShippingConfig != null && discount.Category == DiscountCategory.FreeShipping)
        {
            if (parameters.FreeShippingConfig.ExcludeRatesOverAmount &&
                parameters.FreeShippingConfig.ExcludeRatesOverValue.HasValue &&
                parameters.FreeShippingConfig.ExcludeRatesOverValue.Value < 0)
            {
                result.AddErrorMessage("Shipping rate exclusion threshold cannot be negative.");
                return result;
            }
        }

        if (parameters.EligibilityRules != null)
        {
            var validationResult = await ValidateEligibilityRulesAsync(parameters.EligibilityRules, ct);
            if (!string.IsNullOrEmpty(validationResult))
            {
                result.AddErrorMessage(validationResult);
                return result;
            }
        }

        if (parameters.TargetRules != null)
        {
            var validationResult = await ValidateTargetRulesAsync(parameters.TargetRules, ct);
            if (!string.IsNullOrEmpty(validationResult))
            {
                result.AddErrorMessage(validationResult);
                return result;
            }
        }

        // Apply mutations BEFORE publishing DiscountSavingNotification so handlers see proposed changes
        // and any modifications made by handlers are preserved (not persisted unless allowed).
        if (parameters.Name != null)
            discount.Name = parameters.Name.Trim();

        if (parameters.Description != null)
            discount.Description = string.IsNullOrWhiteSpace(parameters.Description) ? null : parameters.Description.Trim();

        if (parameters.Code != null && discount.Method == DiscountMethod.Code)
            discount.Code = string.IsNullOrWhiteSpace(parameters.Code) ? null : parameters.Code.Trim().ToUpperInvariant();

        if (parameters.ValueType.HasValue)
            discount.ValueType = parameters.ValueType.Value;

        if (parameters.Value.HasValue)
            discount.Value = parameters.Value.Value;

        if (parameters.StartsAt.HasValue)
            discount.StartsAt = parameters.StartsAt.Value;

        if (parameters.EndsAt.HasValue)
            discount.EndsAt = parameters.EndsAt.Value;
        else if (parameters.ClearEndsAt)
            discount.EndsAt = null;

        if (parameters.Timezone != null)
            discount.Timezone = string.IsNullOrWhiteSpace(parameters.Timezone) ? null : parameters.Timezone.Trim();

        if (parameters.TotalUsageLimit.HasValue)
            discount.TotalUsageLimit = parameters.TotalUsageLimit.Value;
        else if (parameters.ClearTotalUsageLimit)
            discount.TotalUsageLimit = null;

        if (parameters.PerCustomerUsageLimit.HasValue)
            discount.PerCustomerUsageLimit = parameters.PerCustomerUsageLimit.Value;
        else if (parameters.ClearPerCustomerUsageLimit)
            discount.PerCustomerUsageLimit = null;

        if (parameters.PerOrderUsageLimit.HasValue)
            discount.PerOrderUsageLimit = parameters.PerOrderUsageLimit.Value;
        else if (parameters.ClearPerOrderUsageLimit)
            discount.PerOrderUsageLimit = null;

        if (parameters.MaxDiscountAmount.HasValue)
            discount.MaxDiscountAmount = parameters.MaxDiscountAmount.Value;
        else if (parameters.ClearMaxDiscountAmount)
            discount.MaxDiscountAmount = null;

        if (parameters.FirstOrderOnly.HasValue)
            discount.FirstOrderOnly = parameters.FirstOrderOnly.Value;

        if (parameters.ClearAllowedChannels)
            discount.SetAllowedChannels(null);
        else if (parameters.AllowedChannels != null)
            discount.SetAllowedChannels(parameters.AllowedChannels);

        if (parameters.ClearAllowedMarketIds)
            discount.SetAllowedMarketIds(null);
        else if (parameters.AllowedMarketIds != null)
            discount.SetAllowedMarketIds(parameters.AllowedMarketIds);

        if (parameters.RequirementType.HasValue)
        {
            discount.RequirementType = parameters.RequirementType.Value;
            if (discount.RequirementType == DiscountRequirementType.None)
            {
                discount.RequirementValue = null;
            }
        }

        if (parameters.RequirementValue.HasValue && discount.RequirementType != DiscountRequirementType.None)
            discount.RequirementValue = parameters.RequirementValue.Value;

        if (parameters.CanCombineWithProductDiscounts.HasValue)
            discount.CanCombineWithProductDiscounts = parameters.CanCombineWithProductDiscounts.Value;

        if (parameters.CanCombineWithOrderDiscounts.HasValue)
            discount.CanCombineWithOrderDiscounts = parameters.CanCombineWithOrderDiscounts.Value;

        if (parameters.CanCombineWithShippingDiscounts.HasValue)
            discount.CanCombineWithShippingDiscounts = parameters.CanCombineWithShippingDiscounts.Value;

        if (parameters.ApplyAfterTax.HasValue)
            discount.ApplyAfterTax = parameters.ApplyAfterTax.Value;

        if (parameters.Priority.HasValue)
            discount.Priority = parameters.Priority.Value;

        if (parameters.ShowInFeed.HasValue)
            discount.ShowInFeed = parameters.ShowInFeed.Value;

        if (parameters.FeedPromotionName != null)
            discount.FeedPromotionName = string.IsNullOrWhiteSpace(parameters.FeedPromotionName) ? null : parameters.FeedPromotionName.Trim();

        if (parameters.IsBulkCodePool.HasValue)
            discount.IsBulkCodePool = parameters.IsBulkCodePool.Value;

        if (parameters.RewardType.HasValue)
            discount.RewardType = parameters.RewardType.Value;

        if (parameters.ClearRuleTree)
            discount.SetRuleTree(null);
        else if (parameters.RuleTree != null)
            discount.SetRuleTree(parameters.RuleTree);

        if (parameters.ClearCurrencyValues)
            discount.SetCurrencyValues(null);
        else if (parameters.CurrencyValues != null)
            discount.SetCurrencyValues(parameters.CurrencyValues);

        if (parameters.ClearTiers)
            discount.SetTiers(null);
        else if (parameters.Tiers != null)
            discount.SetTiers(parameters.Tiers);

        var scheduleUpdated = parameters.StartsAt.HasValue || parameters.EndsAt.HasValue || parameters.ClearEndsAt;
        if (scheduleUpdated && discount.Status is not (DiscountStatus.Disabled or DiscountStatus.Draft))
        {
            var now = DateTime.UtcNow;
            if (discount.StartsAt > now)
            {
                discount.Status = DiscountStatus.Scheduled;
            }
            else if (discount.EndsAt.HasValue && discount.EndsAt.Value < now)
            {
                discount.Status = DiscountStatus.Expired;
            }
            else
            {
                discount.Status = DiscountStatus.Active;
            }
        }

        discount.DateUpdated = DateTime.UtcNow;

        // Update target rules if provided
        if (parameters.TargetRules != null)
        {
            var rules = parameters.TargetRules.Select(discountFactory.CreateTargetRule).ToList();
            discount.SetTargetRules(rules);
        }

        // Update eligibility rules if provided
        if (parameters.EligibilityRules != null)
        {
            var rules = parameters.EligibilityRules.Select(discountFactory.CreateEligibilityRule).ToList();
            discount.SetEligibilityRules(rules);
        }

        // Update BOGO config if provided
        if (parameters.BuyXGetYConfig != null && discount.Category == DiscountCategory.BuyXGetY)
        {
            var bogoConfig = discountFactory.CreateBuyXGetYConfig(parameters.BuyXGetYConfig);
            discount.SetBuyXGetYConfig(bogoConfig);
        }

        // Update Free Shipping config if provided
        if (parameters.FreeShippingConfig != null && discount.Category == DiscountCategory.FreeShipping)
        {
            var shippingConfig = discountFactory.CreateFreeShippingConfig(parameters.FreeShippingConfig);
            discount.SetFreeShippingConfig(shippingConfig);
        }

        // Publish "Before" notification - handlers can inspect/modify proposed changes or cancel
        var savingNotification = new DiscountSavingNotification(discount);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Discount update cancelled.");
            return result;
        }

        try
        {
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                var problem = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    if (parameters.CheckBeforeSave != null || parameters.LoadedDateUpdated.HasValue)
                    {
                        await SqlServerRowLock.AcquireAsync<Discount>(db, discountId, ct);
                    }

                    var current = await db.Discounts.FirstOrDefaultAsync(d => d.Id == discountId, ct);
                    if (current == null)
                    {
                        return "Discount not found.";
                    }

                    if (IsChangedSinceLoaded(current, parameters))
                    {
                        return ChangedSinceLoadedMessage;
                    }

                    if (parameters.CheckBeforeSave?.Invoke(current) is { } changed)
                    {
                        return changed;
                    }

                    // Write only what this update changed, so a value someone else saved since the read stays.
                    var before = db.Entry(original).CurrentValues;
                    var after = db.Entry(discount).CurrentValues;
                    var now = db.Entry(current).CurrentValues;
                    foreach (var property in before.Properties)
                    {
                        if (!Equals(before[property], after[property]))
                        {
                            now[property] = after[property];
                        }
                    }

                    await db.SaveChangesAsync(ct);
                    discount = current;
                    return null;
                });
                writeScope.Complete();
                if (problem != null)
                {
                    result.AddErrorMessage(problem);
                    return result;
                }
            }
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            result.AddErrorMessage($"Discount code '{discount.Code}' is already in use.");
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new DiscountSavedNotification(discount), ct);

        result.ResultObject = discount;
        result.AddSuccessMessage($"Discount '{discount.Name}' updated successfully.");
        logger.LogInformation("Updated discount {DiscountId} - {DiscountName}", discount.Id, discount.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid discountId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        Discount? discount;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            discount = await readScope.ExecuteWithContextAsync(async db =>
                await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == discountId, ct));
            readScope.Complete();
        }

        if (discount == null)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var deletingNotification = new DiscountDeletingNotification(discount);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, ct))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Discount deletion cancelled.");
            return result;
        }

        bool deleted;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            deleted = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.Discounts
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == discountId, ct);
                if (tracked == null)
                {
                    return false;
                }

                db.Discounts.Remove(tracked);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        if (!deleted)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new DiscountDeletedNotification(discount), ct);

        result.ResultObject = true;
        result.AddSuccessMessage($"Discount '{discount.Name}' deleted successfully.");
        logger.LogInformation("Deleted discount {DiscountId} - {DiscountName}", discountId, discount.Name);

        return result;
    }

    #endregion

    #region Bulk Operations

    /// <inheritdoc />
    public async Task<List<Discount>> GetActiveAutomaticDiscountsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d =>
                    d.Method == DiscountMethod.Automatic &&
                    d.Status == DiscountStatus.Active &&
                    d.StartsAt <= now &&
                    (d.EndsAt == null || d.EndsAt >= now));

            return await query
                .OrderBy(d => d.Priority)
                .ThenBy(d => d.DateCreated)
                .ThenBy(d => d.Id)
                .ToListAsync(ct);
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> HasActiveCodeDiscountsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        List<(Guid Id, int? TotalUsageLimit)> activeDiscounts;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            activeDiscounts = await scope.ExecuteWithContextAsync(async db =>
            {
                var rows = await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d =>
                        d.Method == DiscountMethod.Code &&
                        d.Status == DiscountStatus.Active &&
                        d.StartsAt <= now &&
                        (d.EndsAt == null || d.EndsAt >= now))
                    .Select(d => new { d.Id, d.TotalUsageLimit })
                    .ToListAsync(ct);
                return rows.Select(d => (d.Id, d.TotalUsageLimit)).ToList();
            });
            scope.Complete();
        }

        if (activeDiscounts.Count == 0)
            return false;

        // For discounts with no usage limit, return true immediately
        if (activeDiscounts.Any(d => d.TotalUsageLimit == null))
            return true;

        // Get usage counts for discounts that have limits
        var discountIds = activeDiscounts.Select(d => d.Id).ToList();
        var usageCounts = await GetUsageCountsAsync(discountIds, ct);

        // Return true if any discount has remaining uses
        return activeDiscounts.Any(d =>
            usageCounts.GetValueOrDefault(d.Id, 0) < d.TotalUsageLimit);
    }

    /// <inheritdoc />
    public async Task<List<Discount>> GetByIdsAsync(List<Guid> discountIds, CancellationToken ct = default)
    {
        if (discountIds.Count == 0)
        {
            return [];
        }

        var distinctIds = discountIds.Distinct().ToList();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (distinctIds.Count <= 500)
            {
                return await db.Discounts
                    .AsNoTracking()
                    .Where(d => distinctIds.Contains(d.Id))
                    .ToListAsync(ct);
            }

            List<Discount> loaded = [];
            foreach (var chunk in distinctIds.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.Discounts
                    .AsNoTracking()
                    .Where(d => chunkIds.Contains(d.Id))
                    .ToListAsync(ct);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    #endregion

    #region Status Management

    /// <inheritdoc />
    public async Task<CrudResult<Discount>> ActivateAsync(Guid discountId, CancellationToken ct = default)
    {
        return await UpdateStatusAsync(
            discountId,
            (discount, now) => discount.EndsAt.HasValue && discount.EndsAt.Value < now
                ? DiscountStatus.Expired
                : discount.StartsAt > now
                    ? DiscountStatus.Scheduled
                    : DiscountStatus.Active,
            "Discount activation cancelled.",
            "Discount '{0}' activated.",
            "Activated discount {DiscountId}",
            ct);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Discount>> DeactivateAsync(Guid discountId, CancellationToken ct = default)
    {
        return await UpdateStatusAsync(
            discountId,
            (_, _) => DiscountStatus.Disabled,
            "Discount deactivation cancelled.",
            "Discount '{0}' deactivated.",
            "Deactivated discount {DiscountId}",
            ct);
    }

    private async Task<CrudResult<Discount>> UpdateStatusAsync(
        Guid discountId,
        Func<Discount, DateTime, DiscountStatus> resolveStatus,
        string cancelledMessage,
        string successMessageFormat,
        string logMessageFormat,
        CancellationToken ct)
    {
        var result = new CrudResult<Discount>();

        Discount? discount;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            discount = await readScope.ExecuteWithContextAsync(async db =>
                await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == discountId, ct));
            readScope.Complete();
        }

        if (discount == null)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        var now = DateTime.UtcNow;
        var oldStatus = discount.Status;
        var newStatus = resolveStatus(discount, now);

        // Publish "Before" notification - handlers can cancel
        var statusChangingNotification = new DiscountStatusChangingNotification(discount, oldStatus, newStatus);
        if (await notificationPublisher.PublishCancelableAsync(statusChangingNotification, ct))
        {
            result.AddErrorMessage(statusChangingNotification.CancelReason ?? cancelledMessage);
            return result;
        }

        Discount? updatedDiscount;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            updatedDiscount = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.Discounts
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == discountId, ct);
                if (tracked == null)
                {
                    return null;
                }

                tracked.Status = newStatus;
                tracked.DateUpdated = now;
                await db.SaveChangesAsync(ct);
                return tracked;
            });
            writeScope.Complete();
        }

        if (updatedDiscount == null)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        discount = updatedDiscount;

        // Publish "After" notification
        await notificationPublisher.PublishAsync(new DiscountStatusChangedNotification(discount, oldStatus, newStatus), ct);

        result.ResultObject = discount;
        result.AddSuccessMessage(string.Format(successMessageFormat, discount.Name));
        logger.LogInformation(logMessageFormat, discountId);

        return result;
    }

    /// <inheritdoc />
    public async Task UpdateExpiredDiscountsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        // Step 1: Read candidate transitions in a short read scope so cancelable notifications never run inside a write scope
        List<Discount> expiredCandidates;
        List<Discount> scheduledCandidates;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (expiredCandidates, scheduledCandidates) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var expired = await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d =>
                        d.Status == DiscountStatus.Active &&
                        d.EndsAt.HasValue &&
                        d.EndsAt < now)
                    .ToListAsync(ct);

                var scheduled = await db.Discounts
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d =>
                        d.Status == DiscountStatus.Scheduled &&
                        d.StartsAt <= now)
                    .ToListAsync(ct);

                return (expired, scheduled);
            });
            readScope.Complete();
        }

        if (expiredCandidates.Count == 0 && scheduledCandidates.Count == 0)
        {
            return;
        }

        // Step 2: Publish cancelable notifications OUTSIDE any EFCoreScope
        var approvedTransitions = new Dictionary<Guid, (DiscountStatus OldStatus, DiscountStatus NewStatus)>();

        foreach (var discount in expiredCandidates)
        {
            var changingNotification = new DiscountStatusChangingNotification(discount, DiscountStatus.Active, DiscountStatus.Expired);
            if (!await notificationPublisher.PublishCancelableAsync(changingNotification, ct))
            {
                approvedTransitions[discount.Id] = (DiscountStatus.Active, DiscountStatus.Expired);
            }
        }

        foreach (var discount in scheduledCandidates)
        {
            var targetStatus = discount.EndsAt.HasValue && discount.EndsAt.Value < now
                ? DiscountStatus.Expired
                : DiscountStatus.Active;

            var changingNotification = new DiscountStatusChangingNotification(discount, DiscountStatus.Scheduled, targetStatus);
            if (!await notificationPublisher.PublishCancelableAsync(changingNotification, ct))
            {
                approvedTransitions[discount.Id] = (DiscountStatus.Scheduled, targetStatus);
            }
        }

        if (approvedTransitions.Count == 0)
        {
            return;
        }

        // Step 3: Persist approved transitions in a short write scope with SQLite lock retry
        var approvedIds = approvedTransitions.Keys.ToList();
        var updatedTransitions = await ExecuteWithSqliteLockRetryAsync(async () =>
        {
            var persisted = new List<(Discount Discount, DiscountStatus OldStatus, DiscountStatus NewStatus)>();

            using var writeScope = efCoreScopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var discountsToUpdate = await db.Discounts
                    .Where(d => approvedIds.Contains(d.Id))
                    .ToListAsync(ct);

                var expiredCount = 0;
                var activatedCount = 0;

                foreach (var discount in discountsToUpdate)
                {
                    if (!approvedTransitions.TryGetValue(discount.Id, out var transition))
                    {
                        continue;
                    }

                    // Re-verify status still matches expected starting state
                    if (discount.Status != transition.OldStatus)
                    {
                        continue;
                    }

                    discount.Status = transition.NewStatus;
                    discount.DateUpdated = now;
                    persisted.Add((discount, transition.OldStatus, transition.NewStatus));

                    if (transition.NewStatus == DiscountStatus.Expired)
                        expiredCount++;
                    else if (transition.NewStatus == DiscountStatus.Active)
                        activatedCount++;
                }

                if (persisted.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                    logger.LogInformation(
                        "Discount status update: {ExpiredCount} expired, {ActivatedCount} activated",
                        expiredCount,
                        activatedCount);
                }

                return true;
            });

            writeScope.Complete();
            return persisted;
        }, ct);

        // Step 4: Publish "After" notifications AFTER scope completion
        foreach (var (discount, oldStatus, newStatus) in updatedTransitions)
        {
            await notificationPublisher.PublishAsync(
                new DiscountStatusChangedNotification(discount, oldStatus, newStatus), ct);
        }
    }

    #endregion

    #region Code Generation & Validation

    /// <inheritdoc />
    [Obsolete("Use GenerateUniqueCodeAsync instead to avoid synchronous blocking on database I/O.")]
    public string GenerateUniqueCode(int length = 8)
    {
        Task<string> task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(() => GenerateUniqueCodeAsync(length));
        }

        return task.GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public async Task<string> GenerateUniqueCodeAsync(int length = 8, CancellationToken ct = default)
    {
        var clampedLength = Math.Clamp(length, 4, 32);
        const int maxAttempts = 10;

        using var scope = efCoreScopeProvider.CreateScope();
        var code = await scope.ExecuteWithContextAsync(async db =>
        {
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                var candidate = CreateRandomCode(clampedLength);
                if (!await CodeExistsInDatabaseAsync(db, candidate, ct))
                {
                    return candidate;
                }
            }

            // Fallback to a longer collision-resistant code and verify uniqueness across both tables
            var fallbackLength = Math.Min(32, clampedLength + 4);
            for (var fallbackAttempt = 0; fallbackAttempt < maxAttempts; fallbackAttempt++)
            {
                var fallback = CreateRandomCode(fallbackLength);
                if (!await CodeExistsInDatabaseAsync(db, fallback, ct))
                {
                    return fallback;
                }
            }

            throw new InvalidOperationException("Unable to generate a unique discount code after repeated collision checks.");
        });
        scope.Complete();
        return code;
    }

    private static async Task<bool> CodeExistsInDatabaseAsync(
        MerchelloDbContext db,
        string candidate,
        CancellationToken ct) =>
        await db.Discounts.AsNoTracking().AnyAsync(d => d.Code == candidate, ct) ||
        await db.DiscountCouponCodes.AsNoTracking().AnyAsync(c => c.Code == candidate, ct);

    private static string CreateRandomCode(int length)
    {
        var code = new char[length];
        for (var i = 0; i < length; i++)
        {
            code[i] = CodeChars[RandomNumberGenerator.GetInt32(CodeChars.Length)];
        }
        return new string(code);
    }

    /// <inheritdoc />
    public async Task<bool> IsCodeAvailableAsync(string code, Guid? excludeDiscountId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var normalizedCode = code.Trim().ToUpperInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d => d.Code == normalizedCode);
            if (excludeDiscountId.HasValue)
            {
                query = query.Where(d => d.Id != excludeDiscountId.Value);
            }

            if (await query.AnyAsync(ct))
            {
                return true;
            }

            var poolQuery = db.DiscountCouponCodes
                .AsNoTracking()
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Where(c => c.Code == normalizedCode);
            if (excludeDiscountId.HasValue)
            {
                poolQuery = poolQuery.Where(c => c.DiscountId != excludeDiscountId.Value);
            }

            return await poolQuery.AnyAsync(ct);
        });
        scope.Complete();
        return !exists;
    }

    #endregion

    #region Usage Tracking

    /// <inheritdoc />
    public async Task<int> GetUsageCountAsync(Guid discountId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                .CountAsync(ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, int>> GetUsageCountsAsync(List<Guid> discountIds, CancellationToken ct = default)
    {
        var distinctIds = discountIds.Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var usageCounts = new Dictionary<Guid, int>();

            foreach (var chunk in distinctIds.Chunk(QueryChunkSize))
            {
                var chunkList = chunk.ToList();
                var chunkCounts = await db.DiscountUsages
                    .AsNoTracking()
                    .Where(u => chunkList.Contains(u.DiscountId) &&
                                !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                    .GroupBy(u => u.DiscountId)
                    .Select(g => new { DiscountId = g.Key, Count = g.Count() })
                    .ToListAsync(ct);

                foreach (var row in chunkCounts)
                {
                    usageCounts[row.DiscountId] = row.Count;
                }
            }

            // Ensure all requested IDs are in the result (with 0 if no usage)
            foreach (var id in distinctIds)
            {
                usageCounts.TryAdd(id, 0);
            }

            return usageCounts;
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<int> GetCustomerUsageCountAsync(Guid discountId, Guid customerId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            u.CustomerId == customerId &&
                            !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                .CountAsync(ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<int> GetCustomerUsageCountByEmailAsync(Guid discountId, string email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return 0;
        }

        var normalizedEmail = email.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await CountUsageByEmailInContextAsync(db, discountId, normalizedEmail, ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<int> GetUsageCountExcludingUnpaidBasketAsync(Guid discountId, Guid excludeBasketId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            !db.Invoices.Any(i =>
                                i.Id == u.InvoiceId &&
                                (i.IsDeleted ||
                                 i.IsCancelled ||
                                 (i.BasketId == excludeBasketId &&
                                  !db.Payments.Any(p => p.InvoiceId == i.Id && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)))))
                .CountAsync(ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<int> GetCustomerUsageCountExcludingUnpaidBasketAsync(Guid discountId, Guid customerId, Guid excludeBasketId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            u.CustomerId == customerId &&
                            !db.Invoices.Any(i =>
                                i.Id == u.InvoiceId &&
                                (i.IsDeleted ||
                                 i.IsCancelled ||
                                 (i.BasketId == excludeBasketId &&
                                  !db.Payments.Any(p => p.InvoiceId == i.Id && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)))))
                .CountAsync(ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<int> GetCustomerUsageCountByEmailExcludingUnpaidBasketAsync(Guid discountId, string email, Guid excludeBasketId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return 0;
        }

        var normalizedEmail = email.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await CountUsageByEmailInContextAsync(db, discountId, normalizedEmail, excludeBasketId, ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<bool> TryRecordUsageAsync(
        Guid discountId,
        Guid invoiceId,
        Guid? customerId,
        decimal amount,
        int? totalUsageLimit,
        int? perCustomerLimit,
        CancellationToken ct = default)
    {
        // Serialize limit-checked usage recording per discount within this node to reduce DB lock contention
        using var discountLock = await DiscountUsageLocks.AcquireLockAsync(discountId, ct);

        var hasLimits = totalUsageLimit.HasValue || perCustomerLimit.HasValue;
        var recordedUsageId = Guid.Empty;
        Guid? recordedCustomerId = null;
        string? recordedEmail = null;
        bool inserted;

        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                inserted = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    if (hasLimits)
                    {
                        var lockedRows = await AcquireDiscountRowLockAsync(db, discountId, ct);
                        if (lockedRows == 0)
                        {
                            logger.LogWarning(
                                "Cannot record usage for missing discount {DiscountId} on invoice {InvoiceId}.",
                                discountId,
                                invoiceId);
                            return false;
                        }
                    }

                    // Check if already recorded (unique constraint will also enforce this)
                    var existingUsage = await db.DiscountUsages
                        .AsNoTracking()
                        .AnyAsync(u => u.DiscountId == discountId && u.InvoiceId == invoiceId, ct);

                    if (existingUsage)
                    {
                        logger.LogWarning("Discount {DiscountId} already recorded for invoice {InvoiceId}", discountId, invoiceId);
                        return false;
                    }

                    // Check total usage limit (excluding deleted/cancelled invoices)
                    if (totalUsageLimit.HasValue)
                    {
                        var currentCount = await db.DiscountUsages
                            .AsNoTracking()
                            .CountAsync(u => u.DiscountId == discountId &&
                                             !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)), ct);

                        if (currentCount >= totalUsageLimit.Value)
                        {
                            logger.LogInformation("Discount {DiscountId} has reached total usage limit of {Limit}",
                                discountId, totalUsageLimit.Value);
                            return false;
                        }
                    }

                    // Check per-customer usage limit (enforced consistently across customer ID and billing email)
                    var effectiveCustomerId = customerId is { } cid && cid != Guid.Empty ? cid : (Guid?)null;
                    string? normalizedEmail = null;

                    if (perCustomerLimit.HasValue)
                    {
                        var invoiceInfo = await db.Invoices
                            .AsNoTracking()
                            .Where(i => i.Id == invoiceId)
                            .Select(i => new { i.CustomerId, i.BillingAddress })
                            .FirstOrDefaultAsync(ct);

                        if (!effectiveCustomerId.HasValue && invoiceInfo != null && invoiceInfo.CustomerId != Guid.Empty)
                        {
                            effectiveCustomerId = invoiceInfo.CustomerId;
                        }

                        var billingEmail = invoiceInfo?.BillingAddress?.Email?.Trim();
                        normalizedEmail = string.IsNullOrWhiteSpace(billingEmail) ? null : billingEmail.ToLowerInvariant();

                        if (effectiveCustomerId.HasValue)
                        {
                            var customerCount = await db.DiscountUsages
                                .AsNoTracking()
                                .CountAsync(u => u.DiscountId == discountId &&
                                                 u.CustomerId == effectiveCustomerId.Value &&
                                                 !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)), ct);

                            if (customerCount >= perCustomerLimit.Value)
                            {
                                logger.LogInformation("Customer {CustomerId} has reached usage limit of {Limit} for discount {DiscountId}",
                                    effectiveCustomerId.Value, perCustomerLimit.Value, discountId);
                                return false;
                            }

                            if (!string.IsNullOrWhiteSpace(normalizedEmail))
                            {
                                var emailCount = await CountUsageByEmailInContextAsync(
                                    db, discountId, normalizedEmail, excludeUnpaidBasketId: null, ct);
                                if (emailCount >= perCustomerLimit.Value)
                                {
                                    logger.LogInformation("Customer email has reached usage limit of {Limit} for discount {DiscountId}",
                                        perCustomerLimit.Value, discountId);
                                    return false;
                                }
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(normalizedEmail))
                        {
                            var emailCount = await CountUsageByEmailInContextAsync(
                                db, discountId, normalizedEmail, excludeUnpaidBasketId: null, ct);
                            if (emailCount >= perCustomerLimit.Value)
                            {
                                logger.LogInformation("Guest email has reached usage limit of {Limit} for discount {DiscountId}",
                                    perCustomerLimit.Value, discountId);
                                return false;
                            }
                        }
                        else
                        {
                            // Fail closed: cannot enforce per-customer usage limit without customer identity or email
                            logger.LogWarning(
                                "Cannot enforce per-customer usage limit for discount {DiscountId} on invoice {InvoiceId} without customer identity",
                                discountId, invoiceId);
                            return false;
                        }
                    }

                    // Record usage
                    var usage = new DiscountUsage
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        DiscountId = discountId,
                        InvoiceId = invoiceId,
                        CustomerId = effectiveCustomerId,
                        Amount = amount,
                        DateCreated = DateTime.UtcNow
                    };

                    db.DiscountUsages.Add(usage);
                    await db.SaveChangesAsync(ct);

                    recordedUsageId = usage.Id;
                    recordedCustomerId = effectiveCustomerId;
                    recordedEmail = normalizedEmail;
                    return true;
                });

                if (inserted)
                {
                    scope.Complete();
                }
            }
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Unique constraint violation - concurrent insert detected
            logger.LogWarning(ex, "Concurrent usage recording detected for discount {DiscountId} on invoice {InvoiceId}",
                discountId, invoiceId);
            return false;
        }

        if (!inserted)
        {
            return false;
        }

        if (hasLimits)
        {
            var withinLimits = await VerifyRecordedUsageWithinLimitsOrRollbackAsync(
                discountId,
                invoiceId,
                recordedUsageId,
                recordedCustomerId,
                recordedEmail,
                totalUsageLimit,
                perCustomerLimit,
                ct);

            if (!withinLimits)
            {
                return false;
            }
        }

        logger.LogInformation("Recorded usage of discount {DiscountId} for invoice {InvoiceId}", discountId, invoiceId);
        return true;
    }

    /// <inheritdoc />
    public async Task RemoveUsageAsync(Guid discountId, Guid invoiceId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            await RemoveUsageAndReleaseBulkCouponInDbContextAsync(db, discountId, invoiceId, logger, ct);
            return true;
        });
        scope.Complete();
    }

    /// <summary>
    /// Removes the <see cref="DiscountUsage"/> row for (<paramref name="discountId"/>, <paramref name="invoiceId"/>)
    /// and atomically decrements any linked <see cref="DiscountCouponCode.RedemptionCount"/> inside the caller's
    /// active <see cref="MerchelloDbContext"/> transaction.
    /// </summary>
    internal static async Task RemoveUsageAndReleaseBulkCouponInDbContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        Guid invoiceId,
        ILogger logger,
        CancellationToken ct)
    {
        var usages = await db.DiscountUsages
            .AsNoTracking()
            .Where(u => u.DiscountId == discountId && u.InvoiceId == invoiceId)
            .Select(u => new { u.Id, u.DiscountCouponCodeId })
            .ToListAsync(ct);

        var handledCodeIds = new HashSet<Guid>();
        foreach (var group in usages
                     .Where(u => u.DiscountCouponCodeId.HasValue)
                     .GroupBy(u => u.DiscountCouponCodeId!.Value))
        {
            var couponCodeId = group.Key;
            var decrement = group.Count();
            handledCodeIds.Add(couponCodeId);

            await db.DiscountCouponCodes
                .Where(c => c.Id == couponCodeId && c.RedemptionCount > 0)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(
                        c => c.RedemptionCount,
                        c => c.RedemptionCount > decrement ? c.RedemptionCount - decrement : 0)
                    .SetProperty(
                        c => c.RedeemedInvoiceId,
                        c => c.RedeemedInvoiceId == invoiceId ? (Guid?)null : c.RedeemedInvoiceId)
                    .SetProperty(
                        c => c.RedeemedByCustomerId,
                        c => c.RedemptionCount <= decrement ? (Guid?)null : c.RedeemedByCustomerId)
                    .SetProperty(
                        c => c.RedeemedAtUtc,
                        c => c.RedemptionCount <= decrement ? (DateTime?)null : c.RedeemedAtUtc),
                    ct);
        }

        // Fallback for legacy usages without DiscountCouponCodeId populated
        var legacyQuery = db.DiscountCouponCodes
            .Where(c => c.DiscountId == discountId &&
                        c.RedeemedInvoiceId == invoiceId &&
                        c.RedemptionCount > 0);
        if (handledCodeIds.Count > 0)
        {
            legacyQuery = legacyQuery.Where(c => !handledCodeIds.Contains(c.Id));
        }

        await legacyQuery.ExecuteUpdateAsync(setters => setters
            .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount > 1 ? c.RedemptionCount - 1 : 0)
            .SetProperty(c => c.RedeemedInvoiceId, (Guid?)null)
            .SetProperty(c => c.RedeemedByCustomerId, c => c.RedemptionCount <= 1 ? (Guid?)null : c.RedeemedByCustomerId)
            .SetProperty(c => c.RedeemedAtUtc, c => c.RedemptionCount <= 1 ? (DateTime?)null : c.RedeemedAtUtc),
            ct);

        if (usages.Count > 0)
        {
            await db.DiscountUsages
                .Where(u => u.DiscountId == discountId && u.InvoiceId == invoiceId)
                .ExecuteDeleteAsync(ct);

            logger.LogInformation("Removed usage of discount {DiscountId} from invoice {InvoiceId}", discountId, invoiceId);
        }
    }

    /// <summary>
    /// Releases all bulk coupon code redemptions linked to the specified cancelled/expired/superseded invoices
    /// by joining <c>DiscountUsages.DiscountCouponCodeId</c> (with legacy <c>RedeemedInvoiceId</c> fallback).
    /// </summary>
    internal static async Task ReleaseBulkCouponCodesForInvoicesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> invoiceIds,
        CancellationToken cancellationToken)
    {
        if (invoiceIds.Count == 0)
        {
            return;
        }

        var couponUsageCounts = await db.DiscountUsages
            .AsNoTracking()
            .Where(u => invoiceIds.Contains(u.InvoiceId) && u.DiscountCouponCodeId.HasValue)
            .GroupBy(u => u.DiscountCouponCodeId!.Value)
            .Select(g => new { CouponCodeId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var handledCodeIds = new HashSet<Guid>();
        foreach (var item in couponUsageCounts)
        {
            handledCodeIds.Add(item.CouponCodeId);
            var decrement = item.Count;
            await db.DiscountCouponCodes
                .Where(c => c.Id == item.CouponCodeId && c.RedemptionCount > 0)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(
                        c => c.RedemptionCount,
                        c => c.RedemptionCount > decrement ? c.RedemptionCount - decrement : 0)
                    .SetProperty(
                        c => c.RedeemedInvoiceId,
                        c => c.RedeemedInvoiceId.HasValue && invoiceIds.Contains(c.RedeemedInvoiceId.Value)
                            ? (Guid?)null
                            : c.RedeemedInvoiceId)
                    .SetProperty(
                        c => c.RedeemedByCustomerId,
                        c => c.RedemptionCount <= decrement ? (Guid?)null : c.RedeemedByCustomerId)
                    .SetProperty(
                        c => c.RedeemedAtUtc,
                        c => c.RedemptionCount <= decrement ? (DateTime?)null : c.RedeemedAtUtc),
                    cancellationToken);
        }

        // Legacy fallback for pre-migration usages without DiscountCouponCodeId populated
        var legacyQuery = db.DiscountCouponCodes
            .Where(c => c.RedeemedInvoiceId.HasValue &&
                        invoiceIds.Contains(c.RedeemedInvoiceId.Value) &&
                        c.RedemptionCount > 0);
        if (handledCodeIds.Count > 0)
        {
            legacyQuery = legacyQuery.Where(c => !handledCodeIds.Contains(c.Id));
        }

        await legacyQuery.ExecuteUpdateAsync(setters => setters
            .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount > 1 ? c.RedemptionCount - 1 : 0)
            .SetProperty(c => c.RedeemedInvoiceId, (Guid?)null)
            .SetProperty(c => c.RedeemedByCustomerId, c => c.RedemptionCount <= 1 ? (Guid?)null : c.RedeemedByCustomerId)
            .SetProperty(c => c.RedeemedAtUtc, c => c.RedemptionCount <= 1 ? (DateTime?)null : c.RedeemedAtUtc),
            cancellationToken);
    }

    #endregion

    #region Reporting

    /// <inheritdoc />
    public async Task<Dtos.DiscountPerformanceDto?> GetPerformanceAsync(
        GetDiscountPerformanceParameters parameters,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var discount = await db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .FirstOrDefaultAsync(d => d.Id == parameters.DiscountId, ct);

            if (discount == null)
            {
                return null;
            }

            // Default date range: last 30 days
            var effectiveEndDate = parameters.EndDate ?? DateTime.UtcNow;
            var effectiveStartDate = parameters.StartDate ?? effectiveEndDate.AddDays(-30);

            // Aggregate directly in SQL over indexed DiscountUsages joined to store-scoped active invoices.
            // Uses double sums and OrderBy/FirstOrDefault for SQLite compatibility (avoids ef_sum/ef_min/ef_max).
            var scopedInvoices = db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId);

            var usageQuery =
                from u in db.DiscountUsages.AsNoTracking()
                join i in scopedInvoices on u.InvoiceId equals i.Id
                where u.DiscountId == parameters.DiscountId && !i.IsDeleted && !i.IsCancelled
                select new
                {
                    u.InvoiceId,
                    CustomerId = u.CustomerId ?? i.CustomerId,
                    DiscountAmount = (double)(u.Amount < 0m ? -u.Amount : u.Amount),
                    InvoiceTotal = (double)(i.TotalInStoreCurrency ?? i.Total),
                    DateUsed = i.DateCreated
                };

            var totalUsageCount = await usageQuery.CountAsync(ct);
            var uniqueCustomers = totalUsageCount > 0
                ? await usageQuery
                    .Where(u => u.CustomerId != Guid.Empty)
                    .Select(u => u.CustomerId)
                    .Distinct()
                    .CountAsync(ct)
                : 0;
            var totalDiscountAmount = totalUsageCount > 0
                ? Math.Round((decimal)(await usageQuery.SumAsync(u => (double?)u.DiscountAmount, ct) ?? 0d), 4, MidpointRounding.AwayFromZero)
                : 0m;

            var averageDiscountPerUse = totalUsageCount > 0
                ? totalDiscountAmount / totalUsageCount
                : 0m;

            int? remainingUses = null;
            if (discount.TotalUsageLimit.HasValue)
            {
                remainingUses = Math.Max(0, discount.TotalUsageLimit.Value - totalUsageCount);
            }

            var totalOrderRevenue = totalUsageCount > 0
                ? Math.Round((decimal)(await usageQuery.SumAsync(u => (double?)u.InvoiceTotal, ct) ?? 0d), 4, MidpointRounding.AwayFromZero)
                : 0m;
            var averageOrderValue = totalUsageCount > 0
                ? totalOrderRevenue / totalUsageCount
                : 0m;

            DateTime? firstUsed = totalUsageCount > 0
                ? await usageQuery
                    .OrderBy(u => u.DateUsed)
                    .Select(u => (DateTime?)u.DateUsed)
                    .FirstOrDefaultAsync(ct)
                : null;

            DateTime? lastUsed = totalUsageCount > 0
                ? await usageQuery
                    .OrderByDescending(u => u.DateUsed)
                    .Select(u => (DateTime?)u.DateUsed)
                    .FirstOrDefaultAsync(ct)
                : null;

            var usageByDateRows = totalUsageCount > 0
                ? await usageQuery
                    .Where(u => u.DateUsed >= effectiveStartDate && u.DateUsed <= effectiveEndDate)
                    .GroupBy(u => new { u.DateUsed.Year, u.DateUsed.Month, u.DateUsed.Day })
                    .Select(g => new
                    {
                        g.Key.Year,
                        g.Key.Month,
                        g.Key.Day,
                        UsageCount = g.Count(),
                        DiscountAmount = g.Sum(x => x.DiscountAmount)
                    })
                    .ToListAsync(ct)
                : [];

            var usageByDate = usageByDateRows
                .Select(r => new Dtos.UsageByDateDto
                {
                    Date = new DateTime(r.Year, r.Month, r.Day, 0, 0, 0, DateTimeKind.Utc),
                    UsageCount = r.UsageCount,
                    DiscountAmount = Math.Round((decimal)r.DiscountAmount, 4, MidpointRounding.AwayFromZero)
                })
                .OrderBy(d => d.Date)
                .ToList();

            return new Dtos.DiscountPerformanceDto
            {
                DiscountId = parameters.DiscountId,
                Name = discount.Name,
                Code = discount.Code,
                TotalUsageCount = totalUsageCount,
                UniqueCustomersCount = uniqueCustomers,
                RemainingUses = remainingUses,
                TotalDiscountAmount = totalDiscountAmount,
                AverageDiscountPerUse = averageDiscountPerUse,
                TotalOrderRevenue = totalOrderRevenue,
                AverageOrderValue = averageOrderValue,
                FirstUsed = firstUsed,
                LastUsed = lastUsed,
                UsageByDate = usageByDate
            };
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<Dtos.DiscountUsageSummaryDto>> GetUsageSummaryAsync(
        DiscountReportParameters parameters,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var discountQuery = db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId);

            if (parameters.Status.HasValue)
            {
                discountQuery = discountQuery.Where(d => d.Status == parameters.Status.Value);
            }

            if (parameters.Category.HasValue)
            {
                discountQuery = discountQuery.Where(d => d.Category == parameters.Category.Value);
            }

            if (parameters.Method.HasValue)
            {
                discountQuery = discountQuery.Where(d => d.Method == parameters.Method.Value);
            }

            var discounts = await discountQuery
                .Select(d => new { d.Id, d.Name, d.Code, d.Status, d.Category })
                .ToListAsync(ct);

            var discountIdSet = discounts.Select(d => d.Id).ToHashSet();
            if (discountIdSet.Count == 0)
            {
                return [];
            }

            // Aggregate directly in SQL over indexed DiscountUsages joined to store-scoped active invoices.
            var scopedInvoices = db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId);

            var usageStatsByDiscount = new Dictionary<Guid, (int UsageCount, int UniqueCustomers, decimal TotalDiscountAmount, DateTime? FirstUsed, DateTime? LastUsed)>();
            var discountIdList = discountIdSet.ToList();
            foreach (var chunk in discountIdList.Chunk(QueryChunkSize))
            {
                var chunkList = chunk.ToList();
                var usageQuery =
                    from u in db.DiscountUsages.AsNoTracking()
                    join i in scopedInvoices on u.InvoiceId equals i.Id
                    where chunkList.Contains(u.DiscountId) && !i.IsDeleted && !i.IsCancelled
                    select new
                    {
                        u.DiscountId,
                        CustomerId = u.CustomerId ?? i.CustomerId,
                        DiscountAmount = (double)(u.Amount < 0m ? -u.Amount : u.Amount),
                        DateUsed = i.DateCreated
                    };

                if (parameters.StartDate.HasValue)
                {
                    usageQuery = usageQuery.Where(x => x.DateUsed >= parameters.StartDate.Value);
                }

                if (parameters.EndDate.HasValue)
                {
                    usageQuery = usageQuery.Where(x => x.DateUsed <= parameters.EndDate.Value);
                }

                var aggregateRows = await usageQuery
                    .GroupBy(x => x.DiscountId)
                    .Select(g => new
                    {
                        DiscountId = g.Key,
                        UsageCount = g.Count(),
                        TotalDiscountAmount = g.Sum(x => x.DiscountAmount),
                        FirstUsed = usageQuery
                            .Where(x => x.DiscountId == g.Key)
                            .OrderBy(x => x.DateUsed)
                            .Select(x => (DateTime?)x.DateUsed)
                            .FirstOrDefault(),
                        LastUsed = usageQuery
                            .Where(x => x.DiscountId == g.Key)
                            .OrderByDescending(x => x.DateUsed)
                            .Select(x => (DateTime?)x.DateUsed)
                            .FirstOrDefault()
                    })
                    .ToListAsync(ct);

                var uniqueCustomerCounts = await usageQuery
                    .Where(x => x.CustomerId != Guid.Empty)
                    .Select(x => new { x.DiscountId, x.CustomerId })
                    .Distinct()
                    .GroupBy(x => x.DiscountId)
                    .Select(g => new { DiscountId = g.Key, UniqueCustomers = g.Count() })
                    .ToDictionaryAsync(x => x.DiscountId, x => x.UniqueCustomers, ct);

                foreach (var row in aggregateRows)
                {
                    usageStatsByDiscount[row.DiscountId] = (
                        row.UsageCount,
                        uniqueCustomerCounts.GetValueOrDefault(row.DiscountId),
                        Math.Round((decimal)row.TotalDiscountAmount, 4, MidpointRounding.AwayFromZero),
                        row.FirstUsed,
                        row.LastUsed);
                }
            }

            var summaries = discounts.Select(d =>
            {
                var hasUsage = usageStatsByDiscount.TryGetValue(d.Id, out var stats) && stats.UsageCount > 0;
                var usageCount = hasUsage ? stats.UsageCount : 0;
                var totalAmount = hasUsage ? stats.TotalDiscountAmount : 0m;
                var uniqueCustomers = hasUsage ? stats.UniqueCustomers : 0;

                return new Dtos.DiscountUsageSummaryDto
                {
                    DiscountId = d.Id,
                    Name = d.Name,
                    Code = d.Code,
                    Status = d.Status,
                    Category = d.Category,
                    TotalUsageCount = usageCount,
                    UniqueCustomersCount = uniqueCustomers,
                    TotalDiscountAmount = totalAmount,
                    AverageDiscountPerUse = usageCount > 0 ? totalAmount / usageCount : 0m,
                    FirstUsed = hasUsage ? stats.FirstUsed : null,
                    LastUsed = hasUsage ? stats.LastUsed : null
                };
            }).ToList();

            summaries = parameters.OrderBy switch
            {
                DiscountReportOrderBy.TotalUsage => parameters.Descending
                    ? summaries.OrderByDescending(s => s.TotalUsageCount).ToList()
                    : summaries.OrderBy(s => s.TotalUsageCount).ToList(),
                DiscountReportOrderBy.TotalDiscountAmount => parameters.Descending
                    ? summaries.OrderByDescending(s => s.TotalDiscountAmount).ToList()
                    : summaries.OrderBy(s => s.TotalDiscountAmount).ToList(),
                DiscountReportOrderBy.UniqueCustomers => parameters.Descending
                    ? summaries.OrderByDescending(s => s.UniqueCustomersCount).ToList()
                    : summaries.OrderBy(s => s.UniqueCustomersCount).ToList(),
                DiscountReportOrderBy.Name => parameters.Descending
                    ? summaries.OrderByDescending(s => s.Name).ToList()
                    : summaries.OrderBy(s => s.Name).ToList(),
                _ => parameters.Descending
                    ? summaries.OrderByDescending(s => s.TotalUsageCount).ToList()
                    : summaries.OrderBy(s => s.TotalUsageCount).ToList()
            };

            if (parameters.Top.HasValue)
            {
                summaries = summaries.Take(parameters.Top.Value).ToList();
            }

            return summaries;
        });

        scope.Complete();
        return result;
    }

    private static bool IsChangedSinceLoaded(Discount discount, UpdateDiscountParameters parameters) =>
        parameters.LoadedDateUpdated is { } loaded &&
        discount.DateUpdated.Ticks != (loaded.Kind == DateTimeKind.Local ? loaded.ToUniversalTime() : loaded).Ticks;

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("2601", StringComparison.Ordinal) ||
               message.Contains("2627", StringComparison.Ordinal);
    }

    private static Task<int> AcquireDiscountRowLockAsync(
        MerchelloDbContext db,
        Guid discountId,
        CancellationToken ct)
    {
        // Touching the parent Discount row inside the active EF Core scope transaction acquires an
        // exclusive row lock on SQL Server (and upgrades the write lock on SQLite) across all web nodes
        // for the lifetime of the transaction, serializing concurrent limit checks + usage inserts
        // without requiring a new database column or migration. The value stays the same: an order that uses the
        // discount is no edit, and must not stop somebody who is editing it.
        return db.Discounts
            .Where(d => d.Id == discountId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(d => d.DateUpdated, d => d.DateUpdated),
                ct);
    }

    private async Task<bool> VerifyRecordedUsageWithinLimitsOrRollbackAsync(
        Guid discountId,
        Guid invoiceId,
        Guid usageId,
        Guid? effectiveCustomerId,
        string? normalizedEmail,
        int? totalUsageLimit,
        int? perCustomerLimit,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var withinLimits = await scope.ExecuteWriteWithContextAsync(async db =>
            await VerifyUsageWithinLimitsOrRollbackInContextAsync(
                db,
                discountId,
                invoiceId,
                usageId,
                effectiveCustomerId,
                normalizedEmail,
                totalUsageLimit,
                perCustomerLimit,
                logger,
                ct));
        scope.Complete();
        return withinLimits;
    }

    internal static async Task<bool> VerifyUsageWithinLimitsOrRollbackInContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        Guid invoiceId,
        Guid usageId,
        Guid? effectiveCustomerId,
        string? normalizedEmail,
        int? totalUsageLimit,
        int? perCustomerLimit,
        ILogger logger,
        CancellationToken ct)
    {
        var withinLimits = true;

        if (totalUsageLimit.HasValue)
        {
            var limit = Math.Max(0, totalUsageLimit.Value);
            var winningUsageIds = await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                .OrderBy(u => u.DateCreated)
                .ThenBy(u => u.Id)
                .Take(limit)
                .Select(u => u.Id)
                .ToListAsync(ct);

            if (!winningUsageIds.Contains(usageId))
            {
                withinLimits = false;
            }
        }

        if (withinLimits && perCustomerLimit.HasValue && effectiveCustomerId.HasValue)
        {
            var limit = Math.Max(0, perCustomerLimit.Value);
            var winningCustomerUsageIds = await db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            u.CustomerId == effectiveCustomerId.Value &&
                            !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)))
                .OrderBy(u => u.DateCreated)
                .ThenBy(u => u.Id)
                .Take(limit)
                .Select(u => u.Id)
                .ToListAsync(ct);

            if (!winningCustomerUsageIds.Contains(usageId))
            {
                withinLimits = false;
            }
        }

        if (withinLimits && perCustomerLimit.HasValue && !string.IsNullOrWhiteSpace(normalizedEmail))
        {
            var withinEmailLimit = await IsUsageWithinEmailLimitInContextAsync(
                db,
                discountId,
                usageId,
                normalizedEmail,
                Math.Max(0, perCustomerLimit.Value),
                ct);

            if (!withinEmailLimit)
            {
                withinLimits = false;
            }
        }

        if (!withinLimits)
        {
            await db.DiscountUsages
                .Where(u => u.Id == usageId)
                .ExecuteDeleteAsync(CancellationToken.None);

            logger.LogInformation(
                "Rolled back excess discount usage {UsageId} for discount {DiscountId} on invoice {InvoiceId} after concurrent limit check.",
                usageId,
                discountId,
                invoiceId);
            return false;
        }

        return true;
    }

    internal static async Task<bool> TryStageUsageInDbContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        Guid invoiceId,
        Guid? customerId,
        string? billingEmail,
        decimal amount,
        int? totalUsageLimit,
        int? perCustomerLimit,
        IReadOnlyCollection<Guid>? excludedInvoiceIds,
        ILogger logger,
        CancellationToken ct,
        Guid? discountCouponCodeId = null,
        bool firstOrderOnly = false,
        Guid? storeId = null,
        Guid? basketId = null,
        bool isDefaultStore = true,
        string? shippingEmail = null)
    {
        var excludedIds = excludedInvoiceIds is { Count: > 0 } ? excludedInvoiceIds : null;

        if (totalUsageLimit.HasValue || perCustomerLimit.HasValue || firstOrderOnly)
        {
            var lockedRows = await AcquireDiscountRowLockAsync(db, discountId, ct);
            if (lockedRows == 0)
            {
                logger.LogWarning(
                    "Cannot stage usage for missing discount {DiscountId} on invoice {InvoiceId}.",
                    discountId,
                    invoiceId);
                return false;
            }
        }

        // Check if already recorded (unique constraint will also enforce this)
        var existingUsage = await db.DiscountUsages
            .AsNoTracking()
            .AnyAsync(u => u.DiscountId == discountId && u.InvoiceId == invoiceId, ct);

        if (existingUsage)
        {
            logger.LogWarning("Discount {DiscountId} already recorded for invoice {InvoiceId}", discountId, invoiceId);
            return false;
        }

        // Check total usage limit (excluding deleted/cancelled/superseded invoices)
        if (totalUsageLimit.HasValue)
        {
            var countQuery = db.DiscountUsages
                .AsNoTracking()
                .Where(u => u.DiscountId == discountId &&
                            !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)));

            if (excludedIds != null)
            {
                countQuery = countQuery.Where(u => !excludedIds.Contains(u.InvoiceId));
            }

            var currentCount = await countQuery.CountAsync(ct);
            if (currentCount >= totalUsageLimit.Value)
            {
                logger.LogInformation("Discount {DiscountId} has reached total usage limit of {Limit}",
                    discountId, totalUsageLimit.Value);
                return false;
            }
        }

        // Check per-customer usage limit (enforced consistently across customer ID, billing email, and shipping email).
        // When FirstOrderOnly is enabled, cap active concurrent usages to at most 1 even if PerCustomerUsageLimit is null,
        // preventing concurrent multi-basket unpaid checkouts from staging the same FirstOrderOnly discount multiple times.
        var effectiveCustomerId = customerId is { } cid && cid != Guid.Empty ? cid : (Guid?)null;
        var trimmedEmail = string.IsNullOrWhiteSpace(billingEmail) ? null : billingEmail.Trim();
        var trimmedShippingEmail = string.IsNullOrWhiteSpace(shippingEmail) ? null : shippingEmail.Trim();
        var effectivePerCustomerLimit = firstOrderOnly
            ? Math.Min(perCustomerLimit ?? 1, 1)
            : perCustomerLimit;

        if (effectivePerCustomerLimit.HasValue)
        {
            if (effectiveCustomerId.HasValue)
            {
                var customerQuery = db.DiscountUsages
                    .AsNoTracking()
                    .Where(u => u.DiscountId == discountId &&
                                u.CustomerId == effectiveCustomerId.Value &&
                                !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)));

                if (excludedIds != null)
                {
                    customerQuery = customerQuery.Where(u => !excludedIds.Contains(u.InvoiceId));
                }

                var customerCount = await customerQuery.CountAsync(ct);
                if (customerCount >= effectivePerCustomerLimit.Value)
                {
                    logger.LogInformation("Customer {CustomerId} has reached usage limit of {Limit} for discount {DiscountId}",
                        effectiveCustomerId.Value, effectivePerCustomerLimit.Value, discountId);
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(trimmedEmail))
                {
                    var emailCount = await CountUsageByEmailInContextAsync(
                        db, discountId, trimmedEmail.ToLowerInvariant(), excludeUnpaidBasketId: null, excludedIds, ct);
                    if (emailCount >= effectivePerCustomerLimit.Value)
                    {
                        logger.LogInformation("Customer email has reached usage limit of {Limit} for discount {DiscountId}",
                            effectivePerCustomerLimit.Value, discountId);
                        return false;
                    }
                }

                if (!string.IsNullOrWhiteSpace(trimmedShippingEmail) &&
                    !string.Equals(trimmedShippingEmail, trimmedEmail, StringComparison.OrdinalIgnoreCase))
                {
                    var shippingEmailCount = await CountUsageByEmailInContextAsync(
                        db, discountId, trimmedShippingEmail.ToLowerInvariant(), excludeUnpaidBasketId: null, excludedIds, ct);
                    if (shippingEmailCount >= effectivePerCustomerLimit.Value)
                    {
                        logger.LogInformation("Customer shipping email has reached usage limit of {Limit} for discount {DiscountId}",
                            effectivePerCustomerLimit.Value, discountId);
                        return false;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(trimmedEmail) || !string.IsNullOrWhiteSpace(trimmedShippingEmail))
            {
                if (!string.IsNullOrWhiteSpace(trimmedEmail))
                {
                    var emailCount = await CountUsageByEmailInContextAsync(
                        db, discountId, trimmedEmail.ToLowerInvariant(), excludeUnpaidBasketId: null, excludedIds, ct);
                    if (emailCount >= effectivePerCustomerLimit.Value)
                    {
                        logger.LogInformation("Guest email has reached usage limit of {Limit} for discount {DiscountId}",
                            effectivePerCustomerLimit.Value, discountId);
                        return false;
                    }
                }

                if (!string.IsNullOrWhiteSpace(trimmedShippingEmail) &&
                    !string.Equals(trimmedShippingEmail, trimmedEmail, StringComparison.OrdinalIgnoreCase))
                {
                    var shippingEmailCount = await CountUsageByEmailInContextAsync(
                        db, discountId, trimmedShippingEmail.ToLowerInvariant(), excludeUnpaidBasketId: null, excludedIds, ct);
                    if (shippingEmailCount >= effectivePerCustomerLimit.Value)
                    {
                        logger.LogInformation("Guest shipping email has reached usage limit of {Limit} for discount {DiscountId}",
                            effectivePerCustomerLimit.Value, discountId);
                        return false;
                    }
                }
            }
            else
            {
                // Fail closed: cannot enforce per-customer usage limit without customer identity or email
                logger.LogWarning(
                    "Cannot enforce per-customer usage limit for discount {DiscountId} on invoice {InvoiceId} without customer identity",
                    discountId, invoiceId);
                return false;
            }
        }

        if (firstOrderOnly)
        {
            if (!effectiveCustomerId.HasValue &&
                string.IsNullOrWhiteSpace(trimmedEmail) &&
                string.IsNullOrWhiteSpace(trimmedShippingEmail))
            {
                logger.LogWarning(
                    "Cannot enforce FirstOrderOnly for discount {DiscountId} on invoice {InvoiceId} without customer identity.",
                    discountId, invoiceId);
                return false;
            }

            var hasPriorOrder = await HasPriorOrdersInDbContextAsync(
                db,
                effectiveCustomerId,
                trimmedEmail,
                storeId,
                excludeBasketId: basketId,
                excludeInvoiceId: invoiceId,
                excludedInvoiceIds: excludedIds,
                ct,
                isDefaultStore: isDefaultStore,
                shippingEmail: trimmedShippingEmail);
            if (hasPriorOrder)
            {
                logger.LogInformation(
                    "Blocked FirstOrderOnly discount {DiscountId} on invoice {InvoiceId}: customer/email already has a prior order.",
                    discountId, invoiceId);
                return false;
            }
        }

        // Stage usage row (saved atomically with caller's SaveChangesAsync)
        var usage = new DiscountUsage
        {
            Id = GuidExtensions.NewSequentialGuid,
            DiscountId = discountId,
            InvoiceId = invoiceId,
            CustomerId = effectiveCustomerId,
            DiscountCouponCodeId = discountCouponCodeId,
            Amount = amount,
            DateCreated = DateTime.UtcNow
        };

        db.DiscountUsages.Add(usage);
        return true;
    }

    private static async Task<bool> IsUsageWithinEmailLimitInContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        Guid usageId,
        string normalizedEmail,
        int perCustomerLimit,
        CancellationToken ct)
    {
        var matchingCustomerIds = await db.Customers
            .AsNoTracking()
            .Where(c => c.Email.ToLower() == normalizedEmail)
            .Select(c => c.Id)
            .ToListAsync(ct);

        var customerIdSet = matchingCustomerIds.ToHashSet();

        var usages = await (
            from u in db.DiscountUsages.AsNoTracking()
            join i in db.Invoices.AsNoTracking() on u.InvoiceId equals i.Id
            where u.DiscountId == discountId && !i.IsDeleted && !i.IsCancelled
            orderby u.DateCreated, u.Id
            select new
            {
                u.Id,
                u.CustomerId,
                InvoiceCustomerId = i.CustomerId,
                i.BillingAddress
            }).ToListAsync(ct);

        var winningEmailUsageIds = usages
            .Where(x =>
                (x.CustomerId.HasValue && customerIdSet.Contains(x.CustomerId.Value)) ||
                (x.InvoiceCustomerId != Guid.Empty && customerIdSet.Contains(x.InvoiceCustomerId)) ||
                string.Equals(x.BillingAddress?.Email?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase))
            .Take(perCustomerLimit)
            .Select(x => x.Id)
            .ToHashSet();

        return winningEmailUsageIds.Contains(usageId);
    }

    private static Task<int> CountUsageByEmailInContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        string normalizedEmail,
        CancellationToken ct) =>
        CountUsageByEmailInContextAsync(db, discountId, normalizedEmail, excludeUnpaidBasketId: null, excludedInvoiceIds: null, ct);

    private static Task<int> CountUsageByEmailInContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        string normalizedEmail,
        Guid? excludeUnpaidBasketId,
        CancellationToken ct) =>
        CountUsageByEmailInContextAsync(db, discountId, normalizedEmail, excludeUnpaidBasketId, excludedInvoiceIds: null, ct);

    private static async Task<int> CountUsageByEmailInContextAsync(
        MerchelloDbContext db,
        Guid discountId,
        string normalizedEmail,
        Guid? excludeUnpaidBasketId,
        IReadOnlyCollection<Guid>? excludedInvoiceIds,
        CancellationToken ct)
    {
        var matchingCustomerIds = await db.Customers
            .AsNoTracking()
            .Where(c => c.Email.ToLower() == normalizedEmail)
            .Select(c => c.Id)
            .ToListAsync(ct);

        var customerIdSet = matchingCustomerIds.ToHashSet();

        var query =
            from u in db.DiscountUsages.AsNoTracking()
            join i in db.Invoices.AsNoTracking() on u.InvoiceId equals i.Id
            where u.DiscountId == discountId && !i.IsDeleted && !i.IsCancelled
            select new
            {
                u.CustomerId,
                InvoiceId = i.Id,
                InvoiceCustomerId = i.CustomerId,
                i.BasketId,
                i.PurchaseOrder,
                i.BillingAddress,
                i.ShippingAddress
            };

        if (excludedInvoiceIds is { Count: > 0 })
        {
            query = query.Where(x => !excludedInvoiceIds.Contains(x.InvoiceId));
        }

        if (excludeUnpaidBasketId.HasValue)
        {
            var basketId = excludeUnpaidBasketId.Value;
            query = query.Where(x =>
                !(x.BasketId == basketId &&
                  string.IsNullOrWhiteSpace(x.PurchaseOrder) &&
                  !db.Payments.Any(p => p.InvoiceId == x.InvoiceId && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)));
        }

        var usages = await query.ToListAsync(ct);

        return usages.Count(x =>
            (x.CustomerId.HasValue && customerIdSet.Contains(x.CustomerId.Value)) ||
            (x.InvoiceCustomerId != Guid.Empty && customerIdSet.Contains(x.InvoiceCustomerId)) ||
            string.Equals(x.BillingAddress?.Email?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.ShippingAddress?.Email?.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ValidateBuyXGetYConfig(CreateBuyXGetYParameters config)
    {
        if (config.BuyTriggerValue <= 0)
        {
            return "Buy trigger value must be greater than zero.";
        }

        if (config.GetQuantity <= 0)
        {
            return "Get quantity must be greater than zero.";
        }

        if (config.GetValueType == Accounting.Models.DiscountValueType.Percentage &&
            (config.GetValue <= 0 || config.GetValue > 100))
        {
            return "Buy X Get Y percentage discount must be between 0 and 100.";
        }

        if (config.GetValueType == Accounting.Models.DiscountValueType.FixedAmount && config.GetValue <= 0)
        {
            return "Buy X Get Y fixed discount amount must be greater than zero.";
        }

        return null;
    }

    #endregion

    private async Task<T> ExecuteWithSqliteLockRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return await operation();
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex) && attempt < SqliteLockRetryAttempts)
            {
                var delay = GetSqliteLockRetryDelay(attempt);
                logger.LogWarning(
                    ex,
                    "SQLite lock contention during discount status updates (attempt {Attempt}/{MaxAttempts}). Retrying in {DelayMs}ms.",
                    attempt,
                    SqliteLockRetryAttempts,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static bool IsTransientSqliteLockException(Exception exception)
    {
        if (exception is DbUpdateException dbUpdateException &&
            dbUpdateException.InnerException is SqliteException dbUpdateSqliteException)
        {
            return dbUpdateSqliteException.SqliteErrorCode is 5 or 6 ||
                   dbUpdateSqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   dbUpdateSqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode is 5 or 6 ||
                   sqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   sqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        return exception.InnerException is not null && IsTransientSqliteLockException(exception.InnerException);
    }

    private static TimeSpan GetSqliteLockRetryDelay(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(1200, 200 * attempt));

    #region Private Validation Helpers

    /// <summary>
    /// Validates that all referenced IDs in eligibility rules actually exist.
    /// Deduplicates input IDs before querying.
    /// </summary>
    private async Task<string?> ValidateEligibilityRulesAsync(
        List<CreateDiscountEligibilityRuleParameters> rules,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            foreach (var rule in rules)
            {
                if (rule.EligibilityIds == null || rule.EligibilityIds.Count == 0)
                    continue;

                var distinctIds = rule.EligibilityIds.Distinct().ToList();

                switch (rule.EligibilityType)
                {
                    case DiscountEligibilityType.SpecificCustomers:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.Customers.AsNoTracking().Where(c => chunk.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Customer IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountEligibilityType.CustomerSegments:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.CustomerSegments.AsNoTracking().Where(s => chunk.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Segment IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }
                }
            }
            return (string?)null;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Validates that all referenced IDs in target rules actually exist.
    /// Deduplicates input IDs and accepts both ProductId and ProductRootId for SpecificProducts.
    /// </summary>
    private async Task<string?> ValidateTargetRulesAsync(
        List<CreateDiscountTargetRuleParameters> rules,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            foreach (var rule in rules)
            {
                if (rule.TargetIds == null || rule.TargetIds.Count == 0)
                    continue;

                var distinctIds = rule.TargetIds.Distinct().ToList();

                switch (rule.TargetType)
                {
                    case DiscountTargetType.SpecificProducts:
                    {
                        var existingProductIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.Products.AsNoTracking().Where(p => chunk.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct));
                        var existingRootIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.RootProducts.AsNoTracking().Where(pr => chunk.Contains(pr.Id)).Select(pr => pr.Id).ToListAsync(ct));

                        existingProductIds.UnionWith(existingRootIds);
                        var missingIds = distinctIds.Except(existingProductIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Product IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountTargetType.Collections:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.ProductCollections.AsNoTracking().Where(c => chunk.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Collection IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountTargetType.ProductFilters:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.ProductFilters.AsNoTracking().Where(f => chunk.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Product filter IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountTargetType.ProductTypes:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.ProductTypes.AsNoTracking().Where(pt => chunk.Contains(pt.Id)).Select(pt => pt.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Product type IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountTargetType.Suppliers:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.Suppliers.AsNoTracking().Where(s => chunk.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Supplier IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }

                    case DiscountTargetType.Warehouses:
                    {
                        var existingIds = await LoadExistingIdsAsync(
                            distinctIds,
                            chunk => db.Warehouses.AsNoTracking().Where(w => chunk.Contains(w.Id)).Select(w => w.Id).ToListAsync(ct));
                        var missingIds = distinctIds.Except(existingIds).ToList();
                        if (missingIds.Count > 0)
                        {
                            return $"Warehouse IDs not found: {string.Join(", ", missingIds)}";
                        }
                        break;
                    }
                }
            }
            return (string?)null;
        });
        scope.Complete();
        return result;
    }

    private static async Task<HashSet<Guid>> LoadExistingIdsAsync(
        List<Guid> distinctIds,
        Func<List<Guid>, Task<List<Guid>>> fetchChunkAsync)
    {
        var existing = new HashSet<Guid>();
        foreach (var chunk in distinctIds.Chunk(QueryChunkSize))
        {
            var found = await fetchChunkAsync(chunk.ToList());
            existing.UnionWith(found);
        }

        return existing;
    }

    #endregion

    #region Bulk Coupon Code Pools

    /// <inheritdoc />
    public async Task<CrudResult<List<DiscountCouponCode>>> GenerateBulkCouponCodesAsync(
        GenerateBulkCouponCodesParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<List<DiscountCouponCode>>();
        if (parameters.Count is < 1 or > 5000)
        {
            result.AddErrorMessage("Bulk coupon count must be between 1 and 5000.");
            return result;
        }

        var discount = await GetByIdAsync(parameters.DiscountId, ct);
        if (discount == null)
        {
            result.AddErrorMessage("Discount not found.");
            return result;
        }

        if (discount.Method != DiscountMethod.Code)
        {
            result.AddErrorMessage("Bulk coupon codes can only be generated for code-based discounts.");
            return result;
        }

        var prefix = string.IsNullOrWhiteSpace(parameters.Prefix)
            ? string.Empty
            : parameters.Prefix.Trim().ToUpperInvariant();
        var randomLength = Math.Clamp(parameters.CodeLength, 4, Math.Max(4, 50 - prefix.Length));
        var maxRedemptions = Math.Max(1, parameters.MaxRedemptions);

        var created = new List<DiscountCouponCode>(parameters.Count);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existingDiscountCodes = await db.Discounts
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d => d.Code != null)
                .Select(d => d.Code!)
                .ToListAsync(ct);
            var existingPoolCodes = await db.DiscountCouponCodes
                .AsNoTracking()
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Select(c => c.Code)
                .ToListAsync(ct);

            var taken = new HashSet<string>(existingDiscountCodes, StringComparer.OrdinalIgnoreCase);
            taken.UnionWith(existingPoolCodes);

            var maxAttempts = parameters.Count * 10;
            var attempts = 0;
            while (candidates.Count < parameters.Count && attempts < maxAttempts)
            {
                attempts++;
                var candidate = prefix + CreateRandomCode(randomLength);
                if (candidate.Length > 50 || taken.Contains(candidate))
                {
                    continue;
                }

                if (candidates.Add(candidate))
                {
                    taken.Add(candidate);
                }
            }

            foreach (var code in candidates)
            {
                var coupon = discountFactory.CreateBulkCouponCode(
                    parameters.DiscountId,
                    code,
                    parameters.BatchName,
                    maxRedemptions,
                    parameters.ExpiresAtUtc);
                coupon.StoreId = discount.StoreId ?? storeContext?.GetStampStoreId();
                created.Add(coupon);
            }

            var trackedDiscount = await db.Discounts
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .FirstOrDefaultAsync(d => d.Id == parameters.DiscountId, ct);
            if (trackedDiscount != null && !trackedDiscount.IsBulkCodePool)
            {
                trackedDiscount.IsBulkCodePool = true;
                trackedDiscount.DateUpdated = DateTime.UtcNow;
            }

            db.DiscountCouponCodes.AddRange(created);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        result.ResultObject = created;
        result.AddSuccessMessage($"Generated {created.Count} unique coupon code(s).");
        return result;
    }

    /// <inheritdoc />
    public async Task<PaginatedList<DiscountCouponCode>> GetBulkCouponCodesAsync(
        Guid discountId,
        int page = 1,
        int pageSize = 50,
        string? batchName = null,
        bool? redeemedOnly = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 500);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.DiscountCouponCodes
                .AsNoTracking()
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Where(c => c.DiscountId == discountId);

            if (!string.IsNullOrWhiteSpace(batchName))
            {
                var normalizedBatch = batchName.Trim();
                query = query.Where(c => c.BatchName == normalizedBatch);
            }

            if (redeemedOnly == true)
            {
                query = query.Where(c => c.RedemptionCount > 0);
            }
            else if (redeemedOnly == false)
            {
                var nowUtc = DateTime.UtcNow;
                query = query.Where(c =>
                    c.RedemptionCount < c.MaxRedemptions &&
                    !c.IsRevoked &&
                    (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc));
            }

            var totalCount = await query.CountAsync(ct);
            var items = await query
                .OrderByDescending(c => c.DateCreated)
                .ThenBy(c => c.Code)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToListAsync(ct);

            return new PaginatedList<DiscountCouponCode>(items, totalCount, safePage, safePageSize);
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> RevokeBulkCouponCodeAsync(
        Guid discountId,
        Guid couponCodeId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.DiscountCouponCodes
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Where(c => c.Id == couponCodeId && c.DiscountId == discountId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.IsRevoked, true), ct));
        scope.Complete();

        if (updated == 0)
        {
            result.AddErrorMessage("Coupon code not found.");
            return result;
        }

        result.ResultObject = true;
        result.AddSuccessMessage("Coupon code revoked.");
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> TryRedeemBulkCouponCodeAsync(
        string code,
        Guid? customerId,
        Guid invoiceId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var normalizedCode = code.Trim().ToUpperInvariant();
        var now = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var matched = await db.DiscountCouponCodes
                .AsNoTracking()
                .ApplyStoreScope(storeContext, c => c.StoreId)
                .Where(c =>
                    c.Code == normalizedCode &&
                    !c.IsRevoked &&
                    c.RedemptionCount < c.MaxRedemptions &&
                    (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= now))
                .Select(c => new { c.Id, c.DiscountId })
                .FirstOrDefaultAsync(ct);

            if (matched == null)
            {
                return 0;
            }

            var rows = await db.DiscountCouponCodes
                .Where(c =>
                    c.Id == matched.Id &&
                    !c.IsRevoked &&
                    c.RedemptionCount < c.MaxRedemptions &&
                    (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount + 1)
                    .SetProperty(c => c.RedeemedByCustomerId, customerId)
                    .SetProperty(c => c.RedeemedInvoiceId, invoiceId)
                    .SetProperty(c => c.RedeemedAtUtc, now), ct);

            if (rows > 0 && invoiceId != Guid.Empty)
            {
                await db.DiscountUsages
                    .Where(u => u.DiscountId == matched.DiscountId &&
                                u.InvoiceId == invoiceId &&
                                u.DiscountCouponCodeId == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(u => u.DiscountCouponCodeId, matched.Id), ct);
            }

            return rows;
        });
        scope.Complete();

        return updated > 0;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DiscountCouponCode> StreamBulkCouponCodesAsync(
        Guid discountId,
        string? batchName = null,
        bool? redeemedOnly = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        const int chunkSize = 1000;
        var normalizedBatch = string.IsNullOrWhiteSpace(batchName) ? null : batchName.Trim();
        var nowUtc = DateTime.UtcNow;
        string? lastCode = null;

        while (!ct.IsCancellationRequested)
        {
            List<DiscountCouponCode> batch;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batch = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.DiscountCouponCodes
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, c => c.StoreId)
                        .Where(c => c.DiscountId == discountId);

                    if (normalizedBatch != null)
                    {
                        query = query.Where(c => c.BatchName == normalizedBatch);
                    }

                    if (redeemedOnly == true)
                    {
                        query = query.Where(c => c.RedemptionCount > 0);
                    }
                    else if (redeemedOnly == false)
                    {
                        query = query.Where(c =>
                            c.RedemptionCount < c.MaxRedemptions &&
                            !c.IsRevoked &&
                            (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc));
                    }

                    if (lastCode != null)
                    {
                        query = query.Where(c => string.Compare(c.Code, lastCode) > 0);
                    }

                    return await query
                        .OrderBy(c => c.Code)
                        .Take(chunkSize)
                        .ToListAsync(ct);
                });
                scope.Complete();
            }

            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var coupon in batch)
            {
                yield return coupon;
            }

            lastCode = batch[^1].Code;
            if (batch.Count < chunkSize)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> HasPriorOrdersAsync(
        Guid? customerId,
        string? email,
        Guid? excludeBasketId = null,
        CancellationToken ct = default) =>
        HasPriorOrdersAsync(customerId, email, excludeBasketId, excludeInvoiceId: null, ct);

    /// <inheritdoc />
    public async Task<bool> HasPriorOrdersAsync(
        Guid? customerId,
        string? email,
        Guid? excludeBasketId,
        Guid? excludeInvoiceId,
        CancellationToken ct = default)
    {
        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        var effectiveCustomerId = customerId is { } cid && cid != Guid.Empty ? cid : (Guid?)null;
        if (!effectiveCustomerId.HasValue && normalizedEmail == null)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var hasPrior = await scope.ExecuteWithContextAsync(async db =>
        {
            var matchedCustomerIds = new HashSet<Guid>();
            if (effectiveCustomerId.HasValue)
            {
                matchedCustomerIds.Add(effectiveCustomerId.Value);
            }

            if (normalizedEmail != null)
            {
                var idsByEmail = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Email.ToLower() == normalizedEmail)
                    .Select(c => c.Id)
                    .ToListAsync(ct);
                foreach (var id in idsByEmail)
                {
                    matchedCustomerIds.Add(id);
                }
            }

            var invoiceQuery = db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i =>
                    !i.IsDeleted &&
                    !i.IsCancelled &&
                    !(i.Orders != null && i.Orders.Any() && i.Orders.All(o => o.Status == OrderStatus.Cancelled)));

            if (excludeInvoiceId.HasValue && excludeInvoiceId.Value != Guid.Empty)
            {
                var exclId = excludeInvoiceId.Value;
                invoiceQuery = invoiceQuery.Where(i => i.Id != exclId);
            }

            // Exclude any abandoned/unpaid, payment-free checkout invoice (not just the current basket)
            // so a shopper who previously abandoned checkout before paying is not falsely blocked from FirstOrderOnly.
            // Confirmed Purchase Orders (non-empty PurchaseOrder) always count as prior orders even before invoice settlement.
            invoiceQuery = invoiceQuery.Where(i =>
                !(i.BasketId != null &&
                  string.IsNullOrWhiteSpace(i.PurchaseOrder) &&
                  !db.Payments.Any(p => p.InvoiceId == i.Id && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)));

            if (matchedCustomerIds.Count > 0 && normalizedEmail != null)
            {
                return await invoiceQuery.AnyAsync(i =>
                    matchedCustomerIds.Contains(i.CustomerId) ||
                    (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower() == normalizedEmail) ||
                    (i.ShippingAddress.Email != null && i.ShippingAddress.Email.ToLower() == normalizedEmail), ct);
            }

            if (matchedCustomerIds.Count > 0)
            {
                return await invoiceQuery.AnyAsync(i => matchedCustomerIds.Contains(i.CustomerId), ct);
            }

            return await invoiceQuery.AnyAsync(i =>
                (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower() == normalizedEmail) ||
                (i.ShippingAddress.Email != null && i.ShippingAddress.Email.ToLower() == normalizedEmail), ct);
        });
        scope.Complete();
        return hasPrior;
    }

    internal static async Task<bool> HasPriorOrdersInDbContextAsync(
        MerchelloDbContext db,
        Guid? customerId,
        string? email,
        Guid? storeId,
        Guid? excludeBasketId,
        Guid? excludeInvoiceId,
        IReadOnlyCollection<Guid>? excludedInvoiceIds,
        CancellationToken ct = default,
        bool isDefaultStore = true,
        string? shippingEmail = null)
    {
        var normalizedEmail1 = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        var normalizedEmail2 = string.IsNullOrWhiteSpace(shippingEmail) ? null : shippingEmail.Trim().ToLowerInvariant();
        if (normalizedEmail1 == null && normalizedEmail2 != null)
        {
            normalizedEmail1 = normalizedEmail2;
            normalizedEmail2 = null;
        }
        else if (normalizedEmail1 != null &&
                 normalizedEmail2 != null &&
                 string.Equals(normalizedEmail1, normalizedEmail2, StringComparison.Ordinal))
        {
            normalizedEmail2 = null;
        }

        var effectiveCustomerId = customerId is { } cid && cid != Guid.Empty ? cid : (Guid?)null;
        if (!effectiveCustomerId.HasValue && normalizedEmail1 == null)
        {
            return false;
        }

        var matchedCustomerIds = new HashSet<Guid>();
        if (effectiveCustomerId.HasValue)
        {
            matchedCustomerIds.Add(effectiveCustomerId.Value);
        }

        if (normalizedEmail1 != null)
        {
            var idsByEmail = normalizedEmail2 != null
                ? await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Email.ToLower() == normalizedEmail1 || c.Email.ToLower() == normalizedEmail2)
                    .Select(c => c.Id)
                    .ToListAsync(ct)
                : await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Email.ToLower() == normalizedEmail1)
                    .Select(c => c.Id)
                    .ToListAsync(ct);
            foreach (var id in idsByEmail)
            {
                matchedCustomerIds.Add(id);
            }
        }

        var invoiceQuery = db.Invoices
            .AsNoTracking()
            .Where(i =>
                !i.IsDeleted &&
                !i.IsCancelled &&
                !(i.Orders != null && i.Orders.Any() && i.Orders.All(o => o.Status == OrderStatus.Cancelled)));

        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            var sid = storeId.Value;
            invoiceQuery = isDefaultStore
                ? invoiceQuery.Where(i => i.StoreId == sid || i.StoreId == null)
                : invoiceQuery.Where(i => i.StoreId == sid);
        }

        if (excludeInvoiceId.HasValue && excludeInvoiceId.Value != Guid.Empty)
        {
            var exclId = excludeInvoiceId.Value;
            invoiceQuery = invoiceQuery.Where(i => i.Id != exclId);
        }

        if (excludedInvoiceIds is { Count: > 0 })
        {
            invoiceQuery = invoiceQuery.Where(i => !excludedInvoiceIds.Contains(i.Id));
        }

        // Exclude any abandoned/unpaid, payment-free checkout invoice (not just the current basket),
        // while keeping confirmed Purchase Orders (non-empty PurchaseOrder) counted as prior orders.
        invoiceQuery = invoiceQuery.Where(i =>
            !(i.BasketId != null &&
              string.IsNullOrWhiteSpace(i.PurchaseOrder) &&
              !db.Payments.Any(p => p.InvoiceId == i.Id && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)));

        if (matchedCustomerIds.Count > 0 && normalizedEmail1 != null)
        {
            if (normalizedEmail2 != null)
            {
                return await invoiceQuery.AnyAsync(i =>
                    matchedCustomerIds.Contains(i.CustomerId) ||
                    (i.BillingAddress.Email != null && (i.BillingAddress.Email.ToLower() == normalizedEmail1 || i.BillingAddress.Email.ToLower() == normalizedEmail2)) ||
                    (i.ShippingAddress.Email != null && (i.ShippingAddress.Email.ToLower() == normalizedEmail1 || i.ShippingAddress.Email.ToLower() == normalizedEmail2)), ct);
            }

            return await invoiceQuery.AnyAsync(i =>
                matchedCustomerIds.Contains(i.CustomerId) ||
                (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower() == normalizedEmail1) ||
                (i.ShippingAddress.Email != null && i.ShippingAddress.Email.ToLower() == normalizedEmail1), ct);
        }

        if (matchedCustomerIds.Count > 0)
        {
            return await invoiceQuery.AnyAsync(i => matchedCustomerIds.Contains(i.CustomerId), ct);
        }

        if (normalizedEmail2 != null)
        {
            return await invoiceQuery.AnyAsync(i =>
                (i.BillingAddress.Email != null && (i.BillingAddress.Email.ToLower() == normalizedEmail1 || i.BillingAddress.Email.ToLower() == normalizedEmail2)) ||
                (i.ShippingAddress.Email != null && (i.ShippingAddress.Email.ToLower() == normalizedEmail1 || i.ShippingAddress.Email.ToLower() == normalizedEmail2)), ct);
        }

        return await invoiceQuery.AnyAsync(i =>
            (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower() == normalizedEmail1) ||
            (i.ShippingAddress.Email != null && i.ShippingAddress.Email.ToLower() == normalizedEmail1), ct);
    }

    #endregion
}
