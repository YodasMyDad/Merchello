using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Recalculates the discounts already on an invoice after its lines were edited. The preview and the saved edit both use
/// this, so they always agree.
/// </summary>
public partial class InvoiceEditService
{
    private const string PromotionalValueTypeKey = "PromotionalDiscountValueType";

    /// <summary>
    /// Gives every discount the amount the edited lines earn. A discount typed by staff keeps what was typed. A promotion
    /// is worked out from its rule; when that rule was changed or deleted since the order, the amount follows the lines.
    /// When no line was added, removed or changed in quantity, only a percentage on the whole order is worked out again,
    /// because older versions left gift cards out of the amount on its line.
    /// </summary>
    private async Task<EditedDiscountResult> RecalculateDiscountsAsync(
        Invoice invoice,
        IReadOnlyCollection<Order> orders,
        InvoiceDiscountSnapshot before,
        IReadOnlyList<EditedDiscountLine> linesAfter,
        IReadOnlyCollection<LineItem> discountsAfter,
        string effectiveStoreCurrency,
        DiscountSelectionMode selectionMode,
        Dictionary<Guid, Product> products,
        Dictionary<Guid, Guid?> warehouseSuppliers,
        CancellationToken cancellationToken)
    {
        var result = new EditedDiscountResult();
        var quantitiesBefore = before.Lines.ToDictionary(l => l.Line.Id, l => l.Quantity);
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var keptDiscounts = discountsAfter.Where(d => before.Discounts.Any(b => b.Id == d.Id)).ToList();
        foreach (var discount in keptDiscounts.Where(d => !IsPromotion(d)))
        {
            UpdateTypedDiscount(invoice, before, linesAfter, quantitiesBefore, discount, currencyCode);
        }

        if (linesAfter.Count == quantitiesBefore.Count &&
            linesAfter.All(l => quantitiesBefore.TryGetValue(l.Line.Id, out var quantity) && quantity == l.Quantity))
        {
            return result;
        }

        var promotions = before.Discounts
            .Where(IsPromotion)
            .GroupBy(d => TryGetLineItemDiscountId(d) ?? d.Id)
            .Select(g => new EditedPromotion(g.Key, g.ToList(), keptDiscounts.Where(d => g.Any(b => b.Id == d.Id)).ToList()))
            .ToList();
        promotions.RemoveAll(p => p.WasTakenOffByStaff(linesAfter, IsDiscountLinkedToLineItem));
        if (promotions.Count == 0)
        {
            return result;
        }

        var rules = discountEngine != null && discountService != null
            ? (await discountService.GetByIdsAsync(promotions.Select(p => p.Id).ToList(), cancellationToken)).ToDictionary(d => d.Id)
            : [];
        foreach (var promotion in promotions)
        {
            promotion.Rule = rules.GetValueOrDefault(promotion.Id);
        }

        promotions = promotions
            .OrderBy(p => p.Rule == null)
            .ThenBy(p => p.Rule?.Priority)
            .ThenBy(p => p.Rule?.DateCreated)
            .ThenBy(p => p.Id)
            .ToList();

        DiscountContext BuildContext(IReadOnlyList<EditedDiscountLine> lines, bool pricesIncludeTax) => BuildDiscountContext(
            invoice,
            orders,
            lines,
            pricesIncludeTax,
            SumOrder(before, lines, pricesIncludeTax, currencyCode),
            orders.Sum(o => o.ShippingCost),
            [],
            effectiveStoreCurrency,
            selectionMode,
            products,
            warehouseSuppliers);

        var contextBefore = BuildContext(before.Lines, before.PricesIncludeTax);
        var contextAfter = BuildContext(linesAfter, invoice.PricesIncludeTax);

        foreach (var promotion in promotions.Where(p =>
                     p.Rule != null &&
                     DiscountMinimum.IsMet(p.Rule, contextBefore) &&
                     !DiscountMinimum.IsMet(p.Rule, contextAfter)))
        {
            promotion.MissesMinimum = true;
            result.Warnings.Add($"Discount '{promotion.Name}' was removed: the order is now below its minimum.");
        }

        // Checkout gives promotions after other discounts, but staff may have typed theirs afterwards.
        var others = before.Discounts.Where(d => !IsPromotion(d) && !d.IsShippingDiscount() && !d.IsPaymentFeeDiscount()).ToList();
        var othersFirst = false;
        await MatchRulesAsync(othersFirst);
        if (others.Count > 0 && promotions.Any(p => !p.IsMatched))
        {
            var matched = promotions.Count(p => p.IsMatched);
            othersFirst = true;
            await MatchRulesAsync(othersFirst);
            if (promotions.Count(p => p.IsMatched) <= matched)
            {
                othersFirst = false;
                await MatchRulesAsync(othersFirst);
            }
        }

        var remainingAfter = RemainingDiscountable.From(contextAfter);
        if (othersFirst)
        {
            foreach (var other in keptDiscounts.Where(d => others.Any(o => o.Id == d.Id)))
            {
                Deduct(remainingAfter, linesAfter, other, Math.Abs(other.Amount), invoice.PricesIncludeTax);
            }
        }

        foreach (var promotion in promotions)
        {
            var worthBefore = promotion.After.Sum(d => Math.Abs(d.Amount));
            if (promotion.MissesMinimum)
            {
                result.Removed.AddRange(promotion.After);
            }
            else if (promotion.After.Concat(promotion.Before).Any(d => d.IsShippingDiscount() || d.IsPaymentFeeDiscount()))
            {
                continue;
            }
            else if (promotion.IsMatched)
            {
                var earned = await CalculateEarnedAsync(promotion.Rule!, contextAfter, remainingAfter, linesAfter, invoice.PricesIncludeTax);
                ApplyEarned(promotion, earned);
            }
            else
            {
                ScaleWithLines(promotion);
            }

            var current = promotion.After.Except(result.Removed).Concat(result.Added.Where(a => promotion.Added.Contains(a))).ToList();
            var worth = current.Sum(d => Math.Abs(d.Amount));
            if (worth == worthBefore && promotion.Added.Count == 0)
            {
                continue;
            }

            result.Changes.Add(
                $"Recalculated discount '{promotion.Name}' from {currencyService.FormatAmount(promotion.Before.Sum(d => before.GetAmount(d.Id)), currencyCode)} to {currencyService.FormatAmount(worth, currencyCode)}");
            result.UsageAmounts[promotion.Id] = current.Sum(d => ToStoreWorth(d));
        }

        return result;

        async Task MatchRulesAsync(bool deductOthers)
        {
            var remaining = RemainingDiscountable.From(contextBefore);
            if (deductOthers)
            {
                foreach (var other in others)
                {
                    Deduct(remaining, before.Lines, other, before.GetAmount(other.Id), before.PricesIncludeTax);
                }
            }

            foreach (var promotion in promotions)
            {
                promotion.IsMatched = false;
                if (promotion.Rule != null)
                {
                    var untouched = remaining.Copy();
                    var earned = await CalculateEarnedAsync(promotion.Rule, contextBefore, remaining, before.Lines, before.PricesIncludeTax);
                    if (Matches(promotion, earned))
                    {
                        promotion.IsMatched = true;
                        promotion.EarnedBefore = earned;
                        continue;
                    }

                    remaining = untouched;
                }

                foreach (var discount in promotion.Before)
                {
                    Deduct(remaining, before.Lines, discount, before.GetAmount(discount.Id), before.PricesIncludeTax);
                }
            }
        }

        bool Matches(EditedPromotion promotion, EarnedDiscount earned)
        {
            if (promotion.Before.Count == 1 && !IsLinkedToLine(promotion.Before[0]))
            {
                return earned.Lines.Count == 0 && IsClose(before.GetAmount(promotion.Before[0].Id), earned.WholeOrder);
            }

            return earned.WholeOrder == 0m && promotion.Before.All(d =>
                FindLine(d, before.Lines) is { } line &&
                promotion.Before.Count(other => IsDiscountLinkedToLineItem(other, line.Line)) == 1 &&
                IsClose(before.GetAmount(d.Id), earned.Lines.GetValueOrDefault(line.Line.Id)));
        }

        // Prices were rounded when the order was placed in another currency, so allow a small difference.
        bool IsClose(decimal stored, decimal calculated) =>
            Math.Abs(stored - calculated) <= Math.Max(2m * SmallestUnit(), stored * 0.005m);

        decimal SmallestUnit() => currencyService.Round(0.01m, currencyCode) == 0m ? 1m : 0.01m;

        void ApplyEarned(EditedPromotion promotion, EarnedDiscount earned)
        {
            if (!IsLinkedToLine(promotion.Before[0]))
            {
                if (earned.WholeOrder != promotion.EarnedBefore.WholeOrder)
                {
                    SetAmount(promotion.After[0], earned.WholeOrder);
                }

                return;
            }

            foreach (var line in linesAfter)
            {
                var worth = earned.Lines.GetValueOrDefault(line.Line.Id);
                var earnedBefore = promotion.EarnedBefore.Lines.GetValueOrDefault(line.Line.Id);
                var existing = promotion.After.FirstOrDefault(d => IsDiscountLinkedToLineItem(d, line.Line));
                if (existing != null)
                {
                    // Mixing prices with and without tax can move an untouched line by a penny: leave it alone.
                    var isSameLine = quantitiesBefore.GetValueOrDefault(line.Line.Id) == line.Quantity;
                    if (isSameLine ? Math.Abs(worth - earnedBefore) > SmallestUnit() : worth != earnedBefore)
                    {
                        SetAmount(existing, worth);
                    }
                }
                else if (worth > 0m && earnedBefore == 0m)
                {
                    var added = AddPromotionLine(promotion, line, worth);
                    promotion.Added.Add(added);
                    result.Added.Add(added);
                }
            }
        }

        void ScaleWithLines(EditedPromotion promotion)
        {
            var totalBefore = SumOrder(before, before.Lines, before.PricesIncludeTax, currencyCode);
            var totalAfter = SumOrder(before, linesAfter, invoice.PricesIncludeTax, currencyCode);
            foreach (var discount in promotion.After)
            {
                var stored = before.GetAmount(discount.Id);
                if (!IsLinkedToLine(discount))
                {
                    if (IsShareOfOrder(discount))
                    {
                        SetAmount(discount, totalBefore > 0m ? stored * (totalAfter / totalBefore) : stored);
                    }
                    else if (Math.Abs(discount.Amount) > totalAfter)
                    {
                        SetAmount(discount, totalAfter);
                    }

                    Deduct(remainingAfter, linesAfter, discount, Math.Abs(discount.Amount), invoice.PricesIncludeTax);
                    continue;
                }

                if (FindLine(discount, linesAfter) is not { } line)
                {
                    continue;
                }

                var quantityBefore = quantitiesBefore.GetValueOrDefault(line.Line.Id);
                if (quantityBefore > 0 && quantityBefore != line.Quantity)
                {
                    SetAmount(discount, Math.Min(stored * line.Quantity / quantityBefore, line.Line.Amount * line.Quantity));
                }

                Deduct(remainingAfter, linesAfter, discount, Math.Abs(discount.Amount), invoice.PricesIncludeTax);
            }
        }

        void SetAmount(LineItem discount, decimal amount)
        {
            var rounded = currencyService.Round(amount, currencyCode);
            if (rounded <= 0m)
            {
                result.Removed.Add(discount);
                return;
            }

            SetFixedDiscountAmount(discount, rounded);
        }

        LineItem AddPromotionLine(EditedPromotion promotion, EditedDiscountLine line, decimal worth)
        {
            var template = promotion.Before[0];
            var added = lineItemFactory.CreateDiscountLineItem(
                name: template.Name ?? promotion.Name,
                sku: $"PROMO-{promotion.Id}-{line.Line.Id:N}",
                amount: -worth,
                dependantLineItemSku: line.Line.Sku,
                orderId: line.Line.OrderId,
                extendedData: new Dictionary<string, object>(template.ExtendedData));
            added.SetParentLineItemId(line.Line.Id);
            SetFixedDiscountAmount(added, worth);
            return added;
        }

        decimal ToStoreWorth(LineItem discount)
        {
            var amount = Math.Abs(discount.Amount);
            var line = FindLine(discount, linesAfter);
            var storeCurrency = contextAfter.CurrencyCode;
            var storeAmount = ConvertPresentmentToStoreCurrency(invoice, amount, storeCurrency);
            return line == null
                ? storeAmount
                : currencyService.Round(line.Line.ToContainerAmount(storeAmount, invoice.PricesIncludeTax), storeCurrency);
        }

        void Deduct(RemainingDiscountable remaining, IReadOnlyList<EditedDiscountLine> lines, LineItem discount, decimal amount, bool pricesIncludeTax)
        {
            var storeAmount = ConvertPresentmentToStoreCurrency(invoice, amount, contextAfter.CurrencyCode);
            if (FindLine(discount, lines) is { } line)
            {
                remaining.DeductFromLine(line.Line.Id, line.Line.ToContainerAmount(storeAmount, pricesIncludeTax));
            }
            else if (!IsLinkedToLine(discount))
            {
                remaining.DeductFromOrder(storeAmount);
            }
        }

        async Task<EarnedDiscount> CalculateEarnedAsync(
            Discount rule,
            DiscountContext context,
            RemainingDiscountable remaining,
            IReadOnlyList<EditedDiscountLine> lines,
            bool pricesIncludeTax)
        {
            var storeCurrency = context.CurrencyCode;
            var workingContext = BuildWorkingDiscountContext(
                context, remaining.SubTotal, remaining.Shipping, remaining.Lines, rule.Category, storeCurrency);
            var calculation = await discountEngine!.CalculateAsync(rule, workingContext, cancellationToken);
            if (!calculation.Success || calculation.TotalDiscountAmount <= 0m)
            {
                return EarnedDiscount.None;
            }

            var subTotal = remaining.SubTotal;
            var shipping = remaining.Shipping;
            var capped = CapCalculationToRemaining(rule, calculation, remaining.Lines, ref subTotal, ref shipping, storeCurrency);
            remaining.SubTotal = subTotal;
            remaining.Shipping = shipping;
            if (capped == null)
            {
                return EarnedDiscount.None;
            }

            decimal ToInvoiceCurrency(decimal storeAmount) => ConvertStoreToPresentmentCurrency(
                invoice, currencyService.Round(storeAmount, storeCurrency), currencyCode, effectiveStoreCurrency);

            if (capped.DiscountedLineItems.Count == 0)
            {
                return new EarnedDiscount(ToInvoiceCurrency(capped.TotalDiscountAmount), []);
            }

            var linesById = lines.ToDictionary(l => l.Line.Id, l => l.Line);
            return new EarnedDiscount(0m, capped.DiscountedLineItems.ToDictionary(
                item => item.LineItemId,
                item => linesById[item.LineItemId].FromContainerAmount(
                    ToInvoiceCurrency(item.TotalDiscount), pricesIncludeTax, currencyService, currencyCode)));
        }
    }

