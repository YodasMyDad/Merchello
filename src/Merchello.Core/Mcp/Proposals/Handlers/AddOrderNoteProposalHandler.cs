using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class AddOrderNoteProposalHandler(
    IInvoiceService invoiceService,
    IStoreContext? storeContext = null) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.AddOrderNote;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        OrderNotePayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<OrderNotePayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid order note arguments: {ex.Message}");
            return result;
        }

        if (payload == null || payload.InvoiceId == Guid.Empty || string.IsNullOrWhiteSpace(payload.Text))
        {
            result.AddErrorMessage("invoiceId and non-empty text are required.");
            return result;
        }

        payload.Text = payload.Text.Trim();
        if (payload.Text.Length > 2000)
        {
            result.AddErrorMessage("Order note text cannot exceed 2000 characters.");
            return result;
        }

        var invoice = await invoiceService.GetInvoiceAsync(payload.InvoiceId, ct);
        if (invoice == null || invoice.IsDeleted || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            result.AddErrorMessage($"Invoice '{payload.InvoiceId}' was not found.");
            return result;
        }

        var targetIds = new List<string> { $"invoice:{invoice.Id:D}" };
        var warnings = new List<string>();
        if (payload.VisibleToCustomer)
        {
            warnings.Add("This note is marked visibleToCustomer=true and may be displayed to the customer.");
        }

        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = $"Invoice:{invoice.InvoiceNumber}",
                Field = payload.VisibleToCustomer ? "CustomerNote" : "InternalNote",
                Operation = "create",
                NewValue = payload.Text
            }
        };

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Add Order Note on {invoice.InvoiceNumber}",
            Summary = $"Add {(payload.VisibleToCustomer ? "customer-visible" : "internal")} note to invoice {invoice.InvoiceNumber}.",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview { Changes = changes, Warnings = warnings, AffectedCount = 1 },
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var invoiceId = payload.TryGetProperty("invoiceId", out var el) && Guid.TryParse(el.GetString(), out var id)
            ? id
            : Guid.Empty;
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice != null && !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            invoice = null;
        }
        object snap = invoice == null
            ? new { missing = true, invoiceId }
            : new { missing = false, invoice.Id, invoice.IsDeleted, invoice.IsCancelled };
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<OrderNotePayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid order note payload.");
            return result;
        }

        var addResult = await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
        {
            InvoiceId = payload.InvoiceId,
            Text = payload.Text,
            VisibleToCustomer = payload.VisibleToCustomer,
            AuthorId = context.UserKey,
            AuthorName = context.UserName
        }, ct);

        if (!addResult.Success || addResult.ResultObject == null)
        {
            foreach (var msg in addResult.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to add order note.");
            return result;
        }

        result.ResultObject = new
        {
            invoiceId = payload.InvoiceId,
            visibleToCustomer = addResult.ResultObject.VisibleToCustomer,
            dateCreated = addResult.ResultObject.DateCreated
        };
        return result;
    }

    private sealed class OrderNotePayload
    {
        public Guid InvoiceId { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool VisibleToCustomer { get; set; }
    }
}
