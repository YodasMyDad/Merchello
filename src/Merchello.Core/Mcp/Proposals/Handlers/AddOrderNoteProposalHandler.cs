using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class AddOrderNoteProposalHandler(
    IInvoiceService invoiceService,
    IStoreContext? storeContext = null) : IMcpProposalHandler
{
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
        if (!McpProposalArguments<OrderNotePayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.InvoiceId == Guid.Empty || string.IsNullOrWhiteSpace(payload.Text))
        {
            return McpProposalResult.Rejected("invoiceId and non-empty text are required.");
        }

        if (payload.Text.Length > 2000)
        {
            return McpProposalResult.Rejected("Order note text cannot exceed 2000 characters.");
        }

        var invoice = await invoiceService.GetInvoiceAsync(payload.InvoiceId, ct);
        if (invoice == null || invoice.IsDeleted || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return McpProposalResult.Rejected($"Invoice '{payload.InvoiceId}' was not found.");
        }

        IReadOnlyList<string> targetIds = [$"invoice:{invoice.Id:D}"];
        var payloadJson = McpProposalJson.Serialize(args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Add Order Note on {invoice.InvoiceNumber}",
                Summary = $"Add {(payload.VisibleToCustomer ? "customer-visible" : "internal")} note to invoice {invoice.InvoiceNumber}.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview
                {
                    Warnings = payload.VisibleToCustomer
                        ? ["This note is marked visibleToCustomer=true and may be displayed to the customer."]
                        : [],
                    Skipped = args.Ignored,
                    AffectedCount = 1
                },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<OrderNotePayload>(McpProposalJson.Options)!;
        var invoice = await invoiceService.GetInvoiceAsync(change.InvoiceId, ct);
        return invoice == null || invoice.IsDeleted || !invoice.StoreId.MatchesStoreScope(storeContext)
            ? null
            : new McpProposalState
            {
                IsNew = true,
                Current = new JsonObject { ["invoiceId"] = invoice.Id.ToString("D") },
                EntityLabels = new Dictionary<string, string> { [string.Empty] = $"Note on invoice {invoice.InvoiceNumber}" }
            };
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
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var payload = McpProposalJson.Read<OrderNotePayload>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
        var addResult = await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
        {
            InvoiceId = payload.InvoiceId,
            Text = payload.Text,
            VisibleToCustomer = payload.VisibleToCustomer,
            AuthorId = context.UserKey,
            AuthorName = context.UserName
        }, ct);

        return addResult.Success && addResult.ResultObject != null
            ? McpProposalResult.Applied(new
            {
                invoiceId = payload.InvoiceId,
                visibleToCustomer = addResult.ResultObject.VisibleToCustomer,
                dateCreated = addResult.ResultObject.DateCreated
            })
            : McpProposalResult.NotApplied(addResult, "Failed to add order note.");
    }

    private sealed class OrderNotePayload
    {
        public Guid InvoiceId { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool VisibleToCustomer { get; set; }
    }
}
