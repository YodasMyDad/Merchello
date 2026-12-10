using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class IssueGiftCardProposalHandler(IGiftCardService giftCardService) : IMcpProposalHandler
{
    private const decimal MaxGiftCardBalance = 10_000m;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public McpActionKind ActionKind => McpActionKind.IssueGiftCard;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "ISSUE GIFT CARD";

    public Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        IssueGiftCardPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<IssueGiftCardPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid gift card arguments: {ex.Message}");
            return Task.FromResult(result);
        }

        if (payload == null || payload.InitialBalance <= 0m || payload.InitialBalance > MaxGiftCardBalance)
        {
            result.AddErrorMessage($"initialBalance must be greater than 0 and at most {MaxGiftCardBalance:0.00}.");
            return Task.FromResult(result);
        }

        if (!string.IsNullOrWhiteSpace(payload.CurrencyCode))
        {
            var trimmedCurrency = payload.CurrencyCode.Trim();
            if (trimmedCurrency.Length != 3 || !trimmedCurrency.All(char.IsAsciiLetter))
            {
                result.AddErrorMessage("currencyCode must be a valid 3-letter ISO currency code (e.g. USD, EUR, GBP).");
                return Task.FromResult(result);
            }
            payload.CurrencyCode = trimmedCurrency.ToUpperInvariant();
        }
        else
        {
            payload.CurrencyCode = null;
        }

        if (payload.IssuedToCustomerId.HasValue && payload.IssuedToCustomerId.Value == Guid.Empty)
        {
            result.AddErrorMessage("issuedToCustomerId must be a valid non-empty UUID when provided.");
            return Task.FromResult(result);
        }

        if (payload.ExpirationDate.HasValue)
        {
            var normalizedExpiry = payload.ExpirationDate.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(payload.ExpirationDate.Value, DateTimeKind.Utc)
                : payload.ExpirationDate.Value.ToUniversalTime();
            if (normalizedExpiry <= DateTime.UtcNow)
            {
                result.AddErrorMessage("expirationDate must be in the future.");
                return Task.FromResult(result);
            }
            payload.ExpirationDate = normalizedExpiry;
        }

        var currencyLabel = string.IsNullOrWhiteSpace(payload.CurrencyCode) ? "store currency" : payload.CurrencyCode;
        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "GiftCard",
                Field = "Issuance",
                Operation = "create",
                NewValue = $"{currencyLabel} {payload.InitialBalance:0.00} ({payload.CardType}, reloadable={payload.IsReloadable}, activateImmediately={payload.ActivateImmediately}, generatePin={payload.GeneratePin})"
            },
            new()
            {
                Entity = "GiftCard",
                Field = "GeneratePin",
                Operation = "create",
                NewValue = payload.GeneratePin.ToString()
            }
        };

        if (!string.IsNullOrWhiteSpace(payload.RecipientName) || !string.IsNullOrWhiteSpace(payload.RecipientEmail))
        {
            var recipientParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(payload.RecipientName)) recipientParts.Add($"Name={payload.RecipientName.Trim()}");
            if (!string.IsNullOrWhiteSpace(payload.RecipientEmail)) recipientParts.Add($"Email={payload.RecipientEmail.Trim()}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "GiftCard",
                Field = "Recipient",
                Operation = "create",
                NewValue = string.Join(", ", recipientParts)
            });
        }

        if (payload.IssuedToCustomerId.HasValue)
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "GiftCard",
                Field = "IssuedToCustomerId",
                Operation = "create",
                NewValue = payload.IssuedToCustomerId.Value.ToString("D")
            });
        }

        if (payload.ExpirationDate.HasValue)
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "GiftCard",
                Field = "ExpirationDate",
                Operation = "create",
                NewValue = payload.ExpirationDate.Value.ToString("O")
            });
        }

        if (!string.IsNullOrWhiteSpace(payload.BatchNumber))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "GiftCard",
                Field = "BatchNumber",
                Operation = "create",
                NewValue = payload.BatchNumber.Trim()
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        var snapshotHash = McpCryptoHelper.ComputeSha256Hex(payloadJson);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Issue Gift Card: {currencyLabel} {payload.InitialBalance:0.00}",
            Summary = $"Issue a {payload.CardType} gift card for {currencyLabel} {payload.InitialBalance:0.00}. Full code and PIN remain inside Backoffice.",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview
            {
                Changes = changes,
                AffectedCount = 1,
                Warnings = ["Gift cards represent store credit liability. Review balance, expiry, and recipient carefully before confirming."]
            },
            TargetIds = [],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = true,
            ConfirmationPhrase = "ISSUE GIFT CARD",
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
        var payload = JsonSerializer.Deserialize<IssueGiftCardPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid gift card payload.");
            return result;
        }

        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = payload.InitialBalance,
            CurrencyCode = payload.CurrencyCode,
            CardType = payload.CardType,
            IsReloadable = payload.IsReloadable,
            ActivateImmediately = payload.ActivateImmediately,
            GeneratePin = payload.GeneratePin,
            IssuedToCustomerId = payload.IssuedToCustomerId,
            RecipientEmail = payload.RecipientEmail,
            RecipientName = payload.RecipientName,
            PersonalMessage = payload.PersonalMessage,
            ExpirationDate = payload.ExpirationDate,
            BatchNumber = payload.BatchNumber,
            PerformedBy = context.UserName
        }, ct);

        if (!created.Success || created.ResultObject == null)
        {
            foreach (var msg in created.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to create gift card.");
            return result;
        }

        // Security invariant: never persist or expose full gift card code or PIN in MCP proposal results
        var gc = created.ResultObject;
        result.ResultObject = new
        {
            giftCardId = gc.Id,
            maskedCode = giftCardService.MaskCode(gc.Code),
            initialBalance = gc.InitialBalance,
            currencyCode = gc.CurrencyCode,
            status = gc.Status.ToString()
        };
        return result;
    }

    private sealed class IssueGiftCardPayload
    {
        public decimal InitialBalance { get; set; }
        public string? CurrencyCode { get; set; }
        public GiftCardType CardType { get; set; } = GiftCardType.Digital;
        public bool IsReloadable { get; set; }
        public bool ActivateImmediately { get; set; } = true;
        public bool GeneratePin { get; set; }
        public Guid? IssuedToCustomerId { get; set; }
        public string? RecipientEmail { get; set; }
        public string? RecipientName { get; set; }
        public string? PersonalMessage { get; set; }
        public DateTime? ExpirationDate { get; set; }
        public string? BatchNumber { get; set; }
    }
}
