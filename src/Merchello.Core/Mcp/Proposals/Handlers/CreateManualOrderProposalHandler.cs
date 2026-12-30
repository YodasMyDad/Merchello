using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateManualOrderProposalHandler(
    IInvoiceService invoiceService,
    ITaxService taxService,
    IWarehouseService warehouseService,
    IMerchelloStoreSettingsService storeSettingsService) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.CreateManualOrder;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "CREATE ORDER";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<CreateManualOrderDto>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var request = args.Value;
        if (request.BillingAddress == null)
        {
            return McpProposalResult.Rejected("billingAddress is required.");
        }

        if (string.IsNullOrWhiteSpace(request.BillingAddress.Email))
        {
            return McpProposalResult.Rejected("billingAddress.email is required. The order is linked to the customer with that address.");
        }

        if (string.IsNullOrWhiteSpace(request.BillingAddress.CountryCode))
        {
            return McpProposalResult.Rejected("billingAddress.countryCode (2-letter ISO code) is required.");
        }

        request.BillingAddress.CountryCode = request.BillingAddress.CountryCode.Trim().ToUpperInvariant();
        if (request.ShippingAddress != null && !string.IsNullOrWhiteSpace(request.ShippingAddress.CountryCode))
        {
            request.ShippingAddress.CountryCode = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant();
        }

        if (request.CustomItems == null || request.CustomItems.Count == 0)
        {
            return McpProposalResult.Rejected("At least one item in customItems[] is required.");
        }

        if (request.CustomItems.Count > 50)
        {
            return McpProposalResult.Rejected("Manual order proposals support at most 50 line items.");
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var warehouses = await warehouseService.GetWarehouses(ct);
        if (warehouses.Count == 0)
        {
            return McpProposalResult.Rejected("No warehouse is configured. An order needs one.");
        }

        var skipped = new List<string>(args.Ignored);
        foreach (var item in request.CustomItems)
        {
            if (string.IsNullOrWhiteSpace(item.Name))
            {
                return McpProposalResult.Rejected("Every custom item requires a non-empty name.");
            }

            if (item.Price < 0m || item.Quantity <= 0)
            {
                return McpProposalResult.Rejected($"Item {McpProposalText.Quote(item.Name)} must have non-negative price and quantity >= 1.");
            }

            if (item.TaxGroupId.HasValue && await taxService.GetTaxGroup(item.TaxGroupId.Value, ct) == null)
            {
                return McpProposalResult.Rejected($"Tax group '{item.TaxGroupId}' of item {McpProposalText.Quote(item.Name)} was not found.");
            }

            // A manual order always goes to one warehouse and has no add-ons, so these would be shown but not applied
            if (item.WarehouseId.HasValue || item.ShippingOptionId.HasValue || item.Addons is { Count: > 0 })
            {
                skipped.Add($"The warehouse, shipping option and add-ons of {McpProposalText.Quote(item.Name)} are not supported here and were not applied.");
                item.WarehouseId = null;
                item.ShippingOptionId = null;
                item.Addons = [];
            }
        }

        var totals = await invoiceService.PreviewManualOrderAsync(request, ct);
        if (!totals.Success || totals.Data is not { } estimate)
        {
            return McpProposalResult.Rejected(totals.ErrorMessage ?? "The total of the order could not be worked out.");
        }

        List<string> warnings =
        [
            "The order is assigned to the store's default warehouse and its first shipping option.",
            "The enabled emails and webhooks for a new order are sent when the order is created."
        ];
        if (estimate.TaxServiceName is { } taxServiceName)
        {
            warnings.Add($"{taxServiceName} works out the tax when the order is created. The total shown uses the store's own tax rates, so it can differ.");
        }

        var payloadJson = McpProposalJson.Serialize(args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Skipped = skipped,
            AffectedCount = 1,
            Warnings = warnings,
            Metadata = new Dictionary<string, object?>
            {
                ["currencyCode"] = estimate.CurrencyCode,
                ["pricesIncludeTax"] = estimate.PricesIncludeTax,
                ["subTotal"] = estimate.SubTotal,
                ["estimatedTax"] = estimate.Tax,
                ["estimatedTotal"] = estimate.Total,
                ["itemCount"] = request.CustomItems.Count
            }
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Create Manual Order ({request.CustomItems.Count} item{(request.CustomItems.Count == 1 ? "" : "s")})",
                Summary = $"Create manual order (Est. total {estimate.Total:0.00} {estimate.CurrencyCode}).", // No name: erasure finds proposals by email address
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = [],
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<CreateManualOrderDto>(McpProposalJson.Options)!;
        var totals = await invoiceService.PreviewManualOrderAsync(change, ct);
        var labels = new Dictionary<string, string> { [string.Empty] = "ManualOrder" };
        for (var i = 0; i < change.CustomItems.Count; i++)
        {
            labels[$"customItems[{i}]"] = $"OrderLineItem: {change.CustomItems[i].Name}";
        }

        return new McpProposalState
        {
            EntityLabels = labels,
            Notes = new Dictionary<string, string>
            {
                ["billingAddress.email"] = "The order is linked to the customer with this email address. A new customer is created when there is none."
            },
            Effects =
            [
                new McpProposalChangeItem
                {
                    Entity = "ManualOrder",
                    Field = "EstimatedTotal",
                    NewValue = totals.Data is { } estimate
                        ? DescribeTotal(estimate)
                        : totals.ErrorMessage ?? "The total of the order could not be worked out.",
                    Operation = "create"
                }
            ]
        };
    }

    private static string DescribeTotal(ManualOrderTotalsDto totals)
    {
        var tax = totals.PricesIncludeTax ? "of which tax" : "tax";
        var taxService = totals.TaxServiceName == null ? string.Empty : $", before {totals.TaxServiceName} works out the tax";
        return $"{totals.Total:0.00} {totals.CurrencyCode} (items {totals.SubTotal:0.00}, {tax} {totals.Tax:0.00}{taxService})";
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var payloadHash = McpCryptoHelper.ComputeSha256Hex(payload.GetRawText());
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            runtime.Merchello.StoreCurrencyCode,
            runtime.DefaultWarehouseId,
            PayloadHash = payloadHash
        }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var request = McpProposalJson.Read<CreateManualOrderDto>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
        context.Progress.NothingSavedText = "The order was not created. A new customer record may have been saved.";
        var created = await invoiceService.CreateManualOrderAsync(request, context.UserKey, context.UserName, ct);
        return created.Success && created.Data != null
            ? McpProposalResult.Applied(new
            {
                invoiceId = created.Data.InvoiceId,
                invoiceNumber = created.Data.InvoiceNumber
            })
            : McpProposalResult.NotApplied(created.ErrorMessage ?? "Failed to create manual order.");
    }
}
