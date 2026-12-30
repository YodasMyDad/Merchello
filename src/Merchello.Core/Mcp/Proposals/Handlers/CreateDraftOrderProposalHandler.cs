using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateDraftOrderProposalHandler(
    IDraftOrderService draftOrderService,
    IProductService? productService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null,
    IExchangeRateCache? exchangeRateCache = null) : IMcpProposalHandler
{
    private const int MaxLineItems = 50;
    private const int MaxLineItemQuantity = 100_000;
    private const decimal MaxUnitPrice = 10_000_000m;
    private const int DefaultReservationMinutes = 1440;
    private const decimal MaxOrderAdjustmentAmount = 100_000_000m;

    public McpActionKind ActionKind => McpActionKind.CreateDraftOrder;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "CREATE DRAFT ORDER";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<CreateDraftOrderDto>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        var lineItems = payload.LineItems ?? [];
        if (lineItems.Count == 0)
        {
            return McpProposalResult.Rejected("At least one line item is required to stage a draft order.");
        }

        if (lineItems.Count > MaxLineItems)
        {
            return McpProposalResult.Rejected($"At most {MaxLineItems} line items may be included per draft order proposal.");
        }

        if (payload.CurrencyCode != null)
        {
            payload.CurrencyCode = payload.CurrencyCode.ToUpperInvariant();
            if (payload.CurrencyCode.Length != 3 || !payload.CurrencyCode.All(char.IsAsciiLetter))
            {
                return McpProposalResult.Rejected("currencyCode must be a valid 3-letter ISO currency code (e.g. USD, EUR, GBP).");
            }
        }

        // With "same as billing" the service ignores the shipping address, and the reviewer would see one that is not used
        if (payload.ShippingAddress != null)
        {
            if (args.Has("shippingSameAsBilling") && payload.ShippingSameAsBilling)
            {
                return McpProposalResult.Rejected("Send either shippingAddress or shippingSameAsBilling true, not both.");
            }

            payload.ShippingSameAsBilling = false;
        }

        if (payload.ShippingAmount < 0m || payload.ShippingAmount > MaxOrderAdjustmentAmount)
        {
            return McpProposalResult.Rejected($"shippingAmount must be between 0 and {MaxOrderAdjustmentAmount:0.00}.");
        }

        if (payload.DiscountAmount < 0m || payload.DiscountAmount > MaxOrderAdjustmentAmount)
        {
            return McpProposalResult.Rejected($"discountAmount must be between 0 and {MaxOrderAdjustmentAmount:0.00}.");
        }

        if (payload.ReserveInventoryMinutes.HasValue && payload.ReserveInventoryMinutes.Value <= 0)
        {
            return McpProposalResult.Rejected("reserveInventoryMinutes must be positive when specified.");
        }

        payload.ReserveInventoryMinutes = payload.ReserveInventory
            ? Math.Clamp(payload.ReserveInventoryMinutes ?? DefaultReservationMinutes, 15, 43_200)
            : null;

        decimal estimatedSubtotal = 0m;
        foreach (var li in lineItems)
        {
            if (li == null || string.IsNullOrWhiteSpace(li.Name))
            {
                return McpProposalResult.Rejected("Every line item requires a non-empty name.");
            }

            if (li.Quantity <= 0 || li.Quantity > MaxLineItemQuantity)
            {
                return McpProposalResult.Rejected($"Line item {McpProposalText.Quote(li.Name)} quantity must be between 1 and {MaxLineItemQuantity}.");
            }

            if (li.UnitPrice < 0m || li.UnitPrice > MaxUnitPrice)
            {
                return McpProposalResult.Rejected($"Line item {McpProposalText.Quote(li.Name)} unitPrice must be between 0 and {MaxUnitPrice:0.00}.");
            }

            if (li.Cost < 0m || li.Cost > MaxUnitPrice)
            {
                return McpProposalResult.Rejected($"Line item {McpProposalText.Quote(li.Name)} cost must be between 0 and {MaxUnitPrice:0.00}.");
            }

            try
            {
                checked
                {
                    estimatedSubtotal += li.UnitPrice * li.Quantity;
                }
            }
            catch (OverflowException)
            {
                return McpProposalResult.Rejected("Draft order totals exceed the maximum supported numeric range.");
            }
        }

        var storeError = await ValidateStoreScopeAsync(lineItems, ct);
        if (storeError != null)
        {
            return McpProposalResult.Rejected(storeError);
        }

        // The reviewer sees the currency also when it is left out
        var storeCurrency = storeSettingsService == null
            ? null
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode;
        payload.CurrencyCode ??= storeCurrency;
        if (lineItems.Find(li => li.UnitPriceCurrencyCode is { } priceCurrency &&
                                 !string.Equals(priceCurrency, payload.CurrencyCode, StringComparison.OrdinalIgnoreCase)) is { } otherCurrency)
        {
            // The reviewer approves the prices as they are listed, so none may be converted afterwards
            return McpProposalResult.Rejected(
                $"The unitPrice of {McpProposalText.Quote(otherCurrency.Name)} must be in the currency of the draft order ({payload.CurrencyCode}).");
        }

        List<string> warnings = ["Creating a draft order does not charge the customer or automatically send a payment link."];
        var productError = await FillInProductValuesAsync(lineItems, payload.CurrencyCode, storeCurrency, warnings, ct);
        if (productError != null)
        {
            return McpProposalResult.Rejected(productError);
        }

        if (FindAmountProblem(payload) is { } amountError)
        {
            return McpProposalResult.Rejected(amountError);
        }

        var currencyLabel = payload.CurrencyCode ?? "store currency";
        var payloadJson = McpProposalJson.Serialize(args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Create Draft Order ({lineItems.Count} line item(s))",
                Summary = $"Create draft order / quote for {lineItems.Count} line item(s) (est. subtotal {currencyLabel} {estimatedSubtotal:0.00}). Payment link generation remains an explicit Backoffice action.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview
                {
                    AffectedCount = 1,
                    Skipped = args.Ignored,
                    Warnings = warnings
                },
                TargetIds = [],
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct),
                RequiresTypedConfirm = true,
                ConfirmationPhrase = "CREATE DRAFT ORDER",
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    /// <summary>
    /// The service takes a missing cost, SKU and tax group from the product. Put them in the payload here, so the
    /// reviewer sees the values the draft order will get.
    /// </summary>
    private async Task<string?> FillInProductValuesAsync(
        List<CreateDraftOrderLineItemDto> lineItems,
        string? currencyCode,
        string? storeCurrency,
        List<string> warnings,
        CancellationToken ct)
    {
        var productIds = lineItems.Where(li => li.ProductId.HasValue).Select(li => li.ProductId!.Value).Distinct().ToList();
        if (productIds.Count == 0)
        {
            return null;
        }

        var products = productService == null
            ? []
            : (await productService.GetVariantsByIds(productIds, ct)).ToDictionary(p => p.Id);
        var pricingRate = await GetRateToStoreCurrencyAsync(currencyCode, storeCurrency, ct);
        foreach (var lineItem in lineItems.Where(li => li.ProductId.HasValue))
        {
            if (!products.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                return $"Product '{lineItem.ProductId}' was not found.";
            }

            if (lineItem.Cost == 0m && product.CostOfGoods > 0m)
            {
                if (pricingRate is { } rate)
                {
                    lineItem.Cost = currencyCode == null || currencyService == null
                        ? product.CostOfGoods
                        : currencyService.Round(product.CostOfGoods / rate, currencyCode);
                }
                else
                {
                    warnings.Add($"The cost of {McpProposalText.Quote(lineItem.Name)} comes from the product ({product.CostOfGoods:0.####} {storeCurrency}). There is no exchange rate for {currencyCode} now, so it is not in the list.");
                }
            }

            lineItem.Sku ??= product.Sku;
            lineItem.TaxGroupId = lineItem.IsTaxable ? lineItem.TaxGroupId ?? product.ProductRoot?.TaxGroupId : null;
        }

        return null;
    }

    /// <summary>
    /// Multiplied by this, an amount of the draft order becomes store currency. A product has its cost in store currency.
    /// Null when it is not known now.
    /// </summary>
    private async Task<decimal?> GetRateToStoreCurrencyAsync(string? currencyCode, string? storeCurrency, CancellationToken ct)
    {
        if (currencyCode == null || storeCurrency == null || string.Equals(currencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        return exchangeRateCache != null && await exchangeRateCache.GetRateAsync(currencyCode, storeCurrency, ct) is > 0m and var rate
            ? rate
            : null;
    }

    private string? FindAmountProblem(CreateDraftOrderDto payload)
    {
        if (payload.CurrencyCode == null || currencyService == null)
        {
            return null;
        }

        var amounts = new List<(string Path, decimal Amount)>
        {
            ("shippingAmount", payload.ShippingAmount),
            ("discountAmount", payload.DiscountAmount)
        };
        for (var i = 0; i < payload.LineItems.Count; i++)
        {
            amounts.Add(($"lineItems[{i}].unitPrice", payload.LineItems[i].UnitPrice));
            amounts.Add(($"lineItems[{i}].cost", payload.LineItems[i].Cost));
        }

        return amounts
            .Select(a => McpProposalValueChecker.FindCurrencyProblem(a.Path, a.Amount, payload.CurrencyCode, currencyService))
            .FirstOrDefault(problem => problem != null);
    }

    public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<CreateDraftOrderDto>(McpProposalJson.Options)!;
        var labels = new Dictionary<string, string> { [string.Empty] = "DraftOrder" };
        for (var i = 0; i < change.LineItems.Count; i++)
        {
            labels[$"lineItems[{i}]"] = $"DraftOrderLineItem: {change.LineItems[i].Name}";
        }

        var notes = new Dictionary<string, string>();
        if (change.CustomerEmail == null)
        {
            notes["billingAddress.email"] = "Also used as the email address of the customer.";
        }

        for (var i = 0; i < change.LineItems.Count; i++)
        {
            if (change.LineItems[i] is { ProductId: not null, WarehouseId: null })
            {
                notes[$"lineItems[{i}].productId"] = "The warehouse is chosen when the draft order is created.";
            }
        }

        return Task.FromResult<McpProposalState?>(new McpProposalState { EntityLabels = labels, Notes = notes });
    }

    public Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default) =>
        Task.FromResult(McpCryptoHelper.ComputeSha256Hex(payload.GetRawText()));

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var payload = McpProposalJson.Read<CreateDraftOrderDto>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
        var lineItems = payload.LineItems;
        if (lineItems.Count == 0)
        {
            return McpProposalResult.NotApplied("Draft order payload contains no line items.");
        }

        var storeError = await ValidateStoreScopeAsync(lineItems, ct);
        if (storeError != null)
        {
            return McpProposalResult.NotApplied(storeError);
        }

        var created = await draftOrderService.CreateAsync(payload, context.UserName, ct);
        return created.Success && created.ResultObject != null
            ? McpProposalResult.Applied(new
            {
                draftOrderId = created.ResultObject.Id,
                draftNumber = created.ResultObject.DraftNumber,
                status = created.ResultObject.Status.ToString(),
                currencyCode = created.ResultObject.CurrencyCode,
                total = created.ResultObject.Total,
                warnings = created.Messages.Where(message => message.ResultMessageType == ResultMessageType.Warning).Select(message => message.Message)
            })
            : McpProposalResult.NotApplied(created, "Failed to create draft order.");
    }

    private async Task<string?> ValidateStoreScopeAsync(
        IReadOnlyCollection<CreateDraftOrderLineItemDto> lineItems,
        CancellationToken ct)
    {
        var productIds = lineItems
            .Where(li => li.ProductId.HasValue && li.ProductId.Value != Guid.Empty)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count > 0)
        {
            var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
            if (allowedRootIds != null)
            {
                if (productService == null)
                {
                    return $"Product '{productIds[0]}' was not found.";
                }

                var variants = await productService.GetVariantsByIds(productIds, ct);
                var byId = variants.ToDictionary(v => v.Id);
                foreach (var productId in productIds)
                {
                    if (!byId.TryGetValue(productId, out var variant) || !allowedRootIds.Contains(variant.ProductRootId))
                    {
                        return $"Product '{productId}' was not found.";
                    }
                }
            }
        }

        var warehouseIds = lineItems
            .Where(li => li.WarehouseId.HasValue && li.WarehouseId.Value != Guid.Empty)
            .Select(li => li.WarehouseId!.Value)
            .Distinct()
            .ToList();

        if (warehouseIds.Count > 0)
        {
            var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
            if (allowedWarehouseIds != null)
            {
                foreach (var warehouseId in warehouseIds)
                {
                    if (!allowedWarehouseIds.Contains(warehouseId))
                    {
                        return $"Warehouse '{warehouseId}' was not found.";
                    }
                }
            }
        }

        return null;
    }
}
