using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class IssueGiftCardProposalHandler(
    IGiftCardService giftCardService,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null) : IMcpProposalHandler
{
    private const decimal MaxGiftCardBalance = 10_000m;

    public McpActionKind ActionKind => McpActionKind.IssueGiftCard;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write, MerchelloPermissions.GiftCards.Manage];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "ISSUE GIFT CARD";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<IssueGiftCardPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.InitialBalance <= 0m || payload.InitialBalance > MaxGiftCardBalance)
        {
            return McpProposalResult.Rejected($"initialBalance must be greater than 0 and at most {MaxGiftCardBalance:0.00}.");
        }

        if (payload.CurrencyCode != null)
        {
            payload.CurrencyCode = payload.CurrencyCode.ToUpperInvariant();
            if (payload.CurrencyCode.Length != 3 || !payload.CurrencyCode.All(char.IsAsciiLetter))
            {
                return McpProposalResult.Rejected("currencyCode must be a valid 3-letter ISO currency code (e.g. USD, EUR, GBP).");
            }
        }

        // The reviewer sees the currency also when it is left out
        payload.CurrencyCode ??= storeSettingsService == null
            ? null
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode;
        if (payload.CurrencyCode != null && currencyService != null &&
            McpProposalValueChecker.FindCurrencyProblem("initialBalance", payload.InitialBalance, payload.CurrencyCode, currencyService) is { } amountError)
        {
            return McpProposalResult.Rejected(amountError);
        }

        if (payload.IssuedToCustomerId.HasValue && payload.IssuedToCustomerId.Value == Guid.Empty)
        {
            return McpProposalResult.Rejected("issuedToCustomerId must be a valid non-empty UUID when provided.");
        }

        if (payload.ExpirationDate.HasValue)
        {
            var normalizedExpiry = payload.ExpirationDate.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(payload.ExpirationDate.Value, DateTimeKind.Utc)
                : payload.ExpirationDate.Value.ToUniversalTime();
            if (normalizedExpiry <= DateTime.UtcNow)
            {
                return McpProposalResult.Rejected("expirationDate must be in the future.");
            }
            payload.ExpirationDate = normalizedExpiry;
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
                Title = $"Issue Gift Card: {currencyLabel} {payload.InitialBalance:0.00}",
                Summary = $"Issue a {payload.CardType} gift card for {currencyLabel} {payload.InitialBalance:0.00}. Full code and PIN remain inside Backoffice.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview
                {
                    AffectedCount = 1,
                    Skipped = args.Ignored,
                    Warnings = ["Gift cards represent store credit liability. Review balance, expiry, and recipient carefully before confirming."]
                },
                TargetIds = [],
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, [], ct),
                RequiresTypedConfirm = true,
                ConfirmationPhrase = "ISSUE GIFT CARD",
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var hasCurrency = payload.TryGetProperty("currencyCode", out _);
        return Task.FromResult<McpProposalState?>(new McpProposalState
        {
            EntityLabels = new Dictionary<string, string> { [string.Empty] = "GiftCard" },
            Notes = hasCurrency
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["initialBalance"] = "In the currency of the store." }
        });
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
        var payload = McpProposalJson.Read<IssueGiftCardPayload>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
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
            return McpProposalResult.NotApplied(created, "Failed to create gift card.");
        }

        // Security invariant: never persist or expose full gift card code or PIN in MCP proposal results
        var gc = created.ResultObject;
        return McpProposalResult.Applied(new
        {
            giftCardId = gc.Id,
            maskedCode = giftCardService.MaskCode(gc.Code),
            initialBalance = gc.InitialBalance,
            currencyCode = gc.CurrencyCode,
            status = gc.Status.ToString()
        });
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
