using System.Globalization;
using System.Numerics;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// Engine for calculating and applying discounts to orders.
/// </summary>
public class DiscountEngine(
    IDiscountService discountService,
    ICustomerSegmentService customerSegmentService,
    IBuyXGetYCalculator buyXGetYCalculator,
    ICurrencyService currencyService,
    ILogger<DiscountEngine> logger,
    IDiscountRuleProviderRegistry? ruleProviderRegistry = null) : IDiscountEngine
{
    /// <inheritdoc />
    public async Task<List<ApplicableDiscount>> GetApplicableAutomaticDiscountsAsync(
        DiscountContext context,
        CancellationToken ct = default)
    {
        List<ApplicableDiscount> applicableDiscounts = [];

        // Get all active automatic discounts without artificial page-size truncation
        var discounts = await discountService.GetActiveAutomaticDiscountsAsync(ct);

        foreach (var discount in discounts)
        {
            // Check if discount is applicable
            var validationResult = await ValidateDiscountAsync(discount, context, ct);
            if (!validationResult.IsValid)
            {
                continue;
            }

            // Calculate the discount amount
            var calculationResult = await CalculateAsync(discount, context, ct);
            if (calculationResult.Success && calculationResult.TotalDiscountAmount > 0)
            {
                applicableDiscounts.Add(new ApplicableDiscount
                {
                    Discount = discount,
                    CalculatedAmount = calculationResult.TotalDiscountAmount,
                    CanCombine = CanCombineWithOthers(discount)
                });
            }
        }

        // Sort by priority (lower number = higher priority), with deterministic tie-breaking
        return applicableDiscounts
            .OrderBy(d => d.Discount.Priority)
            .ThenBy(d => d.Discount.DateCreated)
            .ThenBy(d => d.Discount.Id)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<DiscountValidationResult> ValidateCodeAsync(
        string code,
        DiscountContext context,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.NotFound,
                "Discount code is required.");
        }

        var discount = context.BasketId.HasValue
            ? await discountService.GetByCodeAsync(code, context.BasketId, ct)
            : await discountService.GetByCodeAsync(code, ct);
        if (discount == null)
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.NotFound,
                "Discount code not found.");
        }

        return await ValidateDiscountAsync(discount, context, ct);
    }

    /// <inheritdoc />
    public Task<DiscountCalculationResult> CalculateAsync(
        Discount discount,
        DiscountContext context,
        CancellationToken ct = default)
    {
        try
        {
            var effectiveContext = context;
            if (discount.RuleTree != null && ruleProviderRegistry != null)
            {
                var initialItems = discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY
                    ? DiscountTargetMatcher.GetMatchingLineItems(context.LineItems, discount.TargetRules.ToList())
                    : context.LineItems;
                var treeEval = ruleProviderRegistry.EvaluateRuleTree(discount, discount.RuleTree, context, initialItems);
                if (!treeEval.IsMatch)
                {
                    return Task.FromResult(new DiscountCalculationResult
                    {
                        Success = true,
                        Discount = discount
                    });
                }

                if (treeEval.MatchedLineItems != null && treeEval.MatchedLineItems.Count < context.LineItems.Count)
                {
                    effectiveContext = CloneContextWithLineItems(context, treeEval.MatchedLineItems);
                }
            }

            if (discount.RewardType == DiscountRewardType.PaymentFee)
            {
                var feeResult = CalculatePaymentFeeReward(discount, effectiveContext);
                ApplyMaxDiscountCap(feeResult, discount, effectiveContext);
                return Task.FromResult(feeResult);
            }

            var result = discount.Category switch
            {
                DiscountCategory.AmountOffProducts => CalculateAmountOffProducts(discount, effectiveContext),
                DiscountCategory.BuyXGetY => CalculateBuyXGetY(discount, effectiveContext),
                DiscountCategory.AmountOffOrder => CalculateAmountOffOrder(discount, effectiveContext),
                DiscountCategory.FreeShipping => CalculateFreeShipping(discount, effectiveContext),
                _ => DiscountCalculationResult.Failed($"Unknown discount category: {discount.Category}")
            };
            ApplyMaxDiscountCap(result, discount, effectiveContext);
            return Task.FromResult(result);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error calculating discount {DiscountId}", discount.Id);
            return Task.FromResult(DiscountCalculationResult.Failed("An error occurred while calculating the discount."));
        }
    }

    /// <inheritdoc />
    public async Task<ApplyDiscountsResult> ApplyDiscountsAsync(
        List<Discount> discounts,
        List<LineItem> lineItems,
        DiscountContext context,
        CancellationToken ct = default)
    {
        // Select combinable discounts honoring Priority or BestDiscountWins mode
        var validDiscounts = await SelectCombinableDiscountsAsync(discounts, context, ct);
        return await ApplySelectedDiscountsCoreAsync(validDiscounts, context, ct);
    }

    private async Task<ApplyDiscountsResult> ApplySelectedDiscountsCoreAsync(
        List<Discount> validDiscounts,
        DiscountContext context,
        CancellationToken ct)
    {
        var result = new ApplyDiscountsResult { Success = true };
        var allDiscountedItems = new Dictionary<Guid, DiscountedLineItem>();

        // Track running subtotal, remaining shipping total, remaining payment fee, and remaining line totals without mutating caller's context
        var runningSubTotal = Math.Max(0m, context.SubTotal);
        var remainingShippingTotal = Math.Max(0m, context.ShippingTotal);
        var remainingPaymentFeeTotal = Math.Max(0m, context.PaymentFeeTotal);
        var originalLineById = context.LineItems.ToDictionary(li => li.LineItemId);
        var remainingLineTotals = context.LineItems.ToDictionary(
            li => li.LineItemId,
            li => Math.Max(0m, li.LineTotal));
        var remainingShippingOptions = context.ShippingOptions
            .Select(o => new DiscountContextShippingOption
            {
                GroupId = o.GroupId,
                ShippingOptionId = o.ShippingOptionId,
                SelectionKey = o.SelectionKey,
                Cost = Math.Max(0m, o.Cost)
            })
            .ToList();

        foreach (var discount in validDiscounts)
        {
            var workingContext = CreateWorkingContext(
                context,
                runningSubTotal,
                remainingShippingTotal,
                remainingPaymentFeeTotal,
                remainingLineTotals,
                remainingShippingOptions,
                discount.Category);

            var calculationResult = await CalculateAsync(discount, workingContext, ct);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                continue;
            }

            decimal appliedDiscountAmount;

            if (discount.RewardType == DiscountRewardType.PaymentFee)
            {
                appliedDiscountAmount = currencyService.Round(
                    Math.Min(Math.Max(0m, calculationResult.PaymentFeeDiscountAmount), remainingPaymentFeeTotal),
                    context.CurrencyCode);

                if (appliedDiscountAmount <= 0m)
                {
                    continue;
                }

                remainingPaymentFeeTotal = Math.Max(0m, remainingPaymentFeeTotal - appliedDiscountAmount);
            }
            else if (discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
            {
                appliedDiscountAmount = 0m;

                foreach (var item in calculationResult.DiscountedLineItems)
                {
                    if (!originalLineById.TryGetValue(item.LineItemId, out var originalLine))
                    {
                        continue;
                    }

                    var remainingForLine = remainingLineTotals.GetValueOrDefault(item.LineItemId, 0m);
                    if (remainingForLine <= 0m)
                    {
                        continue;
                    }

                    var cappedItemDiscount = currencyService.Round(
                        Math.Min(Math.Max(0m, item.TotalDiscount), remainingForLine),
                        context.CurrencyCode);

                    if (cappedItemDiscount <= 0m)
                    {
                        continue;
                    }

                    remainingLineTotals[item.LineItemId] = Math.Max(0m, remainingForLine - cappedItemDiscount);
                    appliedDiscountAmount += cappedItemDiscount;

                    if (allDiscountedItems.TryGetValue(item.LineItemId, out var existing))
                    {
                        var maxAllowedForLine = Math.Max(0m, originalLine.LineTotal);
                        existing.TotalDiscount = Math.Min(maxAllowedForLine, existing.TotalDiscount + cappedItemDiscount);
                        existing.DiscountedQuantity = Math.Min(
                            Math.Max(1, originalLine.Quantity),
                            Math.Max(existing.DiscountedQuantity, item.DiscountedQuantity));
                        existing.DiscountPerUnit = existing.DiscountedQuantity > 0
                            ? currencyService.Round(existing.TotalDiscount / existing.DiscountedQuantity, context.CurrencyCode)
                            : 0m;
                        existing.DiscountedUnitPrice = Math.Max(0m, existing.OriginalUnitPrice - existing.DiscountPerUnit);
                    }
                    else
                    {
                        var discountedQty = Math.Min(Math.Max(1, originalLine.Quantity), Math.Max(1, item.DiscountedQuantity));
                        var discountPerUnit = currencyService.Round(cappedItemDiscount / discountedQty, context.CurrencyCode);
                        allDiscountedItems[item.LineItemId] = new DiscountedLineItem
                        {
                            LineItemId = item.LineItemId,
                            ProductId = item.ProductId,
                            DiscountedQuantity = discountedQty,
                            DiscountPerUnit = discountPerUnit,
                            TotalDiscount = cappedItemDiscount,
                            OriginalUnitPrice = originalLine.UnitPrice,
                            DiscountedUnitPrice = Math.Max(0m, originalLine.UnitPrice - discountPerUnit)
                        };
                    }
                }

                appliedDiscountAmount = currencyService.Round(appliedDiscountAmount, context.CurrencyCode);
                if (appliedDiscountAmount <= 0m)
                {
                    continue;
                }

                runningSubTotal = Math.Max(0m, runningSubTotal - appliedDiscountAmount);
            }
            else if (discount.Category == DiscountCategory.AmountOffOrder)
            {
                appliedDiscountAmount = currencyService.Round(
                    Math.Min(Math.Max(0m, calculationResult.OrderDiscountAmount), runningSubTotal),
                    context.CurrencyCode);

                if (appliedDiscountAmount <= 0m)
                {
                    continue;
                }

                runningSubTotal = Math.Max(0m, runningSubTotal - appliedDiscountAmount);
            }
            else if (discount.Category == DiscountCategory.FreeShipping)
            {
                appliedDiscountAmount = currencyService.Round(
                    Math.Min(Math.Max(0m, calculationResult.ShippingDiscountAmount), remainingShippingTotal),
                    context.CurrencyCode);

                if (appliedDiscountAmount <= 0m)
                {
                    continue;
                }

                remainingShippingTotal = Math.Max(0m, remainingShippingTotal - appliedDiscountAmount);
                ReduceRemainingShippingOptions(remainingShippingOptions, discount, appliedDiscountAmount, context.CurrencyCode);
            }
            else
            {
                appliedDiscountAmount = currencyService.Round(
                    Math.Max(0m, calculationResult.TotalDiscountAmount),
                    context.CurrencyCode);

                if (appliedDiscountAmount <= 0m)
                {
                    continue;
                }
            }

            result.AppliedDiscounts.Add(new AppliedDiscountInfo
            {
                DiscountId = discount.Id,
                Name = discount.Name,
                Code = discount.Code,
                Category = discount.Category,
                DiscountAmount = appliedDiscountAmount
            });

            result.TotalDiscountAmount += appliedDiscountAmount;
        }

        result.DiscountedLineItems = allDiscountedItems.Values.ToList();
        return result;
    }

    private void ReduceRemainingShippingOptions(
        List<DiscountContextShippingOption> remainingShippingOptions,
        Discount discount,
        decimal appliedAmount,
        string currencyCode)
    {
        if (remainingShippingOptions.Count == 0 || appliedAmount <= 0m)
        {
            return;
        }

        var eligible = GetEligibleShippingOptions(discount.FreeShippingConfig, remainingShippingOptions);
        var eligibleSum = eligible.Sum(o => Math.Max(0m, o.Cost));
        if (eligibleSum <= 0m)
        {
            return;
        }

        var remainingToAllocate = Math.Min(appliedAmount, eligibleSum);
        for (var i = 0; i < eligible.Count; i++)
        {
            var opt = eligible[i];
            var deduction = i == eligible.Count - 1
                ? Math.Min(opt.Cost, remainingToAllocate)
                : Math.Min(opt.Cost, currencyService.Round(appliedAmount * (opt.Cost / eligibleSum), currencyCode));
            opt.Cost = Math.Max(0m, currencyService.Round(opt.Cost - deduction, currencyCode));
            remainingToAllocate = Math.Max(0m, currencyService.Round(remainingToAllocate - deduction, currencyCode));
        }
    }

    private DiscountContext CreateWorkingContext(
        DiscountContext source,
        decimal runningSubTotal,
        decimal remainingShippingTotal,
        decimal remainingPaymentFeeTotal,
        Dictionary<Guid, decimal> remainingLineTotals,
        List<DiscountContextShippingOption> remainingShippingOptions,
        DiscountCategory category)
    {
        var remainingLineSum = remainingLineTotals.Values.Sum();
        var orderScale = category == DiscountCategory.AmountOffOrder &&
                         remainingLineSum > 0m &&
                         runningSubTotal < remainingLineSum
            ? runningSubTotal / remainingLineSum
            : 1m;

        var workingItems = source.LineItems.Select(li =>
        {
            var baseRemaining = remainingLineTotals.GetValueOrDefault(li.LineItemId, Math.Max(0m, li.LineTotal));
            var effectiveLineTotal = orderScale < 1m
                ? currencyService.Round(baseRemaining * orderScale, source.CurrencyCode)
                : baseRemaining;
            var effectiveUnitPrice = li.Quantity > 0
                ? effectiveLineTotal / li.Quantity
                : 0m;

            return new DiscountContextLineItem
            {
                LineItemId = li.LineItemId,
                ProductId = li.ProductId,
                ProductRootId = li.ProductRootId,
                CollectionIds = li.CollectionIds,
                ProductFilterIds = li.ProductFilterIds,
                ProductTypeId = li.ProductTypeId,
                SupplierId = li.SupplierId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Quantity = li.Quantity,
                UnitPrice = effectiveUnitPrice,
                LineTotal = effectiveLineTotal,
                IsTaxable = li.IsTaxable,
                TaxRate = li.TaxRate,
                IsAddon = li.IsAddon,
                ParentLineItemId = li.ParentLineItemId,
                ExtendedData = li.ExtendedData,
                CustomProperties = li.CustomProperties
            };
        }).ToList();

        return new DiscountContext
        {
            CustomerId = source.CustomerId,
            CustomerEmail = source.CustomerEmail,
            LineItems = workingItems,
            SubTotal = runningSubTotal,
            ShippingTotal = remainingShippingTotal,
            CurrencyCode = source.CurrencyCode,
            PresentmentCurrencyCode = source.PresentmentCurrencyCode,
            PresentmentToStoreRate = source.PresentmentToStoreRate,
            PricesIncludeTax = source.PricesIncludeTax,
            IsTaxExempt = source.IsTaxExempt,
            ShippingAddress = source.ShippingAddress,
            BillingAddress = source.BillingAddress,
            SelectedShippingOptionId = source.SelectedShippingOptionId,
            SelectedShippingOptionIds = source.SelectedShippingOptionIds,
            SelectedPaymentProviderAlias = source.SelectedPaymentProviderAlias,
            SelectedPaymentMethodAlias = source.SelectedPaymentMethodAlias,
            PaymentFeeTotal = remainingPaymentFeeTotal,
            OrderExtendedData = source.OrderExtendedData,
            CustomerSegmentIds = source.CustomerSegmentIds,
            BasketId = source.BasketId,
            AppliedDiscountIds = source.AppliedDiscountIds,
            Channel = source.Channel,
            MarketId = source.MarketId,
            SelectionMode = source.SelectionMode,
            ShippingOptions = remainingShippingOptions
        };
    }

    private static DiscountContext CloneContextWithLineItems(DiscountContext source, List<DiscountContextLineItem> filteredItems)
    {
        return new DiscountContext
        {
            CustomerId = source.CustomerId,
            CustomerEmail = source.CustomerEmail,
            LineItems = filteredItems,
            SubTotal = filteredItems.Sum(i => Math.Max(0m, i.LineTotal)),
            ShippingTotal = source.ShippingTotal,
            CurrencyCode = source.CurrencyCode,
            PresentmentCurrencyCode = source.PresentmentCurrencyCode,
            PresentmentToStoreRate = source.PresentmentToStoreRate,
            PricesIncludeTax = source.PricesIncludeTax,
            IsTaxExempt = source.IsTaxExempt,
            ShippingAddress = source.ShippingAddress,
            BillingAddress = source.BillingAddress,
            SelectedShippingOptionId = source.SelectedShippingOptionId,
            SelectedShippingOptionIds = source.SelectedShippingOptionIds,
            SelectedPaymentProviderAlias = source.SelectedPaymentProviderAlias,
            SelectedPaymentMethodAlias = source.SelectedPaymentMethodAlias,
            PaymentFeeTotal = source.PaymentFeeTotal,
            OrderExtendedData = source.OrderExtendedData,
            CustomerSegmentIds = source.CustomerSegmentIds,
            BasketId = source.BasketId,
            AppliedDiscountIds = source.AppliedDiscountIds,
            Channel = source.Channel,
            MarketId = source.MarketId,
            SelectionMode = source.SelectionMode,
            ShippingOptions = source.ShippingOptions
        };
    }

    /// <inheritdoc />
    public bool CanCombine(Discount discount1, Discount discount2)
    {
        // Check if discount1 allows combining with discount2's category
        var canDiscount1CombineWithDiscount2 = discount2.Category switch
        {
            DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY =>
                discount1.CanCombineWithProductDiscounts,
            DiscountCategory.AmountOffOrder => discount1.CanCombineWithOrderDiscounts,
            DiscountCategory.FreeShipping => discount1.CanCombineWithShippingDiscounts,
            _ => false
        };

        // Check if discount2 allows combining with discount1's category
        var canDiscount2CombineWithDiscount1 = discount1.Category switch
        {
            DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY =>
                discount2.CanCombineWithProductDiscounts,
            DiscountCategory.AmountOffOrder => discount2.CanCombineWithOrderDiscounts,
            DiscountCategory.FreeShipping => discount2.CanCombineWithShippingDiscounts,
            _ => false
        };

        return canDiscount1CombineWithDiscount2 && canDiscount2CombineWithDiscount1;
    }

    /// <inheritdoc />
    public async Task<DiscountValidationResult> ValidateDiscountAsync(
        Discount discount,
        DiscountContext context,
        CancellationToken ct = default)
    {
        // Check status
        if (discount.Status != DiscountStatus.Active)
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.Inactive,
                "This discount is not currently active.");
        }

        // Check date range
        var now = DateTime.UtcNow;
        if (discount.StartsAt > now)
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.NotStarted,
                "This discount has not started yet.");
        }

        if (discount.EndsAt.HasValue && discount.EndsAt.Value < now)
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.Expired,
                "This discount has expired.");
        }

        // Check total usage limit
        if (discount.TotalUsageLimit.HasValue)
        {
            var usageCount = context.BasketId.HasValue
                ? await discountService.GetUsageCountExcludingUnpaidBasketAsync(discount.Id, context.BasketId.Value, ct)
                : await discountService.GetUsageCountAsync(discount.Id, ct);
            if (usageCount >= discount.TotalUsageLimit.Value)
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.UsageLimitReached,
                    "This discount has reached its usage limit.");
            }
        }

        // Check per-customer usage limit (fail closed for anonymous guests without email/customer ID)
        if (discount.PerCustomerUsageLimit.HasValue)
        {
            var resolvedEmail = !string.IsNullOrWhiteSpace(context.CustomerEmail)
                ? context.CustomerEmail
                : context.ShippingAddress?.Email;

            if (context.CustomerId.HasValue)
            {
                var customerUsageCount = context.BasketId.HasValue
                    ? await discountService.GetCustomerUsageCountExcludingUnpaidBasketAsync(
                        discount.Id, context.CustomerId.Value, context.BasketId.Value, ct)
                    : await discountService.GetCustomerUsageCountAsync(
                        discount.Id, context.CustomerId.Value, ct);
                if (customerUsageCount >= discount.PerCustomerUsageLimit.Value)
                {
                    return DiscountValidationResult.Invalid(
                        DiscountValidationErrorCode.CustomerUsageLimitReached,
                        "You have reached the usage limit for this discount.");
                }

                // Also check guest usage by email so a customer who redeemed as a guest cannot bypass the limit
                if (!string.IsNullOrWhiteSpace(resolvedEmail))
                {
                    var emailUsageCount = context.BasketId.HasValue
                        ? await discountService.GetCustomerUsageCountByEmailExcludingUnpaidBasketAsync(
                            discount.Id, resolvedEmail, context.BasketId.Value, ct)
                        : await discountService.GetCustomerUsageCountByEmailAsync(
                            discount.Id, resolvedEmail, ct);
                    if (emailUsageCount >= discount.PerCustomerUsageLimit.Value)
                    {
                        return DiscountValidationResult.Invalid(
                            DiscountValidationErrorCode.CustomerUsageLimitReached,
                            "You have reached the usage limit for this discount.");
                    }
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(resolvedEmail))
                {
                    return DiscountValidationResult.Invalid(
                        DiscountValidationErrorCode.CustomerNotEligible,
                        "Please sign in or provide your email address to use this discount.");
                }

                var guestUsageCount = context.BasketId.HasValue
                    ? await discountService.GetCustomerUsageCountByEmailExcludingUnpaidBasketAsync(
                        discount.Id, resolvedEmail, context.BasketId.Value, ct)
                    : await discountService.GetCustomerUsageCountByEmailAsync(
                        discount.Id, resolvedEmail, ct);
                if (guestUsageCount >= discount.PerCustomerUsageLimit.Value)
                {
                    return DiscountValidationResult.Invalid(
                        DiscountValidationErrorCode.CustomerUsageLimitReached,
                        "You have reached the usage limit for this discount.");
                }
            }
        }

        // Check sales channel scope (fail closed when AllowedChannels is configured)
        var allowedChannels = discount.AllowedChannels;
        if (allowedChannels.Count > 0)
        {
            var activeChannel = context.Channel?.Trim();
            if (string.IsNullOrWhiteSpace(activeChannel) ||
                !allowedChannels.Contains(activeChannel, StringComparer.OrdinalIgnoreCase))
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.ChannelNotAllowed,
                    "This discount is not valid on this sales channel.");
            }
        }

        // Check market scope (fail closed when AllowedMarketIds is configured)
        var allowedMarkets = discount.AllowedMarketIds;
        if (allowedMarkets.Count > 0)
        {
            if (!context.MarketId.HasValue || !allowedMarkets.Contains(context.MarketId.Value))
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.MarketNotAllowed,
                    "This discount is not valid for your region or market.");
            }
        }

        // Check first-order-only eligibility (enforced by CustomerId + normalized guest email; fail closed when both missing)
        if (discount.FirstOrderOnly)
        {
            var resolvedEmail = !string.IsNullOrWhiteSpace(context.CustomerEmail)
                ? context.CustomerEmail
                : !string.IsNullOrWhiteSpace(context.BillingAddress?.Email)
                    ? context.BillingAddress.Email
                    : context.ShippingAddress?.Email;

            if (!context.CustomerId.HasValue && string.IsNullOrWhiteSpace(resolvedEmail))
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.FirstOrderOnly,
                    "Please sign in or enter your email address to use this first-order discount.");
            }

            var hasPriorOrders = await discountService.HasPriorOrdersAsync(
                context.CustomerId,
                resolvedEmail,
                context.BasketId,
                context.ExcludeInvoiceId,
                ct);
            if (!hasPriorOrders &&
                !string.IsNullOrWhiteSpace(context.ShippingAddress?.Email) &&
                !string.Equals(context.ShippingAddress.Email.Trim(), resolvedEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                hasPriorOrders = await discountService.HasPriorOrdersAsync(
                    null,
                    context.ShippingAddress.Email,
                    context.BasketId,
                    context.ExcludeInvoiceId,
                    ct);
            }

            if (hasPriorOrders)
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.FirstOrderOnly,
                    "This discount is valid for first-time orders only.");
            }
        }

        // Check customer eligibility
        if (discount.EligibilityRules.Count > 0)
        {
            var isEligible = await CheckCustomerEligibilityAsync(discount, context, ct);
            if (!isEligible)
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.CustomerNotEligible,
                    "You are not eligible for this discount.");
            }
        }

        // Check minimum requirements
        if (!CheckMinimumRequirements(discount, context))
        {
            var requirementMessage = discount.RequirementType switch
            {
                DiscountRequirementType.MinimumPurchaseAmount =>
                    $"Minimum purchase of {currencyService.FormatAmount(discount.RequirementValue ?? 0m, context.CurrencyCode)} required.",
                DiscountRequirementType.MinimumQuantity =>
                    $"Minimum quantity of {(discount.RequirementValue ?? 0m).ToString("N0", CultureInfo.InvariantCulture)} items required.",
                _ => "Minimum requirements not met."
            };

            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.MinimumRequirementNotMet,
                requirementMessage);
        }

        // Check for applicable products (for product-level discounts)
        if (discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
        {
            var matchingItems = DiscountTargetMatcher.GetMatchingLineItems(
                context.LineItems, discount.TargetRules.ToList());
            if (matchingItems.Count == 0)
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.NoApplicableProducts,
                    "No products in your cart qualify for this discount.");
            }
        }

        // Check if already applied
        if (context.AppliedDiscountIds?.Contains(discount.Id) == true)
        {
            return DiscountValidationResult.Invalid(
                DiscountValidationErrorCode.AlreadyApplied,
                "This discount has already been applied.");
        }

        // Evaluate composable rule tree (ALL / ANY / FUNNEL) when configured
        if (discount.RuleTree != null && ruleProviderRegistry != null)
        {
            var candidateItems = discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY
                ? DiscountTargetMatcher.GetMatchingLineItems(context.LineItems, discount.TargetRules.ToList())
                : context.LineItems;

            var ruleEval = ruleProviderRegistry.EvaluateRuleTree(discount, discount.RuleTree, context, candidateItems);
            if (!ruleEval.IsMatch)
            {
                return DiscountValidationResult.Invalid(
                    DiscountValidationErrorCode.RuleNotMatched,
                    ruleEval.FailureReason ?? "This order does not meet the conditions for this discount.");
            }
        }

        return DiscountValidationResult.Valid(discount);
    }

    private async Task<bool> CheckCustomerEligibilityAsync(
        Discount discount,
        DiscountContext context,
        CancellationToken ct)
    {
        if (discount.EligibilityRules.Count == 0)
        {
            return true;
        }

        foreach (var rule in discount.EligibilityRules)
        {
            var eligibilityIds = rule.GetEligibilityIdsList();

            switch (rule.EligibilityType)
            {
                case DiscountEligibilityType.AllCustomers:
                    return true;

                case DiscountEligibilityType.CustomerSegments:
                    if (context.CustomerSegmentIds != null &&
                        eligibilityIds.Any(id => context.CustomerSegmentIds.Contains(id)))
                    {
                        return true;
                    }
                    // Check via service if segment IDs not provided in context
                    if (context.CustomerId.HasValue)
                    {
                        foreach (var segmentId in eligibilityIds)
                        {
                            var isInSegment = await customerSegmentService.IsCustomerInSegmentAsync(
                                segmentId, context.CustomerId.Value, ct);
                            if (isInSegment)
                            {
                                return true;
                            }
                        }
                    }
                    break;

                case DiscountEligibilityType.SpecificCustomers:
                    if (context.CustomerId.HasValue && eligibilityIds.Contains(context.CustomerId.Value))
                    {
                        return true;
                    }
                    break;
            }
        }

        return false;
    }

    private bool CheckMinimumRequirements(Discount discount, DiscountContext context)
    {
        if (discount.RequirementType == DiscountRequirementType.None)
        {
            return true;
        }

        // Get matching items for requirement check
        var targetRules = discount.TargetRules.ToList();
        var matchingItems = DiscountTargetMatcher.GetMatchingLineItems(context.LineItems, targetRules);

        return discount.RequirementType switch
        {
            DiscountRequirementType.MinimumPurchaseAmount =>
                matchingItems.Sum(i => i.LineTotal) >= (discount.RequirementValue ?? 0),
            DiscountRequirementType.MinimumQuantity =>
                matchingItems.Where(i => !i.IsAddon).Sum(i => i.Quantity) >= (discount.RequirementValue ?? 0),
            _ => true
        };
    }

    private DiscountCalculationResult CalculateAmountOffProducts(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        var matchingItems = DiscountTargetMatcher.GetMatchingLineItems(
            context.LineItems, discount.TargetRules.ToList());

        if (matchingItems.Count == 0)
        {
            return result;
        }

        var (effectiveValueType, effectiveValue, hasMatchedReward) = ResolveEffectiveRewardValue(discount, context, matchingItems);
        if (!hasMatchedReward || (effectiveValueType != DiscountValueType.Free && effectiveValue <= 0m))
        {
            return result;
        }

        var isAfterTaxNet = discount.ApplyAfterTax && !context.PricesIncludeTax && !context.IsTaxExempt;
        var rawGrossDiscounts = isAfterTaxNet ? new List<(DiscountContextLineItem Item, decimal GrossDiscount, decimal TaxMultiplier)>() : null;

        foreach (var item in matchingItems)
        {
            // Do not apply FixedAmount per-unit product discounts onto add-on lines (prevents double-dipping per product)
            if (item.IsAddon && effectiveValueType == Accounting.Models.DiscountValueType.FixedAmount)
            {
                continue;
            }

            if (item.UnitPrice <= 0m || item.Quantity <= 0)
            {
                continue;
            }

            if (isAfterTaxNet)
            {
                var taxMultiplier = GetTaxMultiplier(item);
                var unitPriceIncludingTax = currencyService.Round(item.UnitPrice * taxMultiplier, context.CurrencyCode);

                var discountPerUnitIncludingTax = effectiveValueType switch
                {
                    Accounting.Models.DiscountValueType.Percentage =>
                        currencyService.Round(unitPriceIncludingTax * (effectiveValue / 100m), context.CurrencyCode),
                    Accounting.Models.DiscountValueType.FixedAmount =>
                        Math.Min(effectiveValue, unitPriceIncludingTax),
                    _ => unitPriceIncludingTax
                };

                var totalDiscountIncludingTax = discountPerUnitIncludingTax * item.Quantity;
                rawGrossDiscounts!.Add((item, totalDiscountIncludingTax, taxMultiplier));
                continue;
            }

            decimal discountPerUnit;
            decimal totalDiscount;
            if (effectiveValueType == Accounting.Models.DiscountValueType.Percentage)
            {
                discountPerUnit = currencyService.Round(item.UnitPrice * (effectiveValue / 100m), context.CurrencyCode);
                totalDiscount = currencyService.Round(discountPerUnit * item.Quantity, context.CurrencyCode);
            }
            else if (effectiveValueType == Accounting.Models.DiscountValueType.FixedAmount)
            {
                discountPerUnit = Math.Min(effectiveValue, item.UnitPrice);
                totalDiscount = currencyService.Round(discountPerUnit * item.Quantity, context.CurrencyCode);
            }
            else // Free
            {
                discountPerUnit = item.UnitPrice;
                totalDiscount = currencyService.Round(discountPerUnit * item.Quantity, context.CurrencyCode);
            }

            result.DiscountedLineItems.Add(new DiscountedLineItem
            {
                LineItemId = item.LineItemId,
                ProductId = item.ProductId,
                DiscountedQuantity = item.Quantity,
                DiscountPerUnit = discountPerUnit,
                TotalDiscount = totalDiscount,
                OriginalUnitPrice = item.UnitPrice,
                DiscountedUnitPrice = Math.Max(0, item.UnitPrice - discountPerUnit)
            });

            result.ProductDiscountAmount += totalDiscount;
        }

        if (isAfterTaxNet && rawGrossDiscounts is { Count: > 0 })
        {
            var grossSum = rawGrossDiscounts.Sum(x => x.GrossDiscount);
            var grossCap = discount.MaxDiscountAmount is > 0m
                ? currencyService.Round(discount.MaxDiscountAmount.Value, context.CurrencyCode)
                : (decimal?)null;
            var needsGrossScale = grossCap.HasValue && grossSum > grossCap.Value && grossSum > 0m;
            var remainingGrossCap = grossCap ?? 0m;

            for (var i = 0; i < rawGrossDiscounts.Count; i++)
            {
                var (item, itemGross, taxMultiplier) = rawGrossDiscounts[i];
                var effectiveGross = needsGrossScale
                    ? (i == rawGrossDiscounts.Count - 1
                        ? Math.Min(itemGross, remainingGrossCap)
                        : Math.Min(itemGross, currencyService.Round(grossCap!.Value * (itemGross / grossSum), context.CurrencyCode)))
                    : itemGross;
                if (needsGrossScale)
                {
                    remainingGrossCap = Math.Max(0m, currencyService.Round(remainingGrossCap - effectiveGross, context.CurrencyCode));
                }

                var lineCap = currencyService.Round(item.UnitPrice * item.Quantity, context.CurrencyCode);
                var totalDiscount = Math.Clamp(
                    currencyService.Round(effectiveGross / taxMultiplier, context.CurrencyCode),
                    0m,
                    lineCap);
                if (totalDiscount <= 0m)
                {
                    continue;
                }

                var discountPerUnit = item.Quantity > 0
                    ? Math.Clamp(currencyService.Round(totalDiscount / item.Quantity, context.CurrencyCode), 0m, item.UnitPrice)
                    : 0m;

                result.DiscountedLineItems.Add(new DiscountedLineItem
                {
                    LineItemId = item.LineItemId,
                    ProductId = item.ProductId,
                    DiscountedQuantity = item.Quantity,
                    DiscountPerUnit = discountPerUnit,
                    TotalDiscount = totalDiscount,
                    OriginalUnitPrice = item.UnitPrice,
                    DiscountedUnitPrice = Math.Max(0, item.UnitPrice - discountPerUnit)
                });

                result.ProductDiscountAmount += totalDiscount;
            }
        }

        result.TotalDiscountAmount = result.ProductDiscountAmount;
        return result;
    }

    private DiscountCalculationResult CalculateBuyXGetY(Discount discount, DiscountContext context)
    {
        if (discount.BuyXGetYConfig == null)
        {
            return DiscountCalculationResult.Failed("Buy X Get Y configuration is missing.");
        }

        return buyXGetYCalculator.Calculate(discount, context);
    }

    private DiscountCalculationResult CalculateAmountOffOrder(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        var (effectiveValueType, effectiveValue, hasMatchedReward) = ResolveEffectiveRewardValue(discount, context, context.LineItems);
        if (!hasMatchedReward || (effectiveValueType != DiscountValueType.Free && effectiveValue <= 0m))
        {
            return result;
        }

        decimal orderDiscount;
        if (discount.ApplyAfterTax && !context.PricesIncludeTax && !context.IsTaxExempt)
        {
            var eligibleItems = context.LineItems.Where(i => i.Quantity > 0).ToList();
            if (eligibleItems.Count == 0)
            {
                orderDiscount = 0;
            }
            else
            {
                var afterTaxBase = currencyService.Round(
                    eligibleItems.Sum(GetLineTotalIncludingTax),
                    context.CurrencyCode);

                decimal afterTaxDiscount = effectiveValueType switch
                {
                    Accounting.Models.DiscountValueType.Percentage =>
                        currencyService.Round(afterTaxBase * (effectiveValue / 100m), context.CurrencyCode),
                    Accounting.Models.DiscountValueType.FixedAmount =>
                        Math.Min(effectiveValue, afterTaxBase),
                    _ => 0m
                };

                // Apply MaxDiscountAmount cap to the gross after-tax discount BEFORE pre-tax conversion
                if (discount.MaxDiscountAmount is > 0m)
                {
                    var grossCap = currencyService.Round(discount.MaxDiscountAmount.Value, context.CurrencyCode);
                    afterTaxDiscount = Math.Min(afterTaxDiscount, grossCap);
                }

                orderDiscount = ConvertAfterTaxToPreTaxDiscount(
                    afterTaxDiscount,
                    eligibleItems,
                    context.CurrencyCode);
                orderDiscount = Math.Min(orderDiscount, context.SubTotal);
            }
        }
        else if (effectiveValueType == Accounting.Models.DiscountValueType.Percentage)
        {
            orderDiscount = currencyService.Round(context.SubTotal * (effectiveValue / 100m), context.CurrencyCode);
        }
        else if (effectiveValueType == Accounting.Models.DiscountValueType.FixedAmount)
        {
            orderDiscount = Math.Min(effectiveValue, context.SubTotal);
        }
        else // Free - not applicable for order discounts
        {
            orderDiscount = 0;
        }

        result.OrderDiscountAmount = orderDiscount;
        result.TotalDiscountAmount = orderDiscount;
        return result;
    }

    private DiscountCalculationResult CalculatePaymentFeeReward(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        if (context.PaymentFeeTotal <= 0m)
        {
            return result;
        }

        var (effectiveValueType, effectiveValue, hasMatchedReward) = ResolveEffectiveRewardValue(discount, context, context.LineItems);
        if (!hasMatchedReward)
        {
            return result;
        }

        var feeDiscount = effectiveValueType switch
        {
            DiscountValueType.Free => context.PaymentFeeTotal,
            DiscountValueType.Percentage => currencyService.Round(
                context.PaymentFeeTotal * (Math.Clamp(effectiveValue, 0m, 100m) / 100m),
                context.CurrencyCode),
            DiscountValueType.FixedAmount => Math.Min(Math.Max(0m, effectiveValue), context.PaymentFeeTotal),
            _ => 0m
        };

        feeDiscount = Math.Clamp(feeDiscount, 0m, context.PaymentFeeTotal);
        result.PaymentFeeDiscountAmount = feeDiscount;
        result.TotalDiscountAmount = feeDiscount;
        return result;
    }

    private (DiscountValueType ValueType, decimal Value, bool HasMatchedReward) ResolveEffectiveRewardValue(
        Discount discount,
        DiscountContext context,
        IReadOnlyList<DiscountContextLineItem> qualifyingItems)
    {
        // 1. Volume / Spend Tiers take highest precedence when configured
        var tiers = discount.Tiers;
        if (tiers.Count > 0)
        {
            var metric = discount.RequirementType == DiscountRequirementType.MinimumQuantity
                ? qualifyingItems.Where(i => !i.IsAddon).Sum(i => (decimal)i.Quantity)
                : (discount.Category == DiscountCategory.AmountOffProducts
                    ? qualifyingItems.Sum(i => Math.Max(0m, i.LineTotal))
                    : Math.Max(0m, context.SubTotal));

            var matchedTier = tiers
                .Where(t => metric >= t.MinThreshold && (!t.MaxThreshold.HasValue || metric < t.MaxThreshold.Value))
                .OrderByDescending(t => t.MinThreshold)
                .FirstOrDefault();

            return matchedTier != null
                ? (matchedTier.ValueType, matchedTier.Value, true)
                : (discount.ValueType, 0m, false);
        }

        // 2. Per-currency fixed amount override when ValueType is FixedAmount
        if (discount.ValueType == DiscountValueType.FixedAmount)
        {
            var currencyValues = discount.CurrencyValues;
            if (currencyValues.Count > 0)
            {
                // Prefer presentment currency match when basket/checkout is displaying a non-store currency
                if (!string.IsNullOrWhiteSpace(context.PresentmentCurrencyCode))
                {
                    var presentmentMatch = currencyValues.FirstOrDefault(kvp =>
                        string.Equals(kvp.Key, context.PresentmentCurrencyCode, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(presentmentMatch.Key))
                    {
                        var isDifferentCurrency = !string.IsNullOrWhiteSpace(context.CurrencyCode) &&
                            !string.Equals(context.PresentmentCurrencyCode, context.CurrencyCode, StringComparison.OrdinalIgnoreCase);

                        if (!isDifferentCurrency)
                        {
                            return (DiscountValueType.FixedAmount, presentmentMatch.Value, true);
                        }

                        if (context.PresentmentToStoreRate is > 0m)
                        {
                            var val = currencyService.Round(
                                presentmentMatch.Value * context.PresentmentToStoreRate.Value,
                                context.CurrencyCode);
                            return (DiscountValueType.FixedAmount, val, true);
                        }

                        // Fail closed on missing/invalid FX rate: skip CurrencyValues[presentmentCurrency]
                        // and fall back to store-currency values below.
                    }
                }

                if (!string.IsNullOrWhiteSpace(context.CurrencyCode))
                {
                    var match = currencyValues.FirstOrDefault(kvp =>
                        string.Equals(kvp.Key, context.CurrencyCode, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Key))
                    {
                        return (DiscountValueType.FixedAmount, match.Value, true);
                    }
                }
            }
        }

        return (discount.ValueType, discount.Value, true);
    }

    private DiscountCalculationResult CalculateFreeShipping(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        var maxShippingTotal = Math.Max(0m, context.ShippingTotal);
        if (maxShippingTotal <= 0m)
        {
            return result;
        }

        var config = discount.FreeShippingConfig;
        decimal eligibleShippingTotal;

        if (config == null)
        {
            // No config means shipping discount applies to full shipping total
            eligibleShippingTotal = maxShippingTotal;
        }
        else
        {
            // Check country scope (fail closed for SelectedCountries and ExcludedCountries when shipping country is missing)
            if (config.CountryScope != FreeShippingCountryScope.AllCountries)
            {
                var countryCodes = config.GetCountryCodesList();
                var addressCountry = context.ShippingAddress?.CountryCode;

                if (config.CountryScope == FreeShippingCountryScope.SelectedCountries &&
                    (string.IsNullOrWhiteSpace(addressCountry) ||
                     !countryCodes.Contains(addressCountry, StringComparer.OrdinalIgnoreCase)))
                {
                    return result; // Country missing or not eligible
                }

                if (config.CountryScope == FreeShippingCountryScope.ExcludedCountries &&
                    (string.IsNullOrWhiteSpace(addressCountry) ||
                     countryCodes.Contains(addressCountry, StringComparer.OrdinalIgnoreCase)))
                {
                    return result; // Country missing (fail closed) or excluded
                }
            }

            if (context.ShippingOptions.Count > 0)
            {
                // Group-aware multi-warehouse evaluation: discount only eligible shipping groups instead of all-or-nothing
                var eligibleGroups = GetEligibleShippingOptions(config, context.ShippingOptions);
                eligibleShippingTotal = Math.Min(
                    maxShippingTotal,
                    currencyService.Round(eligibleGroups.Sum(o => Math.Max(0m, o.Cost)), context.CurrencyCode));
            }
            else
            {
                // Legacy aggregate fallback when caller did not supply per-group ShippingOptions
                var allowedOptions = config.GetAllowedShippingOptionIdsList();
                if (allowedOptions.Count > 0)
                {
                    var selectedOptionIds = context.SelectedShippingOptionIds?.Count > 0
                        ? context.SelectedShippingOptionIds
                        : context.SelectedShippingOptionId.HasValue
                            ? [context.SelectedShippingOptionId.Value]
                            : [];

                    if (selectedOptionIds.Count == 0)
                    {
                        return result;
                    }

                    var allowedSet = allowedOptions.ToHashSet();
                    if (selectedOptionIds.Any(selectedId => !allowedSet.Contains(selectedId)))
                    {
                        return result;
                    }
                }

                if (config.ExcludeRatesOverAmount && config.ExcludeRatesOverValue.HasValue)
                {
                    if (maxShippingTotal > config.ExcludeRatesOverValue.Value)
                    {
                        return result; // Rate too high
                    }
                }

                eligibleShippingTotal = maxShippingTotal;
            }
        }

        if (eligibleShippingTotal <= 0m)
        {
            return result;
        }

        // Support 100% Free, Percentage off shipping, and FixedAmount off shipping.
        // Distinguish "no tier matched" (0m) from legacy untiered FreeShipping rows created with default
        // ValueType = FixedAmount (0) and Value <= 0 (treated as 100% free only when untiered and non-percentage).
        var (effectiveValueType, effectiveValue, hasMatchedReward) = ResolveEffectiveRewardValue(discount, context, context.LineItems);
        if (!hasMatchedReward)
        {
            return result;
        }

        decimal shippingDiscount;
        if (effectiveValueType == DiscountValueType.Free)
        {
            shippingDiscount = eligibleShippingTotal;
        }
        else if (effectiveValueType == DiscountValueType.Percentage)
        {
            shippingDiscount = effectiveValue > 0m
                ? currencyService.Round(
                    eligibleShippingTotal * (Math.Clamp(effectiveValue, 0m, 100m) / 100m),
                    context.CurrencyCode)
                : 0m;
        }
        else if (effectiveValueType == DiscountValueType.FixedAmount)
        {
            if (effectiveValue > 0m)
            {
                shippingDiscount = Math.Min(effectiveValue, eligibleShippingTotal);
            }
            else if (discount.Tiers.Count == 0 && discount.Value <= 0m && discount.ValueType != DiscountValueType.Percentage)
            {
                shippingDiscount = eligibleShippingTotal;
            }
            else
            {
                shippingDiscount = 0m;
            }
        }
        else
        {
            shippingDiscount = 0m;
        }

        shippingDiscount = Math.Clamp(shippingDiscount, 0m, maxShippingTotal);
        result.ShippingDiscountAmount = shippingDiscount;
        result.TotalDiscountAmount = shippingDiscount;
        return result;
    }

    private static List<DiscountContextShippingOption> GetEligibleShippingOptions(
        DiscountFreeShippingConfig? config,
        List<DiscountContextShippingOption> shippingOptions)
    {
        if (config == null)
        {
            return shippingOptions.Where(o => o.Cost > 0m).ToList();
        }

        var allowedOptions = config.GetAllowedShippingOptionIdsList();
        var allowedSet = allowedOptions.Count > 0 ? allowedOptions.ToHashSet() : null;

        List<DiscountContextShippingOption> eligible = [];
        foreach (var option in shippingOptions)
        {
            if (option.Cost <= 0m)
            {
                continue;
            }

            if (allowedSet != null && (!option.ShippingOptionId.HasValue || !allowedSet.Contains(option.ShippingOptionId.Value)))
            {
                continue;
            }

            if (config.ExcludeRatesOverAmount &&
                config.ExcludeRatesOverValue.HasValue &&
                option.Cost > config.ExcludeRatesOverValue.Value)
            {
                continue;
            }

            eligible.Add(option);
        }

        return eligible;
    }

    private void ApplyMaxDiscountCap(DiscountCalculationResult result, Discount discount, DiscountContext context)
    {
        if (!result.Success || !discount.MaxDiscountAmount.HasValue || discount.MaxDiscountAmount.Value <= 0m)
        {
            return;
        }

        var currencyCode = context.CurrencyCode;
        var cap = currencyService.Round(discount.MaxDiscountAmount.Value, currencyCode);

        // When ApplyAfterTax is enabled under net pricing (and buyer is not tax-exempt),
        // MaxDiscountAmount caps total gross (after-tax) savings across discounted lines
        // (including BuyXGetY lines whose calculator returns pre-tax equivalents without applying the cap).
        if (discount.ApplyAfterTax && !context.PricesIncludeTax && !context.IsTaxExempt && result.DiscountedLineItems.Count > 0)
        {
            var lineLookup = new Dictionary<Guid, DiscountContextLineItem>();
            foreach (var li in context.LineItems)
            {
                lineLookup.TryAdd(li.LineItemId, li);
            }

            var lineEntries = new List<(DiscountedLineItem Item, decimal GrossSavings, decimal TaxMultiplier)>();
            foreach (var item in result.DiscountedLineItems)
            {
                if (item.TotalDiscount <= 0m)
                {
                    continue;
                }

                var taxMultiplier = lineLookup.TryGetValue(item.LineItemId, out var ctxLine)
                    ? GetTaxMultiplier(ctxLine)
                    : 1m;
                var grossSavings = currencyService.Round(item.TotalDiscount * taxMultiplier, currencyCode);
                lineEntries.Add((item, grossSavings, taxMultiplier));
            }

            var totalGrossSavings = currencyService.Round(lineEntries.Sum(e => e.GrossSavings), currencyCode);
            if (totalGrossSavings <= cap || totalGrossSavings <= 0m)
            {
                return;
            }

            var remainingGrossCap = cap;
            for (var i = 0; i < lineEntries.Count; i++)
            {
                var (item, grossSavings, taxMultiplier) = lineEntries[i];
                var targetGross = i == lineEntries.Count - 1
                    ? Math.Min(grossSavings, remainingGrossCap)
                    : Math.Min(grossSavings, currencyService.Round(cap * (grossSavings / totalGrossSavings), currencyCode));
                targetGross = Math.Max(0m, targetGross);
                remainingGrossCap = Math.Max(0m, currencyService.Round(remainingGrossCap - targetGross, currencyCode));

                var scaledPreTax = Math.Clamp(
                    currencyService.Round(targetGross / taxMultiplier, currencyCode),
                    0m,
                    item.TotalDiscount);

                item.TotalDiscount = scaledPreTax;
                item.DiscountPerUnit = item.DiscountedQuantity > 0
                    ? currencyService.Round(scaledPreTax / item.DiscountedQuantity, currencyCode)
                    : 0m;
                item.DiscountedUnitPrice = Math.Max(0m, item.OriginalUnitPrice - item.DiscountPerUnit);
            }

            result.DiscountedLineItems.RemoveAll(i => i.TotalDiscount <= 0m);
            var cappedSum = currencyService.Round(result.DiscountedLineItems.Sum(i => i.TotalDiscount), currencyCode);
            result.ProductDiscountAmount = cappedSum;
            result.TotalDiscountAmount = cappedSum;
            return;
        }

        if (result.TotalDiscountAmount <= cap)
        {
            return;
        }

        if (result.DiscountedLineItems.Count > 0)
        {
            var originalTotal = result.DiscountedLineItems.Sum(i => Math.Max(0m, i.TotalDiscount));
            if (originalTotal > 0m)
            {
                var positiveItems = result.DiscountedLineItems.Where(i => i.TotalDiscount > 0m).ToList();
                var remainingCap = cap;
                for (var i = 0; i < positiveItems.Count; i++)
                {
                    var item = positiveItems[i];
                    var scaledTotal = i == positiveItems.Count - 1
                        ? Math.Min(item.TotalDiscount, remainingCap)
                        : Math.Min(item.TotalDiscount, currencyService.Round(cap * (item.TotalDiscount / originalTotal), currencyCode));
                    scaledTotal = Math.Max(0m, scaledTotal);
                    remainingCap = Math.Max(0m, currencyService.Round(remainingCap - scaledTotal, currencyCode));

                    item.TotalDiscount = scaledTotal;
                    item.DiscountPerUnit = item.DiscountedQuantity > 0
                        ? currencyService.Round(scaledTotal / item.DiscountedQuantity, currencyCode)
                        : 0m;
                    item.DiscountedUnitPrice = Math.Max(0m, item.OriginalUnitPrice - item.DiscountPerUnit);
                }

                result.DiscountedLineItems.RemoveAll(i => i.TotalDiscount <= 0m);
                var cappedSum = currencyService.Round(result.DiscountedLineItems.Sum(i => i.TotalDiscount), currencyCode);
                result.ProductDiscountAmount = cappedSum;
                result.TotalDiscountAmount = cappedSum;
                return;
            }
        }

        if (result.OrderDiscountAmount > 0m)
        {
            result.OrderDiscountAmount = cap;
        }
        else if (result.ShippingDiscountAmount > 0m)
        {
            result.ShippingDiscountAmount = cap;
        }
        else if (result.PaymentFeeDiscountAmount > 0m)
        {
            result.PaymentFeeDiscountAmount = cap;
        }

        result.TotalDiscountAmount = cap;
    }

    private bool CanCombineWithOthers(Discount discount)
    {
        return discount.CanCombineWithProductDiscounts ||
               discount.CanCombineWithOrderDiscounts ||
               discount.CanCombineWithShippingDiscounts;
    }

    /// <inheritdoc />
    public List<Discount> FilterCombinableDiscounts(List<Discount> discounts)
    {
        if (discounts.Count <= 1)
        {
            return discounts;
        }

        // Sort by priority (lower number = higher priority), with deterministic tie-breaking
        var sortedDiscounts = discounts
            .OrderBy(d => d.Priority)
            .ThenBy(d => d.DateCreated)
            .ThenBy(d => d.Id)
            .ToList();

        List<Discount> result = [];
        foreach (var discount in sortedDiscounts)
        {
            if (result.Count == 0)
            {
                result.Add(discount);
                continue;
            }

            // Check if this discount can combine with all already selected discounts
            var canCombineWithAll = result.All(existing => CanCombine(existing, discount));
            if (canCombineWithAll)
            {
                result.Add(discount);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<Discount>> SelectCombinableDiscountsAsync(
        List<Discount> discounts,
        DiscountContext context,
        CancellationToken ct = default)
    {
        if (discounts.Count <= 1 || context.SelectionMode != DiscountSelectionMode.BestDiscountWins)
        {
            return FilterCombinableDiscounts(discounts);
        }

        var sorted = discounts
            .OrderBy(d => d.Priority)
            .ThenBy(d => d.DateCreated)
            .ThenBy(d => d.Id)
            .ToList();

        var hasNonMonotonicCandidate = sorted.Any(d =>
            d.RequirementType != DiscountRequirementType.None ||
            d.Category == DiscountCategory.BuyXGetY ||
            d.Tiers.Count > 0 ||
            d.MaxDiscountAmount is > 0m ||
            d.RuleTree != null);

        // Fast path: only skip search when all candidates are mutually combinable AND none have
        // thresholds, tiers, BOGO spend triggers, caps, or rule trees where a prior discount can
        // reduce the subtotal below a later discount's threshold or cap.
        var allCombinable = true;
        for (var i = 0; i < sorted.Count && allCombinable; i++)
        {
            for (var j = i + 1; j < sorted.Count; j++)
            {
                if (!CanCombine(sorted[i], sorted[j]))
                {
                    allCombinable = false;
                    break;
                }
            }
        }

        if (allCombinable && !hasNonMonotonicCandidate)
        {
            return sorted;
        }

        // Bound combinatorial search cleanly for very large discount sets
        const int maxSearchCandidates = 12;
        const int maxEvaluatedSubsets = 512;

        List<Discount> candidates;
        if (sorted.Count > maxSearchCandidates)
        {
            var scored = new List<(Discount Discount, decimal StandaloneSavings)>(sorted.Count);
            foreach (var d in sorted)
            {
                var calc = await CalculateAsync(d, context, ct);
                scored.Add((d, calc.Success ? calc.TotalDiscountAmount : 0m));
            }

            candidates = scored
                .OrderByDescending(x => x.StandaloneSavings)
                .ThenBy(x => x.Discount.Priority)
                .ThenBy(x => x.Discount.DateCreated)
                .ThenBy(x => x.Discount.Id)
                .Take(maxSearchCandidates)
                .Select(x => x.Discount)
                .OrderBy(d => d.Priority)
                .ThenBy(d => d.DateCreated)
                .ThenBy(d => d.Id)
                .ToList();
        }
        else
        {
            candidates = sorted;
        }

        var candidateCount = candidates.Count;
        var compatMasks = new int[candidateCount];
        for (var i = 0; i < candidateCount; i++)
        {
            for (var j = i + 1; j < candidateCount; j++)
            {
                if (CanCombine(candidates[i], candidates[j]))
                {
                    compatMasks[i] |= 1 << j;
                    compatMasks[j] |= 1 << i;
                }
            }
        }

        // Collect maximal cliques first (plus single-blocker drops when non-monotonic rules exist),
        // then fill remaining subset budget via BFS over ALL valid combinable subsets by cardinality
        // so optimal proper subsets (e.g. [B, C] or [B]) are evaluated alongside maximal cliques.
        var subsetMasks = new HashSet<int>();
        const int maxMaximalCliques = 128;
        const int maxVisitedNodes = 2048;
        var visitedNodes = 0;
        var maximalMasks = new List<int>();
        CollectMaximalCombinableMasks(candidateCount, compatMasks, 0, 0, maximalMasks, maxMaximalCliques, ref visitedNodes, maxVisitedNodes);

        foreach (var mask in maximalMasks)
        {
            if (subsetMasks.Count >= maxEvaluatedSubsets)
            {
                break;
            }

            subsetMasks.Add(mask);
            if (hasNonMonotonicCandidate)
            {
                for (var bit = 0; bit < candidateCount && subsetMasks.Count < maxEvaluatedSubsets; bit++)
                {
                    if ((mask & (1 << bit)) != 0)
                    {
                        var withoutOne = mask ^ (1 << bit);
                        if (withoutOne != 0)
                        {
                            subsetMasks.Add(withoutOne);
                        }
                    }
                }
            }
        }

        var bfsQueue = new Queue<(int Mask, int NextIndex)>();
        bfsQueue.Enqueue((0, 0));
        while (bfsQueue.Count > 0 && subsetMasks.Count < maxEvaluatedSubsets)
        {
            var (currentMask, nextIdx) = bfsQueue.Dequeue();
            for (var i = nextIdx; i < candidateCount && subsetMasks.Count < maxEvaluatedSubsets; i++)
            {
                if ((currentMask & compatMasks[i]) == currentMask)
                {
                    var nextMask = currentMask | (1 << i);
                    subsetMasks.Add(nextMask);
                    if (i + 1 < candidateCount)
                    {
                        bfsQueue.Enqueue((nextMask, i + 1));
                    }
                }
            }
        }

        var candidateSubsets = new List<List<Discount>>(subsetMasks.Count + 1);
        foreach (var mask in subsetMasks.OrderBy(m => BitOperations.PopCount((uint)m)).ThenBy(m => m))
        {
            var subset = new List<Discount>(BitOperations.PopCount((uint)mask));
            for (var i = 0; i < candidateCount; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    subset.Add(candidates[i]);
                }
            }

            if (subset.Count > 0)
            {
                candidateSubsets.Add(subset);
            }
        }

        // Always include the priority-greedy baseline so BestDiscountWins never underperforms Priority mode
        var greedyBaseline = FilterCombinableDiscounts(sorted);
        candidateSubsets.Add(greedyBaseline);

        List<Discount> bestSubset = greedyBaseline;
        decimal bestSavings = -1m;
        int bestCodeCount = -1;
        int bestMinPriority = int.MaxValue;

        foreach (var subset in candidateSubsets)
        {
            if (subset.Count == 0)
            {
                continue;
            }

            var evaluated = await ApplySelectedDiscountsCoreAsync(subset, context, ct);
            var savings = evaluated.TotalDiscountAmount;
            var appliedIds = evaluated.AppliedDiscounts.Select(a => a.DiscountId).ToHashSet();
            var effectiveSubset = subset.Where(d => appliedIds.Contains(d.Id)).ToList();
            if (effectiveSubset.Count == 0)
            {
                effectiveSubset = subset;
            }

            var codeCount = effectiveSubset.Count(d => d.Method == DiscountMethod.Code);
            var minPriority = effectiveSubset.Min(d => d.Priority);

            var isBetter = savings > bestSavings ||
                (savings == bestSavings && codeCount > bestCodeCount) ||
                (savings == bestSavings && codeCount == bestCodeCount && minPriority < bestMinPriority);

            if (isBetter)
            {
                bestSavings = savings;
                bestCodeCount = codeCount;
                bestMinPriority = minPriority;
                bestSubset = subset;
            }
        }

        return bestSubset;
    }

    private static void CollectMaximalCombinableMasks(
        int candidateCount,
        int[] compatMasks,
        int startIndex,
        int currentMask,
        List<int> results,
        int maxResults,
        ref int visitedNodes,
        int maxVisitedNodes)
    {
        if (results.Count >= maxResults || visitedNodes >= maxVisitedNodes)
        {
            return;
        }

        visitedNodes++;

        var extended = false;
        for (var i = startIndex; i < candidateCount; i++)
        {
            if ((currentMask & compatMasks[i]) == currentMask)
            {
                extended = true;
                CollectMaximalCombinableMasks(
                    candidateCount,
                    compatMasks,
                    i + 1,
                    currentMask | (1 << i),
                    results,
                    maxResults,
                    ref visitedNodes,
                    maxVisitedNodes);
                if (results.Count >= maxResults || visitedNodes >= maxVisitedNodes)
                {
                    return;
                }
            }
        }

        if (!extended && currentMask != 0)
        {
            var canStillAddEarlier = false;
            for (var i = 0; i < startIndex; i++)
            {
                if ((currentMask & (1 << i)) == 0 && (currentMask & compatMasks[i]) == currentMask)
                {
                    canStillAddEarlier = true;
                    break;
                }
            }

            if (!canStillAddEarlier)
            {
                results.Add(currentMask);
            }
        }
    }

    private decimal ConvertAfterTaxToPreTaxDiscount(
        decimal afterTaxDiscount,
        IReadOnlyList<DiscountContextLineItem> items,
        string currencyCode)
    {
        if (afterTaxDiscount <= 0 || items.Count == 0)
        {
            return 0m;
        }

        var totalAfterTax = currencyService.Round(items.Sum(GetLineTotalIncludingTax), currencyCode);
        if (totalAfterTax <= 0)
        {
            return 0m;
        }

        var remainingAfterTax = afterTaxDiscount;
        var preTaxDiscount = 0m;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var lineAfterTax = currencyService.Round(GetLineTotalIncludingTax(item), currencyCode);
            if (lineAfterTax <= 0)
            {
                continue;
            }

            var lineAfterTaxDiscount = i == items.Count - 1
                ? remainingAfterTax
                : currencyService.Round(afterTaxDiscount * (lineAfterTax / totalAfterTax), currencyCode);

            lineAfterTaxDiscount = Math.Min(lineAfterTaxDiscount, lineAfterTax);
            remainingAfterTax = Math.Max(0, remainingAfterTax - lineAfterTaxDiscount);

            var linePreTaxDiscount = currencyService.Round(
                lineAfterTaxDiscount / GetTaxMultiplier(item),
                currencyCode);

            var linePreTaxCap = Math.Max(0, item.LineTotal);
            preTaxDiscount += Math.Min(linePreTaxDiscount, linePreTaxCap);
        }

        return currencyService.Round(preTaxDiscount, currencyCode);
    }

    private static decimal GetLineTotalIncludingTax(DiscountContextLineItem item)
    {
        var lineTotal = Math.Max(0, item.LineTotal);
        return item.IsTaxable && item.TaxRate > 0
            ? lineTotal * (1 + (item.TaxRate / 100m))
            : lineTotal;
    }

    private static decimal GetTaxMultiplier(DiscountContextLineItem item)
    {
        return item.IsTaxable && item.TaxRate > 0
            ? 1 + (item.TaxRate / 100m)
            : 1m;
    }
}
