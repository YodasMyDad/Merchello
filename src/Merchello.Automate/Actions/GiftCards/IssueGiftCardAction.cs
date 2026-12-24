using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.GiftCards;

[Action(
    MerchelloAutomateConstants.ActionAliases.IssueGiftCard,
    "Issue Gift Card",
    Description = "Issues a new digital gift card with optional recipient details and expiry.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-gift",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Discounts.Write)]
public sealed class IssueGiftCardAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<IssueGiftCardActionSettings, IssueGiftCardActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<IssueGiftCardActionSettings>();
        if (settings.InitialBalance <= 0m)
        {
            return FailValidation("InitialBalance must be greater than zero.");
        }

        if (!TryParseOptionalGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var giftCardService = scope.ServiceProvider.GetRequiredService<IGiftCardService>();

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
            {
                RequestedId = ResolveRecordId(context, "automate-gift-card"),
                InitialBalance = settings.InitialBalance,
                CurrencyCode = string.IsNullOrWhiteSpace(settings.CurrencyCode) ? null : settings.CurrencyCode.Trim().ToUpperInvariant(),
                CardType = GiftCardType.Digital,
                ActivateImmediately = settings.ActivateImmediately,
                IssuedToCustomerId = customerId,
                RecipientEmail = string.IsNullOrWhiteSpace(settings.RecipientEmail) ? null : settings.RecipientEmail.Trim(),
                RecipientName = string.IsNullOrWhiteSpace(settings.RecipientName) ? null : settings.RecipientName.Trim(),
                PersonalMessage = string.IsNullOrWhiteSpace(settings.PersonalMessage) ? null : settings.PersonalMessage.Trim(),
                ExpirationDate = settings.ExpiryDays is > 0 ? DateTime.UtcNow.AddDays(settings.ExpiryDays.Value) : null,
                PerformedBy = FormatActorName(context)
            }, cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, "Failed to issue gift card.");
            }

            LogWarnings(context, result);

            var card = result.ResultObject;
            var masked = string.IsNullOrEmpty(card.Code) || card.Code.Length <= 4 ? "****" : $"****-{card.Code[^4..]}";
            context.LogInfo($"Issued gift card {card.Id} ({masked}) for {card.InitialBalance} {card.CurrencyCode}.");

            return Success(new IssueGiftCardActionOutput
            {
                GiftCardId = card.Id,
                MaskedCode = masked,
                InitialBalance = card.InitialBalance,
                CurrencyCode = card.CurrencyCode,
                Status = card.Status.ToString(),
                RecipientEmail = card.RecipientEmail,
                ExpirationDateUtc = card.ExpirationDate
            });
        }, cancellationToken, context);
    }
}
