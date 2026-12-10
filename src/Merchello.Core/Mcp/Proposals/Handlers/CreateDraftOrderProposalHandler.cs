using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateDraftOrderProposalHandler(
    IDraftOrderService draftOrderService,
    IProductService? productService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
{
    private const int MaxLineItems = 50;
    private const int MaxLineItemQuantity = 100_000;
    private const decimal MaxUnitPrice = 10_000_000m;
    private const decimal MaxOrderAdjustmentAmount = 100_000_000m;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        CreateDraftOrderDto? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<CreateDraftOrderDto>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid draft order arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Draft order arguments are required.");
            return result;
        }

        var lineItems = payload.LineItems ?? [];
        if (lineItems.Count == 0)
        {
            result.AddErrorMessage("At least one line item is required to stage a draft order.");
            return result;
        }

        if (lineItems.Count > MaxLineItems)
        {
            result.AddErrorMessage($"At most {MaxLineItems} line items may be included per draft order proposal.");
            return result;
        }

        if (!string.IsNullOrWhiteSpace(payload.CurrencyCode))
        {
            var trimmedCurrency = payload.CurrencyCode.Trim();
            if (trimmedCurrency.Length != 3 || !trimmedCurrency.All(char.IsAsciiLetter))
            {
                result.AddErrorMessage("currencyCode must be a valid 3-letter ISO currency code (e.g. USD, EUR, GBP).");
                return result;
            }
            payload.CurrencyCode = trimmedCurrency.ToUpperInvariant();
        }
        else
        {
            payload.CurrencyCode = null;
        }

        if (payload.ShippingAmount < 0m || payload.ShippingAmount > MaxOrderAdjustmentAmount)
        {
            result.AddErrorMessage($"shippingAmount must be between 0 and {MaxOrderAdjustmentAmount:0.00}.");
            return result;
        }

        if (payload.DiscountAmount < 0m || payload.DiscountAmount > MaxOrderAdjustmentAmount)
        {
            result.AddErrorMessage($"discountAmount must be between 0 and {MaxOrderAdjustmentAmount:0.00}.");
            return result;
        }

        if (payload.ReserveInventoryMinutes.HasValue && payload.ReserveInventoryMinutes.Value <= 0)
        {
            result.AddErrorMessage("reserveInventoryMinutes must be positive when specified.");
            return result;
        }

        decimal estimatedSubtotal = 0m;
        var lineTotals = new List<(CreateDraftOrderLineItemDto Item, decimal LineTotal)>(lineItems.Count);
        foreach (var li in lineItems)
        {
            if (li == null || string.IsNullOrWhiteSpace(li.Name))
            {
                result.AddErrorMessage("Every line item requires a non-empty name.");
                return result;
            }

            if (li.Quantity <= 0 || li.Quantity > MaxLineItemQuantity)
            {
                result.AddErrorMessage($"Line item '{li.Name}' quantity must be between 1 and {MaxLineItemQuantity}.");
                return result;
            }

            if (li.UnitPrice < 0m || li.UnitPrice > MaxUnitPrice)
            {
                result.AddErrorMessage($"Line item '{li.Name}' unitPrice must be between 0 and {MaxUnitPrice:0.00}.");
                return result;
            }

            if (li.Cost < 0m || li.Cost > MaxUnitPrice)
            {
                result.AddErrorMessage($"Line item '{li.Name}' cost must be between 0 and {MaxUnitPrice:0.00}.");
                return result;
            }

            decimal lineTotal;
            try
            {
                checked
                {
                    lineTotal = li.UnitPrice * li.Quantity;
                    estimatedSubtotal += lineTotal;
                }
            }
            catch (OverflowException)
            {
                result.AddErrorMessage("Draft order totals exceed the maximum supported numeric range.");
                return result;
            }

            lineTotals.Add((li, lineTotal));
        }

        var storeError = await ValidateStoreScopeAsync(lineItems, ct);
        if (storeError != null)
        {
            result.AddErrorMessage(storeError);
            return result;
        }

        payload.LineItems = lineItems;
        var currencyLabel = payload.CurrencyCode ?? "store currency";
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "DraftOrder",
                Field = "Quote",
                Operation = "create",
                NewValue = $"{lineItems.Count} line item(s), est. subtotal {currencyLabel} {estimatedSubtotal:0.00}, shipping {currencyLabel} {payload.ShippingAmount:0.00}, discount {currencyLabel} {payload.DiscountAmount:0.00}, taxExempt={payload.TaxExempt}, reserveInventory={payload.ReserveInventory}"
            },
            new()
            {
                Entity = "DraftOrder",
                Field = "TaxExempt",
                Operation = "create",
                NewValue = payload.TaxExempt.ToString()
            }
        };

        if (payload.CustomerId.HasValue || !string.IsNullOrWhiteSpace(payload.CustomerEmail))
        {
            var customerParts = new List<string>();
            if (payload.CustomerId.HasValue) customerParts.Add($"CustomerId={payload.CustomerId.Value:D}");
            if (!string.IsNullOrWhiteSpace(payload.CustomerEmail)) customerParts.Add($"Email={payload.CustomerEmail.Trim()}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "DraftOrder",
                Field = "Customer",
                Operation = "create",
                NewValue = string.Join(", ", customerParts)
            });
        }

        if (!string.IsNullOrWhiteSpace(payload.PurchaseOrder))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "DraftOrder",
                Field = "PurchaseOrder",
                Operation = "create",
                NewValue = payload.PurchaseOrder.Trim()
            });
        }

        if (payload.ShippingAmount > 0m || !string.IsNullOrWhiteSpace(payload.ShippingName) || payload.SelectedShippingOptionId.HasValue)
        {
            var shippingLabel = !string.IsNullOrWhiteSpace(payload.ShippingName) ? payload.ShippingName.Trim() : "Shipping";
            var optionSuffix = payload.SelectedShippingOptionId.HasValue ? $" (OptionId={payload.SelectedShippingOptionId.Value:D})" : string.Empty;
            changes.Add(new McpProposalChangeItem
            {
                Entity = "DraftOrder",
                Field = "Shipping",
                Operation = "create",
                NewValue = $"{shippingLabel}: {currencyLabel} {payload.ShippingAmount:0.00}{optionSuffix}"
            });
        }

        if (payload.DiscountAmount > 0m || !string.IsNullOrWhiteSpace(payload.DiscountDescription))
        {
            var descSuffix = !string.IsNullOrWhiteSpace(payload.DiscountDescription) ? $" ({payload.DiscountDescription.Trim()})" : string.Empty;
            changes.Add(new McpProposalChangeItem
            {
                Entity = "DraftOrder",
                Field = "Discount",
                Operation = "create",
                NewValue = $"{currencyLabel} {payload.DiscountAmount:0.00}{descSuffix}"
            });
        }

        foreach (var (li, lineTotal) in lineTotals)
        {
            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(li.Sku)) metaParts.Add($"SKU={li.Sku.Trim()}");
            if (li.ProductId.HasValue) metaParts.Add($"ProductId={li.ProductId.Value:D}");
            if (li.WarehouseId.HasValue) metaParts.Add($"WarehouseId={li.WarehouseId.Value:D}");
            metaParts.Add($"Taxable={li.IsTaxable}");
            var meta = metaParts.Count > 0 ? $" [{string.Join(", ", metaParts)}]" : string.Empty;

            changes.Add(new McpProposalChangeItem
            {
                Entity = "DraftOrderLineItem",
                Field = li.Name.Trim(),
                Operation = "create",
                NewValue = $"Qty {li.Quantity} x {currencyLabel} {li.UnitPrice:0.00} = {currencyLabel} {lineTotal:0.00}{meta}"
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        var snapshotHash = McpCryptoHelper.ComputeSha256Hex(payloadJson);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Create Draft Order ({lineItems.Count} line item(s))",
            Summary = $"Create draft order / quote for {lineItems.Count} line item(s) (est. subtotal {currencyLabel} {estimatedSubtotal:0.00}). Payment link generation remains an explicit Backoffice action.",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview
            {
                Changes = changes,
                AffectedCount = 1,
                Warnings = ["Creating a draft order does not charge the customer or automatically send a payment link."]
            },
            TargetIds = [],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = true,
            ConfirmationPhrase = "CREATE DRAFT ORDER",
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<CreateDraftOrderDto>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid draft order payload.");
            return result;
        }

        var lineItems = (payload.LineItems ?? []).Where(li => li != null).ToList();
        if (lineItems.Count == 0)
        {
            result.AddErrorMessage("Draft order payload contains no line items.");
            return result;
        }

        var storeError = await ValidateStoreScopeAsync(lineItems, ct);
        if (storeError != null)
        {
            result.AddErrorMessage(storeError);
            return result;
        }

        payload.LineItems = lineItems;
        var created = await draftOrderService.CreateAsync(payload, context.UserName, ct);
        if (!created.Success || created.ResultObject == null)
        {
            foreach (var msg in created.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to create draft order.");
            return result;
        }

        var draft = created.ResultObject;
        result.ResultObject = new
        {
            draftOrderId = draft.Id,
            draftNumber = draft.DraftNumber,
            status = draft.Status.ToString(),
            currencyCode = draft.CurrencyCode,
            total = draft.Total
        };
        return result;
    }

    private async Task<string?> ValidateStoreScopeAsync(
        IReadOnlyCollection<CreateDraftOrderLineItemDto> lineItems,
        CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null || storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        var productIds = lineItems
            .Where(li => li.ProductId.HasValue && li.ProductId.Value != Guid.Empty)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count > 0)
        {
            var allowedRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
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
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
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
