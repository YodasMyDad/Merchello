using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class CreateDraftOrderProposalHandler(IDraftOrderService draftOrderService) : IMcpProposalHandler
{
    private const int MaxLineItems = 50;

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

    public Task<CrudResult<McpStagedProposalData>> StageAsync(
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
            return Task.FromResult(result);
        }

        if (payload == null || payload.LineItems.Count == 0)
        {
            result.AddErrorMessage("At least one line item is required to stage a draft order.");
            return Task.FromResult(result);
        }

        if (payload.LineItems.Count > MaxLineItems)
        {
            result.AddErrorMessage($"At most {MaxLineItems} line items may be included per draft order proposal.");
            return Task.FromResult(result);
        }

        if (payload.LineItems.Any(li => string.IsNullOrWhiteSpace(li.Name) || li.Quantity <= 0 || li.UnitPrice < 0m))
        {
            result.AddErrorMessage("Every line item requires a name, positive quantity, and non-negative unitPrice.");
            return Task.FromResult(result);
        }

        var estimatedSubtotal = payload.LineItems.Sum(li => li.UnitPrice * li.Quantity);
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "DraftOrder",
                Field = "Quote",
                Operation = "create",
                NewValue = $"{payload.LineItems.Count} line item(s), est. subtotal {payload.CurrencyCode ?? "store currency"} {estimatedSubtotal:0.00}, reserveInventory={payload.ReserveInventory}"
            }
        };

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        var snapshotHash = McpCryptoHelper.ComputeSha256Hex(payloadJson);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Create Draft Order ({payload.LineItems.Count} line item(s))",
            Summary = $"Create draft order / quote for {payload.LineItems.Count} line item(s) (est. subtotal {estimatedSubtotal:0.00}). Payment link generation remains an explicit Backoffice action.",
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

        return Task.FromResult(result);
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
}
