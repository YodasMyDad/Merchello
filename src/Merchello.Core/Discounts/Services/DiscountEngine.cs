using System.Globalization;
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
                return Task.FromResult(CalculatePaymentFeeReward(discount, effectiveContext));
            }

            var result = discount.Category switch
            {
                DiscountCategory.AmountOffProducts => CalculateAmountOffProducts(discount, effectiveContext),
                DiscountCategory.BuyXGetY => CalculateBuyXGetY(discount, effectiveContext),
                DiscountCategory.AmountOffOrder => CalculateAmountOffOrder(discount, effectiveContext),
                DiscountCategory.FreeShipping => CalculateFreeShipping(discount, effectiveContext),
                _ => DiscountCalculationResult.Failed($"Unknown discount category: {discount.Category}")
            };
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
        var result = new ApplyDiscountsResult { Success = true };
        var allDiscountedItems = new Dictionary<Guid, DiscountedLineItem>();

        // Filter and sort by combination rules (FilterCombinableDiscounts handles sorting)
        var validDiscounts = FilterCombinableDiscounts(discounts);

        // Track running subtotal, remaining shipping total, remaining payment fee, and remaining line totals without mutating caller's context
        var runningSubTotal = Math.Max(0m, context.SubTotal);
        var remainingShippingTotal = Math.Max(0m, context.ShippingTotal);
        var remainingPaymentFeeTotal = Math.Max(0m, context.PaymentFeeTotal);
        var originalLineById = context.LineItems.ToDictionary(li => li.LineItemId);
        var remainingLineTotals = context.LineItems.ToDictionary(
            li => li.LineItemId,
            li => Math.Max(0m, li.LineTotal));

        foreach (var discount in validDiscounts)
        {
            var workingContext = CreateWorkingContext(
                context,
                runningSubTotal,
                remainingShippingTotal,
                remainingPaymentFeeTotal,
                remainingLineTotals,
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

    private DiscountContext CreateWorkingContext(
        DiscountContext source,
        decimal runningSubTotal,
        decimal remainingShippingTotal,
        decimal remainingPaymentFeeTotal,
        Dictionary<Guid, decimal> remainingLineTotals,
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
                ExtendedData = li.ExtendedData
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
            AppliedDiscountIds = source.AppliedDiscountIds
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
            AppliedDiscountIds = source.AppliedDiscountIds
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

        var (effectiveValueType, effectiveValue) = ResolveEffectiveRewardValue(discount, context, matchingItems);
        if (effectiveValueType != DiscountValueType.Free && effectiveValue <= 0m)
        {
            return result;
        }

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

            decimal discountPerUnit;
            decimal totalDiscount;
            if (discount.ApplyAfterTax && !context.PricesIncludeTax && !context.IsTaxExempt)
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
                var lineCap = currencyService.Round(item.UnitPrice * item.Quantity, context.CurrencyCode);
                totalDiscount = Math.Clamp(
                    currencyService.Round(totalDiscountIncludingTax / taxMultiplier, context.CurrencyCode),
                    0m,
                    lineCap);
                discountPerUnit = item.Quantity > 0
                    ? Math.Clamp(currencyService.Round(totalDiscount / item.Quantity, context.CurrencyCode), 0m, item.UnitPrice)
                    : 0m;
            }
            else if (effectiveValueType == Accounting.Models.DiscountValueType.Percentage)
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

        var (effectiveValueType, effectiveValue) = ResolveEffectiveRewardValue(discount, context, context.LineItems);
        if (effectiveValueType != DiscountValueType.Free && effectiveValue <= 0m)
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

        var (effectiveValueType, effectiveValue) = ResolveEffectiveRewardValue(discount, context, context.LineItems);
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

    private (DiscountValueType ValueType, decimal Value) ResolveEffectiveRewardValue(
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
                ? (matchedTier.ValueType, matchedTier.Value)
                : (discount.ValueType, 0m);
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
                        var val = !string.IsNullOrWhiteSpace(context.CurrencyCode) &&
                                  !string.Equals(context.PresentmentCurrencyCode, context.CurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                  context.PresentmentToStoreRate > 0m
                            ? currencyService.Round(presentmentMatch.Value * context.PresentmentToStoreRate, context.CurrencyCode)
                            : presentmentMatch.Value;
                        return (DiscountValueType.FixedAmount, val);
                    }
                }

                if (!string.IsNullOrWhiteSpace(context.CurrencyCode))
                {
                    var match = currencyValues.FirstOrDefault(kvp =>
                        string.Equals(kvp.Key, context.CurrencyCode, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Key))
                    {
                        return (DiscountValueType.FixedAmount, match.Value);
                    }
                }
            }
        }

        return (discount.ValueType, discount.Value);
    }

    private DiscountCalculationResult CalculateFreeShipping(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        var config = discount.FreeShippingConfig;
        if (config == null)
        {
            // No config means free shipping applies to all
            result.ShippingDiscountAmount = context.ShippingTotal;
            result.TotalDiscountAmount = context.ShippingTotal;
            return result;
        }

        // Check country scope (fail closed for SelectedCountries when shipping country is missing)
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

        // Check if selected shipping options are allowed (all selected groups must be allowed;
        // fail closed when allowed options are configured and no matching flat-rate option is selected).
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

        // Check rate exclusion
        if (config.ExcludeRatesOverAmount && config.ExcludeRatesOverValue.HasValue)
        {
            if (context.ShippingTotal > config.ExcludeRatesOverValue.Value)
            {
                return result; // Rate too high
            }
        }

        result.ShippingDiscountAmount = context.ShippingTotal;
        result.TotalDiscountAmount = context.ShippingTotal;
        return result;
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
