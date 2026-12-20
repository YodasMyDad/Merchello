using System.Text.Json;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateManualOrderProposalHandler(
    IInvoiceService invoiceService,
    ITaxService taxService,
    IWarehouseService warehouseService,
    IMerchelloStoreSettingsService storeSettingsService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        CreateManualOrderDto? request;
        try
        {
            request = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<CreateManualOrderDto>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid manual order arguments: {ex.Message}");
            return result;
        }

        if (request == null || request.BillingAddress == null)
        {
            result.AddErrorMessage("billingAddress is required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(request.BillingAddress.Name) && string.IsNullOrWhiteSpace(request.BillingAddress.Email))
        {
            result.AddErrorMessage("billingAddress must include at least name or email.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(request.BillingAddress.CountryCode))
        {
            result.AddErrorMessage("billingAddress.countryCode (2-letter ISO code) is required.");
            return result;
        }

        request.BillingAddress.CountryCode = request.BillingAddress.CountryCode.Trim().ToUpperInvariant();
        if (request.ShippingAddress != null && !string.IsNullOrWhiteSpace(request.ShippingAddress.CountryCode))
        {
            request.ShippingAddress.CountryCode = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant();
        }

        if (request.CustomItems == null || request.CustomItems.Count == 0)
        {
            result.AddErrorMessage("At least one item in customItems[] is required.");
            return result;
        }

        if (request.CustomItems.Count > 50)
        {
            result.AddErrorMessage("Manual order proposals support at most 50 line items.");
            return result;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var warehouses = await warehouseService.GetWarehouses(ct);
        var defaultWarehouseId = runtime.DefaultWarehouseId ?? warehouses.FirstOrDefault()?.Id;
        var shippingCountry = request.ShippingAddress?.CountryCode ?? request.BillingAddress.CountryCode!;
        var shippingRegion = request.ShippingAddress?.RegionCode ?? request.BillingAddress.RegionCode;

        decimal subTotal = 0m;
        decimal estimatedTax = 0m;
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "ManualOrder",
                Field = "Customer",
                Operation = "create",
                NewValue = $"{request.BillingAddress.Name ?? "(unnamed)"} ({request.BillingAddress.CountryCode})"
            }
        };

        foreach (var item in request.CustomItems)
        {
            if (string.IsNullOrWhiteSpace(item.Name))
            {
                result.AddErrorMessage("Every custom item requires a non-empty name.");
                return result;
            }

            if (item.Price < 0m || item.Quantity <= 0)
            {
                result.AddErrorMessage($"Item '{item.Name}' must have non-negative price and quantity >= 1.");
                return result;
            }

            if (item.IsPhysicalProduct && !item.WarehouseId.HasValue)
            {
                item.WarehouseId = defaultWarehouseId;
            }

            if (item.IsPhysicalProduct && !item.WarehouseId.HasValue)
            {
                result.AddErrorMessage($"Physical item '{item.Name}' requires a warehouseId (no default warehouse configured).");
                return result;
            }

            var lineSubtotal = Math.Round(item.Price * item.Quantity, 2, MidpointRounding.AwayFromZero);
            subTotal += lineSubtotal;

            decimal itemTax = 0m;
            if (item.TaxGroupId.HasValue)
            {
                var rate = await taxService.GetApplicableRateAsync(item.TaxGroupId.Value, shippingCountry, shippingRegion, ct);
                itemTax = Math.Round(lineSubtotal * (rate / 100m), 2, MidpointRounding.AwayFromZero);
                estimatedTax += itemTax;
            }

            changes.Add(new McpProposalChangeItem
            {
                Entity = "OrderLineItem",
                Field = item.Name.Trim(),
                Operation = "create",
                NewValue = $"Qty {item.Quantity} x {item.Price:0.00} = {lineSubtotal:0.00} (Est. tax {itemTax:0.00})"
            });
        }

        var estimatedTotal = subTotal + estimatedTax;
        var currency = runtime.Merchello.StoreCurrencyCode;
        changes.Add(new McpProposalChangeItem
        {
            Entity = "ManualOrder",
            Field = "EstimatedTotal",
            Operation = "summary",
            NewValue = $"SubTotal={subTotal:0.00}, EstTax={estimatedTax:0.00}, Total={estimatedTotal:0.00} {currency}"
        });

        var payloadJson = JsonSerializer.Serialize(request, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = 1,
            Metadata = new Dictionary<string, object?>
            {
                ["currencyCode"] = currency,
                ["subTotal"] = subTotal,
                ["estimatedTax"] = estimatedTax,
                ["estimatedTotal"] = estimatedTotal,
                ["itemCount"] = request.CustomItems.Count
            }
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Create Manual Order ({request.CustomItems.Count} item{(request.CustomItems.Count == 1 ? "" : "s")})",
            Summary = $"Create manual order for {request.BillingAddress.Name ?? "customer"} (Est. total {estimatedTotal:0.00} {currency}).",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = [],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
        }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var request = JsonSerializer.Deserialize<CreateManualOrderDto>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (request == null)
        {
            result.AddErrorMessage("Invalid manual order payload.");
            return result;
        }

        var createResult = await invoiceService.CreateManualOrderAsync(request, context.UserKey, context.UserName, ct);
        if (!createResult.Success || createResult.Data == null)
        {
            result.AddErrorMessage(createResult.ErrorMessage ?? "Failed to create manual order.");
            return result;
        }

        result.ResultObject = new
        {
            invoiceId = createResult.Data.InvoiceId,
            invoiceNumber = createResult.Data.InvoiceNumber
        };
        return result;
    }
}