    /// <summary>
    /// Brings a discount typed by staff in line with the edited lines: an amount per unit counts for the new quantity, and
    /// a percentage shows its new worth. An amount typed for the whole order or line stays as it is.
    /// </summary>
    private void UpdateTypedDiscount(
        Invoice invoice,
        InvoiceDiscountSnapshot before,
        IReadOnlyList<EditedDiscountLine> linesAfter,
        Dictionary<Guid, int> quantitiesBefore,
        LineItem discount,
        string currencyCode)
    {
        if (discount.IsShippingDiscount() || discount.IsPaymentFeeDiscount() || discount.IsNonTaxReducingDiscount())
        {
            return;
        }

        var valueType = ReadDiscountText(discount, Constants.ExtendedDataKeys.DiscountValueType);
        var isPercentage = string.Equals(valueType, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase);
        var isFree = string.Equals(valueType, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase);
        if (!IsLinkedToLine(discount))
        {
            if (isPercentage || isFree)
            {
                var subTotal = SumOrder(before, linesAfter, invoice.PricesIncludeTax, currencyCode);
                SetWorth(EstimateProposedOrderDiscountAmount(discount, subTotal, currencyCode));
            }

            return;
        }

        if (FindLine(discount, linesAfter) is not { } line ||
            !quantitiesBefore.TryGetValue(line.Line.Id, out var quantityBefore) ||
            quantityBefore == line.Quantity)
        {
            return;
        }

        var lineTotal = currencyService.Round(line.Line.Amount * line.Quantity, currencyCode);
        if (isPercentage || isFree)
        {
            SetWorth(EstimateLinkedDiscountForPreview(discount, lineTotal, currencyCode));
        }
        else if (decimal.TryParse(
                     ReadDiscountText(discount, Constants.ExtendedDataKeys.DiscountValue),
                     NumberStyles.Number,
                     CultureInfo.InvariantCulture,
                     out var perUnit) &&
                 IsPerUnit(perUnit))
        {
            SetWorth(Math.Min(currencyService.Round(perUnit * line.Quantity, currencyCode), lineTotal));
        }

        return;

        void SetWorth(decimal worth)
        {
            if (worth == Math.Abs(discount.Amount))
            {
                return;
            }

            discount.Amount = -worth;
            discount.AmountInStoreCurrency = null;
        }

        // Only the edit screen stores an amount per unit; checkout stores the amount for the whole line.
        bool IsPerUnit(decimal value)
        {
            var totalBefore = currencyService.Round(line.Line.Amount * quantityBefore, currencyCode);
            var worthPerUnit = Math.Min(currencyService.Round(value * quantityBefore, currencyCode), totalBefore);
            return before.GetAmount(discount.Id) == worthPerUnit &&
                   (quantityBefore > 1 || string.Equals(discount.Sku, $"DISCOUNT-{line.Line.Sku}", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// What a discount that staff add to the whole order is worth. The preview and the saved edit both use this.
    /// </summary>
    /// <param name="subTotal">The lines in the terms of the invoice, each rounded, as the totals count them.</param>
    private decimal CalculateNewOrderDiscount(LineItemDiscountDto discount, decimal subTotal, string currencyCode) => discount.Type switch
    {
        DiscountValueType.Percentage => currencyService.Round(subTotal * (discount.Value / 100m), currencyCode),
        DiscountValueType.Free => currencyService.Round(subTotal, currencyCode),
        _ => currencyService.Round(discount.Value, currencyCode)
    };

    private static void SetFixedDiscountAmount(LineItem discount, decimal amount)
    {
        discount.Amount = -amount;
        discount.AmountInStoreCurrency = null;
        discount.SettleRestatedDiscount();
        discount.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = amount.ToString(CultureInfo.InvariantCulture);
    }

    private static bool HasPromotions(IEnumerable<Order> orders) =>
        orders.SelectMany(o => o.LineItems ?? []).Any(li => li.LineItemType == LineItemType.Discount && IsPromotion(li));

    private static List<EditedDiscountLine> GetEditedDiscountLines(IEnumerable<Order> orders, InvoiceDiscountSnapshot before)
    {
        var storePrices = before.Lines.ToDictionary(l => l.Line.Id, l => l.StoreUnitPrice);
        return orders
            .SelectMany(o => (o.LineItems ?? [])
                .Where(LineItemTaxBasisExtensions.IsPricedLine)
                .Select(li => new EditedDiscountLine(li, li.Quantity, o.WarehouseId, storePrices.GetValueOrDefault(li.Id))))
            .ToList();
    }

    /// <param name="orders">The orders as they are stored.</param>
    /// <param name="discountsAfter">The discounts that stay, with their new amounts.</param>
    private List<DiscountPreviewDto> PreviewDiscounts(IEnumerable<Order> orders, IReadOnlyCollection<LineItem> discountsAfter, ShownLinePrices prices) =>
        orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(stored =>
            {
                var after = discountsAfter.FirstOrDefault(d => d.Id == stored.Id);
                var discount = after != null ? MapDiscountLineItem(after) : null;
                var shownAmount = after != null ? Math.Abs(prices.DiscountAmount(after, after.Amount)) : 0m;
                return new DiscountPreviewDto
                {
                    Id = stored.Id,
                    Amount = discount?.Amount ?? 0m,
                    Value = discount?.Value ?? 0m,
                    ShownAmount = shownAmount,
                    ShownValue = discount is { Type: DiscountValueType.FixedAmount, Amount: > 0m }
                        ? currencyService.Round(discount.Value * (shownAmount / discount.Amount), prices.CurrencyCode)
                        : discount?.Value ?? 0m,
                    IsRemoved = discount == null
                };
            })
            .ToList();

    private static LineItem CloneExistingDiscount(LineItem discount)
    {
        var clone = LineItemFactory.CloneDiscountForPreview(discount);
        clone.AmountInStoreCurrency = discount.AmountInStoreCurrency;
        return clone;
    }

    private async Task<(Dictionary<Guid, Product> Products, Dictionary<Guid, Guid?> WarehouseSuppliers)> LoadDiscountDataAsync(
        IReadOnlyCollection<EditedDiscountLine> lines,
        CancellationToken cancellationToken)
    {
        var productIds = lines.Where(l => l.Line.ProductId.HasValue).Select(l => l.Line.ProductId!.Value).Distinct().ToList();
        var warehouseIds = lines
            .Where(l => l.WarehouseId.HasValue && l.WarehouseId.Value != Guid.Empty)
            .Select(l => l.WarehouseId!.Value)
            .Distinct()
            .ToList();
        using var scope = efCoreScopeProvider.CreateScope();
        var data = await scope.ExecuteWithContextAsync(async db => (
            await LoadDiscountContextProductsAsync(db, productIds, cancellationToken),
            await LoadWarehouseSuppliersAsync(db, warehouseIds, cancellationToken)));
        scope.Complete();
        return data;
    }

    private static async Task<Dictionary<Guid, Guid?>> LoadWarehouseSuppliersAsync(
        MerchelloDbContext db,
        List<Guid> warehouseIds,
        CancellationToken cancellationToken) =>
        warehouseIds.Count == 0
            ? []
            : await db.Warehouses
                .AsNoTracking()
                .Where(w => warehouseIds.Contains(w.Id))
                .ToDictionaryAsync(w => w.Id, w => w.SupplierId, cancellationToken);

    private static bool IsPromotion(LineItem discount) =>
        TryGetLineItemDiscountId(discount).HasValue || discount.ExtendedData.ContainsKey(PromotionalValueTypeKey);

    private static bool IsShareOfOrder(LineItem discount) =>
        ReadDiscountText(discount, PromotionalValueTypeKey) is { } valueType &&
        !string.Equals(valueType, nameof(DiscountValueType.FixedAmount), StringComparison.OrdinalIgnoreCase);

    private static string? ReadDiscountText(LineItem discount, string key) =>
        discount.ExtendedData.TryGetValue(key, out var value)
            ? Convert.ToString(value.UnwrapJsonElement(), CultureInfo.InvariantCulture)
            : null;

    private static bool IsLinkedToLine(LineItem discount) =>
        discount.GetParentLineItemId().HasValue || !string.IsNullOrEmpty(discount.DependantLineItemSku);

    private static EditedDiscountLine? FindLine(LineItem discount, IReadOnlyList<EditedDiscountLine> lines) =>
        IsLinkedToLine(discount) ? lines.FirstOrDefault(l => IsDiscountLinkedToLineItem(discount, l.Line)) : null;

    /// <summary>
    /// What a discount on the whole order is worked out on: the lines and the gift cards, each rounded.
    /// </summary>
    private decimal SumOrder(InvoiceDiscountSnapshot before, IReadOnlyList<EditedDiscountLine> lines, bool pricesIncludeTax, string currencyCode) =>
        lines.Sum(l => currencyService.Round(l.Line.ToContainerAmount(l.Line.Amount * l.Quantity, pricesIncludeTax), currencyCode)) +
        before.GiftCards.Sum(g => currencyService.Round(g.Amount * g.Quantity, currencyCode));

    /// <summary>
    /// Builds what the discount engine needs from the lines of an invoice.
    /// </summary>
    private DiscountContext BuildDiscountContext(
        Invoice invoice,
        IReadOnlyCollection<Order> orders,
        IReadOnlyList<EditedDiscountLine> lines,
        bool pricesIncludeTax,
        decimal subTotal,
        decimal shippingTotal,
        List<Guid> appliedDiscountIds,
        string effectiveStoreCurrency,
        DiscountSelectionMode selectionMode,
        Dictionary<Guid, Product> products,
        Dictionary<Guid, Guid?> warehouseSuppliers)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveStoreCurrency
            : invoice.StoreCurrencyCode;
        var productLines = lines
            .Where(l => l.Line.LineItemType == LineItemType.Product && !string.IsNullOrWhiteSpace(l.Line.Sku))
            .ToList();

        EditedDiscountLine? FindParent(EditedDiscountLine addon) =>
            productLines.FirstOrDefault(p => p.Line.Id == addon.Line.GetParentLineItemId()) ??
            productLines.FirstOrDefault(p => p.WarehouseId == addon.WarehouseId && p.Line.Sku == addon.Line.DependantLineItemSku) ??
            productLines.FirstOrDefault(p => p.Line.Sku == addon.Line.DependantLineItemSku);

        var contextLines = new List<DiscountContextLineItem>();
        foreach (var line in lines)
        {
            var isAddon = line.Line.LineItemType == LineItemType.Addon;
            var parent = isAddon ? FindParent(line)?.Line : null;
            var productId = line.Line.ProductId ?? parent?.ProductId;
            var unitPrice = line.Line.ToContainerAmount(
                line.StoreUnitPrice ?? ConvertPresentmentToStoreCurrency(invoice, line.Line.Amount, storeCurrency),
                pricesIncludeTax);
            var contextLine = new DiscountContextLineItem
            {
                LineItemId = line.Line.Id,
                ProductId = productId ?? Guid.Empty,
                Sku = line.Line.Sku ?? string.Empty,
                Quantity = line.Quantity,
                UnitPrice = unitPrice,
                LineTotal = unitPrice * line.Quantity,
                IsTaxable = line.Line.IsTaxable,
                TaxRate = line.Line.TaxRate,
                IsAddon = isAddon,
                ParentLineItemId = parent?.Id,
                WarehouseId = line.WarehouseId,
                SupplierId = line.WarehouseId.HasValue ? warehouseSuppliers.GetValueOrDefault(line.WarehouseId.Value) : null
            };

            if (productId.HasValue && products.TryGetValue(productId.Value, out var product))
            {
                contextLine.ProductRootId = product.ProductRootId;
                contextLine.ProductTypeId = product.ProductRoot?.ProductTypeId;
                contextLine.CollectionIds = product.ProductRoot?.Collections.Select(c => c.Id).ToList() ?? [];
                contextLine.ProductFilterIds = product.Filters.Select(f => f.Id).ToList();
            }

            contextLines.Add(contextLine);
        }

        var activeOrders = orders.Where(o => o.Status != OrderStatus.Cancelled).ToList();
        var selectedShippingOptionIds = activeOrders
            .Where(o => o.ShippingOptionId != Guid.Empty || !string.IsNullOrWhiteSpace(o.ShippingProviderKey))
            .Select(o => o.ShippingOptionId)
            .Distinct()
            .ToList();

        return new DiscountContext
        {
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            BasketId = invoice.BasketId,
            ExcludeInvoiceId = invoice.Id,
            SubTotal = ConvertPresentmentToStoreCurrency(invoice, subTotal, storeCurrency),
            ShippingTotal = ConvertPresentmentToStoreCurrency(invoice, shippingTotal, storeCurrency),
            CurrencyCode = storeCurrency,
            PresentmentCurrencyCode = invoice.CurrencyCode,
            PresentmentToStoreRate = invoice.PricingExchangeRate ?? 1m,
            PricesIncludeTax = pricesIncludeTax,
            IsTaxExempt = IsInvoiceTaxExempt(invoice),
            ShippingAddress = invoice.ShippingAddress,
            BillingAddress = invoice.BillingAddress,
            Channel = invoice.Source?.Type ?? Constants.InvoiceSources.Web,
            MarketId = invoice.MarketId,
            SelectionMode = selectionMode,
            SelectedShippingOptionId = selectedShippingOptionIds.Count > 0 ? selectedShippingOptionIds[0] : null,
            SelectedShippingOptionIds = selectedShippingOptionIds,
            ShippingOptions = BuildDiscountContextShippingOptions(invoice, activeOrders, storeCurrency),
            AppliedDiscountIds = appliedDiscountIds,
            LineItems = contextLines
        };
    }
}
