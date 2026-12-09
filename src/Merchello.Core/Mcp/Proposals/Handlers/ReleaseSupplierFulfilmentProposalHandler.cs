using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ReleaseSupplierFulfilmentProposalHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    IStoreContext? storeContext = null) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.ReleaseSupplierFulfilment;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write, MerchelloPermissions.Orders.Fulfil];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "RELEASE FULFILMENT";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        ReleaseFulfilmentPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<ReleaseFulfilmentPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid release fulfilment arguments: {ex.Message}");
            return result;
        }

        if (payload == null || payload.OrderId == Guid.Empty)
        {
            result.AddErrorMessage("orderId is required.");
            return result;
        }

        var order = await invoiceService.GetOrderWithDetailsAsync(payload.OrderId, ct);
        if (order == null || !order.StoreId.MatchesStoreScope(storeContext))
        {
            result.AddErrorMessage($"Order '{payload.OrderId}' was not found.");
            return result;
        }

        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            result.AddErrorMessage(
                $"Order '{order.Id:D}' has already been submitted for fulfilment (Ref: {order.FulfilmentProviderReference}).");
            return result;
        }

        var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            result.AddErrorMessage("Associated invoice is missing or cancelled.");
            return result;
        }

        // Single source of truth payment status (sync)
        var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        if (paymentStatus.Status != InvoicePaymentStatus.Paid)
        {
            result.AddErrorMessage(
                $"Cannot stage Supplier Direct fulfilment release for invoice {invoice.InvoiceNumber}: payment status is '{paymentStatus.Status}' (must be Paid).");
            return result;
        }

        var targetIds = new List<string> { $"order:{order.Id:D}" };
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = $"Order:{order.Id:D}",
                Field = "FulfilmentSubmission",
                Operation = "release",
                OldValue = $"Status={order.Status}, Submitted=false",
                NewValue = $"ExplicitRelease to Supplier Direct (Invoice {invoice.InvoiceNumber}, Paid)"
            }
        };

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = 1,
            Metadata = new Dictionary<string, object?>
            {
                ["orderId"] = order.Id,
                ["invoiceId"] = invoice.Id,
                ["invoiceNumber"] = invoice.InvoiceNumber,
                ["paymentStatus"] = paymentStatus.Status.ToString()
            }
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Release Supplier Fulfilment ({invoice.InvoiceNumber})",
            Summary = $"Explicitly release paid order {order.Id:D} (invoice {invoice.InvoiceNumber}) to Supplier Direct fulfilment.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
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
        var orderId = payload.TryGetProperty("orderId", out var el) && Guid.TryParse(el.GetString(), out var id)
            ? id
            : Guid.Empty;
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        if (order != null && !order.StoreId.MatchesStoreScope(storeContext))
        {
            order = null;
        }
        object snap = order == null
            ? new { missing = true, orderId }
            : new
            {
                missing = false,
                order.Id,
                order.Status,
                order.FulfilmentProviderReference,
                order.FulfilmentSubmittedAt
            };

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<ReleaseFulfilmentPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid release fulfilment payload.");
            return result;
        }

        var submitResult = await fulfilmentSubmissionService.SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters
            {
                OrderId = payload.OrderId,
                Source = FulfilmentSubmissionSource.ExplicitRelease,
                RequirePaidInvoice = true
            },
            ct);

        if (!submitResult.Success || submitResult.ResultObject == null)
        {
            foreach (var msg in submitResult.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to release order for fulfilment.");
            return result;
        }

        result.ResultObject = new
        {
            orderId = submitResult.ResultObject.Id,
            providerReference = submitResult.ResultObject.FulfilmentProviderReference,
            submittedAt = submitResult.ResultObject.FulfilmentSubmittedAt
        };
        return result;
    }

    private sealed class ReleaseFulfilmentPayload
    {
        public Guid OrderId { get; set; }
    }
}
