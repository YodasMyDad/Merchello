using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Services;

public partial class GiftCardService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    GiftCardFactory giftCardFactory,
    ICurrencyService currencyService,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<MerchelloSettings> settings,
    ILogger<GiftCardService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null) : IGiftCardService
{
    private const string GenericInvalidCardMessage = "Gift card code or PIN is invalid, expired, or has no remaining balance.";
    private const string PinLockoutMessage = "Too many failed PIN attempts. Please try again later.";
    private const string CodeExistsMessage = "A gift card with this code already exists.";
    private const int MaxCodeLength = 50;

    // With the longest prefix. A shorter code does not show its last four characters.
    private const int MinLengthToFindByLastFour = GiftCardCodeMask.MinSecretLength + 4;
    private static readonly ConcurrentDictionary<Guid, CardLockEntry> CardLocks = new();
    private static readonly GiftCardPinFailureTracker PinFailureTracker = new();

    internal static int ActiveCardLockCount => CardLocks.Count;

    internal static void ResetPinFailureTracking(Guid giftCardId) => PinFailureTracker.Reset(giftCardId);

    public string GenerateCode(string prefix = "GC-") => giftCardFactory.GenerateCode(prefix);

    public string GeneratePin() => giftCardFactory.GeneratePin();

    public string MaskCode(string code) => GiftCardCodeMask.MaskWithPrefix(giftCardFactory.NormalizeCode(code));

    public async Task<bool> HasActiveGiftCardsAsync(CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var hasActive = await scope.ExecuteWithContextAsync(async db =>
            await db.GiftCards
                .ApplyStoreScope(storeContext, g => g.StoreId)
                .AsNoTracking()
                .AnyAsync(
                    g => g.Status == GiftCardStatus.Active &&
                         (g.ExpirationDate == null || g.ExpirationDate > nowUtc),
                    cancellationToken));
        scope.Complete();
        return hasActive;
    }

    private const string IssuedBeforeMessage = "This gift card was already issued by an earlier attempt. Check that the recipient got the email.";

    public async Task<CrudResult<GiftCard>> CreateGiftCardAsync(
        CreateGiftCardParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        if (parameters.InitialBalance <= 0m)
        {
            result.AddErrorMessage("Initial balance must be greater than zero.");
            return result;
        }

        var defaultCurrency = await ResolveStoreCurrencyCodeAsync(cancellationToken);
        var currencyCode = string.IsNullOrWhiteSpace(parameters.CurrencyCode)
            ? defaultCurrency
            : parameters.CurrencyCode.Trim().ToUpperInvariant();
        parameters.CurrencyCode = currencyCode;
        parameters.InitialBalance = currencyService.Round(parameters.InitialBalance, currencyCode);

        string? plainPin = !string.IsNullOrWhiteSpace(parameters.Pin)
            ? parameters.Pin.Trim()
            : parameters.GeneratePin ? giftCardFactory.GeneratePin() : null;

        var code = !string.IsNullOrWhiteSpace(parameters.CustomCode)
            ? giftCardFactory.NormalizeCode(parameters.CustomCode)
            : await GenerateUniqueCodeAsync(parameters.CodePrefix ?? "GC-", cancellationToken);

        // The database would refuse it with a message that repeats the code.
        if (code.Length > MaxCodeLength)
        {
            result.AddErrorMessage($"A gift card code can have at most {MaxCodeLength} characters.");
            return result;
        }

        var card = giftCardFactory.Create(parameters, code, plainPin);
        card.StoreId = storeContext?.GetStampStoreId();
        if (plainPin != null)
        {
            // Transiently carry plaintext PIN in memory only for initial response/email delivery (never persisted to DB).
            card.ExtendedData["_TransientPin"] = plainPin;
        }

        var creatingNotification = new GiftCardCreatingNotification(card);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Gift card creation was cancelled.");
            return result;
        }

        // Remove transient plaintext PIN before DB persistence
        card.ExtendedData.Remove("_TransientPin");

        var saved = false;

        async Task SaveAsync()
        {
            result.Messages.Clear();
            using var scope = efCoreScopeProvider.CreateScope();
            saved = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                if (parameters.IsStillWanted != null)
                {
                    await DeadlockPriority.YieldToOthersAsync(db, cancellationToken);
                    await OrderRowLock.AcquireInvoiceAsync(db, card.SourceInvoiceId.GetValueOrDefault(), cancellationToken);
                }

                if (parameters.ReturnId.HasValue)
                {
                    var existingReturnTx = await db.GiftCardTransactions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(
                            t => t.ReturnId == parameters.ReturnId.Value &&
                                 t.TransactionType == GiftCardTransactionType.Refund,
                            cancellationToken);
                    if (existingReturnTx != null)
                    {
                        var existingReturnCard = await db.GiftCards
                            .AsNoTracking()
                            .FirstOrDefaultAsync(g => g.Id == existingReturnTx.GiftCardId, cancellationToken);
                        if (existingReturnCard != null)
                        {
                            result.ResultObject = existingReturnCard;
                            return false;
                        }
                    }
                }

                if (parameters.RequestedId.HasValue &&
                    await db.GiftCards.AsNoTracking().FirstOrDefaultAsync(g => g.Id == card.Id, cancellationToken) is { } issuedBefore)
                {
                    result.ResultObject = issuedBefore;
                    result.AddWarningMessage(IssuedBeforeMessage);
                    return false;
                }

                if (card.SourceInvoiceId.HasValue &&
                    card.SourceLineItemId.HasValue &&
                    card.IssuanceIndex.HasValue)
                {
                    var existingIssued = await db.GiftCards
                        .AsNoTracking()
                        .FirstOrDefaultAsync(g =>
                            g.SourceInvoiceId == card.SourceInvoiceId.Value &&
                            g.SourceLineItemId == card.SourceLineItemId.Value &&
                            g.IssuanceIndex == card.IssuanceIndex.Value,
                            cancellationToken);
                    if (existingIssued != null)
                    {
                        result.ResultObject = existingIssued;
                        result.AddWarningMessage("Gift card already issued for this order line item.");
                        return false;
                    }
                }

                if (parameters.IsStillWanted != null && !await parameters.IsStillWanted(db, cancellationToken))
                {
                    result.AddWarningMessage("The gift card was not issued, because its order or payment changed.");
                    return false;
                }

                await LockCodeAsync(db, card.Code, cancellationToken);
                var exists = await ApplyStoreFilter(db.GiftCards).AnyAsync(g => g.Code == card.Code, cancellationToken);
                if (exists)
                {
                    result.AddErrorMessage(CodeExistsMessage);
                    return false;
                }

                db.GiftCards.Add(card);
                if (card.Status == GiftCardStatus.Active)
                {
                    var tx = giftCardFactory.CreateTransaction(
                        card.Id,
                        parameters.ReturnId.HasValue ? GiftCardTransactionType.Refund : GiftCardTransactionType.Activation,
                        card.InitialBalance,
                        card.CurrentBalance,
                        invoiceId: card.SourceInvoiceId,
                        returnId: parameters.ReturnId,
                        description: parameters.ReturnId.HasValue
                            ? (parameters.PersonalMessage ?? "Store credit issued for return")
                            : "Gift card issued and activated",
                        transactionReference: parameters.ReturnId.HasValue
                            ? $"return-credit-{parameters.ReturnId.Value:N}"
                            : null,
                        performedBy: parameters.PerformedBy);
                    db.GiftCardTransactions.Add(tx);
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }

        try
        {
            // A retry must not run inside the scope of a caller, so only a card that has none gets it.
            if (parameters.IsStillWanted == null)
            {
                await SaveAsync();
            }
            else
            {
                await TransientDatabaseRetry.ExecuteAsync(SaveAsync, logger, "Issuing a purchased gift card", cancellationToken);
            }

            if (!saved)
            {
                return result;
            }
        }
        catch (DbUpdateException ex)
        {
            if (parameters.ReturnId.HasValue)
            {
                using var returnLookupScope = efCoreScopeProvider.CreateScope();
                var concurrentReturnCard = await returnLookupScope.ExecuteWithContextAsync(async db =>
                {
                    var existingReturnTx = await db.GiftCardTransactions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(
                            t => t.ReturnId == parameters.ReturnId.Value &&
                                 t.TransactionType == GiftCardTransactionType.Refund,
                            cancellationToken);
                    if (existingReturnTx == null)
                    {
                        return null;
                    }

                    return await db.GiftCards
                        .AsNoTracking()
                        .FirstOrDefaultAsync(g => g.Id == existingReturnTx.GiftCardId, cancellationToken);
                });
                returnLookupScope.Complete();

                if (concurrentReturnCard != null)
                {
                    result.ResultObject = concurrentReturnCard;
                    return result;
                }
            }

            if (parameters.RequestedId.HasValue && await GetGiftCardAsync(card.Id, cancellationToken) is { } issuedMeanwhile)
            {
                result.ResultObject = issuedMeanwhile;
                result.AddWarningMessage(IssuedBeforeMessage);
                return result;
            }

            if (card.SourceInvoiceId.HasValue &&
                card.SourceLineItemId.HasValue &&
                card.IssuanceIndex.HasValue)
            {
                using var lookupScope = efCoreScopeProvider.CreateScope();
                var concurrentIssued = await lookupScope.ExecuteWithContextAsync(async db =>
                    await db.GiftCards
                        .AsNoTracking()
                        .FirstOrDefaultAsync(g =>
                            g.SourceInvoiceId == card.SourceInvoiceId.Value &&
                            g.SourceLineItemId == card.SourceLineItemId.Value &&
                            g.IssuanceIndex == card.IssuanceIndex.Value,
                            cancellationToken));
                lookupScope.Complete();

                if (concurrentIssued != null)
                {
                    logger.LogInformation(
                        "Concurrent gift card issuance detected for invoice {InvoiceId}, line item {LineItemId}, slot {IssuanceIndex}; returning existing card {GiftCardId}.",
                        card.SourceInvoiceId,
                        card.SourceLineItemId,
                        card.IssuanceIndex,
                        concurrentIssued.Id);
                    result.ResultObject = concurrentIssued;
                    result.AddWarningMessage("Gift card already issued for this order line item.");
                    return result;
                }
            }

            // The message of a duplicate repeats the code, and whoever reads a code can spend the card.
            if (IsDuplicate(ex))
            {
                logger.LogWarning("Gift card {GiftCardId} was not created: its code is already used.", card.Id);
                result.AddErrorMessage(CodeExistsMessage);
                return result;
            }

            logger.LogError(ex, "Gift card {GiftCardId} could not be saved.", card.Id);
            result.AddErrorMessage("The gift card could not be saved. Please try again.");
            return result;
        }

        if (plainPin != null)
        {
            card.ExtendedData["_TransientPin"] = plainPin;
        }

        if (parameters.ReturnId.HasValue)
        {
            card.ExtendedData["_TransientReturnId"] = parameters.ReturnId.Value.ToString("D");
        }

        await notificationPublisher.PublishAsync(new GiftCardCreatedNotification(card), cancellationToken);
        if (card.Status == GiftCardStatus.Active)
        {
            await notificationPublisher.PublishAsync(new GiftCardActivatedNotification(card), cancellationToken);
        }

        result.ResultObject = card;
        return result;
    }

    public async Task<CrudResult<List<GiftCard>>> BulkGenerateAsync(
        BulkGenerateGiftCardsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<List<GiftCard>>();
        if (parameters.Count < 1 || parameters.Count > 500)
        {
            result.AddErrorMessage("Bulk generation count must be between 1 and 500.");
            return result;
        }

        if (parameters.InitialBalance <= 0m)
        {
            result.AddErrorMessage("Initial balance must be greater than zero.");
            return result;
        }

        if (giftCardFactory.GenerateCode(parameters.CodePrefix ?? "GC-").Length > MaxCodeLength)
        {
            result.AddErrorMessage($"A gift card code can have at most {MaxCodeLength} characters. Use a shorter prefix.");
            return result;
        }

        var batchNumber = string.IsNullOrWhiteSpace(parameters.BatchNumber)
            ? $"BATCH-{DateTime.UtcNow:yyyyMMddHHmmss}"
            : parameters.BatchNumber.Trim();
        var defaultCurrency = await ResolveStoreCurrencyCodeAsync(cancellationToken);
        var currencyCode = string.IsNullOrWhiteSpace(parameters.CurrencyCode)
            ? defaultCurrency
            : parameters.CurrencyCode.Trim().ToUpperInvariant();
        var roundedBalance = currencyService.Round(parameters.InitialBalance, currencyCode);

        var cards = new List<GiftCard>(parameters.Count);
        var transientPins = new Dictionary<Guid, string>();
        var generatedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < parameters.Count; i++)
        {
            string code;
            do
            {
                code = giftCardFactory.GenerateCode(parameters.CodePrefix ?? "GC-");
            } while (!generatedCodes.Add(code));

            var plainPin = parameters.GeneratePin ? giftCardFactory.GeneratePin() : null;
            var card = giftCardFactory.Create(new CreateGiftCardParameters
            {
                InitialBalance = roundedBalance,
                CurrencyCode = currencyCode,
                CardType = parameters.CardType,
                IsReloadable = parameters.IsReloadable,
                ActivateImmediately = parameters.ActivateImmediately,
                ExpirationDate = parameters.ExpirationDate,
                BatchNumber = batchNumber,
                PerformedBy = parameters.PerformedBy
            }, code, plainPin);

            if (plainPin != null)
            {
                transientPins[card.Id] = plainPin;
            }

            card.StoreId = storeContext?.GetStampStoreId();
            cards.Add(card);
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                foreach (var card in cards)
                {
                    // Never allow plaintext PINs in ExtendedData while tracked by EF Core
                    card.ExtendedData.Remove("_TransientPin");

                    db.GiftCards.Add(card);
                    if (card.Status == GiftCardStatus.Active)
                    {
                        db.GiftCardTransactions.Add(giftCardFactory.CreateTransaction(
                            card.Id,
                            GiftCardTransactionType.Activation,
                            card.InitialBalance,
                            card.CurrentBalance,
                            description: $"Bulk generated ({batchNumber})",
                            performedBy: parameters.PerformedBy));
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        // Attach one-time transient PINs purely in memory AFTER the DB scope has committed and closed
        foreach (var card in cards)
        {
            if (transientPins.TryGetValue(card.Id, out var plainPin))
            {
                card.ExtendedData["_TransientPin"] = plainPin;
            }
        }

        result.ResultObject = cards;
        return result;
    }

    public async Task<CrudResult<GiftCard>> ActivateGiftCardAsync(
        Guid giftCardId,
        string? performedBy = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        var card = await GetGiftCardAsync(giftCardId, cancellationToken);
        if (card == null)
        {
            result.AddErrorMessage("Gift card not found.");
            return result;
        }

        if (card.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired)
        {
            result.AddErrorMessage($"Cannot activate a gift card in {card.Status} status.");
            return result;
        }

        if (card.Status == GiftCardStatus.Active)
        {
            result.ResultObject = card;
            return result;
        }

        var activatingNotification = new GiftCardActivatingNotification(card);
        if (await notificationPublisher.PublishCancelableAsync(activatingNotification, cancellationToken))
        {
            result.AddErrorMessage(activatingNotification.CancelReason ?? "Gift card activation was cancelled.");
            return result;
        }

        GiftCard? updated = null;
        using (await AcquireCardLockAsync(giftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        updated = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == giftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                return null;
                            }

                            if (tracked.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired)
                            {
                                result.AddErrorMessage($"Cannot activate a gift card in {tracked.Status} status.");
                                return null;
                            }

                            if (tracked.Status == GiftCardStatus.Active)
                            {
                                return tracked;
                            }

                            tracked.Status = tracked.CurrentBalance > 0m ? GiftCardStatus.Active : GiftCardStatus.Depleted;
                            GiftCardDisputeSuspension.Clear(tracked);
                            GiftCardRefundDecision.Write(
                                tracked.ExtendedData,
                                tracked.SourceInvoiceId is { } invoiceId
                                    ? await db.Payments
                                        .Where(p => p.InvoiceId == invoiceId)
                                        .Where(PurchasedGiftCardRefunds.IsReturnedMoney)
                                        .Select(p => p.Id)
                                        .ToListAsync(cancellationToken)
                                    : []);
                            tracked.ActivationDate ??= DateTime.UtcNow;
                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            db.GiftCardTransactions.Add(giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Activation,
                                0m,
                                tracked.CurrentBalance,
                                description: "Gift card activated",
                                performedBy: performedBy));

                            await db.SaveChangesAsync(cancellationToken);
                            return tracked;
                        });
                        if (updated != null)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict activating gift card {GiftCardId}; retrying attempt {Attempt}", giftCardId, attempt + 1);
                }
            }
        }

        if (updated == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card not found.");
            }

            return result;
        }

        await notificationPublisher.PublishAsync(new GiftCardActivatedNotification(updated), cancellationToken);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<GiftCard>> SuspendGiftCardAsync(
        Guid giftCardId,
        string? reason,
        string? performedBy = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        GiftCard? updated = null;
        using (await AcquireCardLockAsync(giftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        updated = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == giftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                result.AddErrorMessage("Gift card not found.");
                                return null;
                            }

                            if (tracked.Status == GiftCardStatus.Cancelled)
                            {
                                result.AddErrorMessage("Cannot suspend a cancelled gift card.");
                                return null;
                            }

                            // From now on somebody else than a dispute wants this card suspended.
                            tracked.Status = GiftCardStatus.Suspended;
                            GiftCardDisputeSuspension.Clear(tracked);
                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                            db.GiftCardTransactions.Add(giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Adjustment,
                                0m,
                                tracked.CurrentBalance,
                                description: string.IsNullOrWhiteSpace(reason) ? "Gift card suspended" : $"Suspended: {reason.Trim()}",
                                performedBy: performedBy));

                            await db.SaveChangesAsync(cancellationToken);
                            return tracked;
                        });

                        if (updated != null)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict suspending gift card {GiftCardId}; retrying attempt {Attempt}", giftCardId, attempt + 1);
                }
            }
        }

        if (updated == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            }

            return result;
        }

        await notificationPublisher.PublishAsync(new GiftCardSuspendedNotification(updated, reason), cancellationToken);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<GiftCard>> CancelGiftCardAsync(
        Guid giftCardId,
        string? reason,
        string? performedBy = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        GiftCard? updated = null;
        using (await AcquireCardLockAsync(giftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        updated = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == giftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                result.AddErrorMessage("Gift card not found.");
                                return null;
                            }

                            var previousBalance = tracked.CurrentBalance;
                            tracked.Status = GiftCardStatus.Cancelled;
                            GiftCardDisputeSuspension.Clear(tracked);
                            tracked.CurrentBalance = 0m;
                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            db.GiftCardTransactions.Add(giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Cancellation,
                                -previousBalance,
                                0m,
                                description: string.IsNullOrWhiteSpace(reason) ? "Gift card cancelled" : $"Cancelled: {reason.Trim()}",
                                performedBy: performedBy));

                            await db.SaveChangesAsync(cancellationToken);
                            return tracked;
                        });

                        if (updated != null)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict cancelling gift card {GiftCardId}; retrying attempt {Attempt}", giftCardId, attempt + 1);
                }
            }
        }

        if (updated == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            }

            return result;
        }

        await notificationPublisher.PublishAsync(new GiftCardCancelledNotification(updated, reason), cancellationToken);
        result.ResultObject = updated;
        return result;
    }

    public async Task<GiftCardRedemptionResult> RedeemAsync(
        RedeemGiftCardParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parameters.Code) || parameters.Amount <= 0m)
        {
            return GiftCardRedemptionResult.Failed(GenericInvalidCardMessage);
        }

        var normalizedCode = giftCardFactory.NormalizeCode(parameters.Code);
        var cardSnapshot = await GetGiftCardByCodeAsync(normalizedCode, cancellationToken);
        if (cardSnapshot == null)
        {
            return GiftCardRedemptionResult.Failed(GenericInvalidCardMessage);
        }

        GiftCardRedemptionResult? outcome = null;
        var wasIdempotentReplay = false;
        using (await AcquireCardLockAsync(cardSnapshot.Id, cancellationToken))
        {
            var pinError = string.Empty;
            if (!parameters.IsPinPreVerified &&
                !TryVerifyPinWithThrottle(cardSnapshot, parameters.Pin, out pinError))
            {
                return GiftCardRedemptionResult.Failed(pinError);
            }

            var now = DateTime.UtcNow;
            var redeemingNotification = new GiftCardRedeemingNotification(cardSnapshot, parameters.Amount, parameters.InvoiceId);
            if (await notificationPublisher.PublishCancelableAsync(redeemingNotification, cancellationToken))
            {
                return GiftCardRedemptionResult.Failed(redeemingNotification.CancelReason ?? "Gift card redemption was cancelled.");
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    wasIdempotentReplay = false;
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        outcome = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await db.GiftCards.FirstOrDefaultAsync(g => g.Id == cardSnapshot.Id, cancellationToken);
                            if (tracked == null)
                            {
                                return GiftCardRedemptionResult.Failed(GenericInvalidCardMessage);
                            }

                            // Idempotency check on TransactionReference
                            if (!string.IsNullOrWhiteSpace(parameters.TransactionReference))
                            {
                                var existingTx = await db.GiftCardTransactions
                                    .AsNoTracking()
                                    .FirstOrDefaultAsync(
                                        t => t.GiftCardId == tracked.Id &&
                                             t.TransactionType == GiftCardTransactionType.Redemption &&
                                             t.TransactionReference == parameters.TransactionReference,
                                        cancellationToken);
                                if (existingTx != null)
                                {
                                    wasIdempotentReplay = true;
                                    return new GiftCardRedemptionResult
                                    {
                                        Success = true,
                                        GiftCard = tracked,
                                        Transaction = existingTx,
                                        AmountRedeemed = Math.Abs(existingTx.Amount),
                                        RemainingBalance = tracked.CurrentBalance
                                    };
                                }
                            }

                            if (!IsRedeemable(tracked, now))
                            {
                                return GiftCardRedemptionResult.Failed(GenericInvalidCardMessage);
                            }

                            if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode) &&
                                !string.Equals(tracked.CurrencyCode, parameters.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                return GiftCardRedemptionResult.Failed(
                                    $"Gift card currency ({tracked.CurrencyCode}) does not match order currency ({parameters.CurrencyCode}).");
                            }

                            var requested = currencyService.Round(parameters.Amount, tracked.CurrencyCode);
                            var debitAmount = Math.Min(requested, tracked.CurrentBalance);
                            if (debitAmount <= 0m)
                            {
                                return GiftCardRedemptionResult.Failed(GenericInvalidCardMessage);
                            }

                            tracked.CurrentBalance = currencyService.Round(tracked.CurrentBalance - debitAmount, tracked.CurrencyCode);
                            if (tracked.CurrentBalance <= 0m)
                            {
                                tracked.CurrentBalance = 0m;
                                tracked.Status = GiftCardStatus.Depleted;
                            }

                            tracked.DateUpdated = now;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            var tx = giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Redemption,
                                -debitAmount,
                                tracked.CurrentBalance,
                                invoiceId: parameters.InvoiceId,
                                paymentId: parameters.PaymentId,
                                description: parameters.Description ?? "Redeemed at checkout",
                                transactionReference: parameters.TransactionReference,
                                performedBy: parameters.PerformedBy);

                            db.GiftCardTransactions.Add(tx);
                            await db.SaveChangesAsync(cancellationToken);

                            return new GiftCardRedemptionResult
                            {
                                Success = true,
                                GiftCard = tracked,
                                Transaction = tx,
                                AmountRedeemed = debitAmount,
                                RemainingBalance = tracked.CurrentBalance
                            };
                        });

                        if (outcome.Success)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict redeeming gift card {GiftCardId}; retrying attempt {Attempt}", cardSnapshot.Id, attempt + 1);
                }
            }
        }

        if (outcome == null)
        {
            return GiftCardRedemptionResult.Failed("Gift card balance was updated concurrently. Please try again.");
        }

        if (outcome.Success && !wasIdempotentReplay && outcome.GiftCard != null && outcome.Transaction != null)
        {
            await notificationPublisher.PublishAsync(
                new GiftCardRedeemedNotification(outcome.GiftCard, outcome.Transaction),
                cancellationToken);
        }

        return outcome;
    }

    public async Task<CrudResult<GiftCard>> ReloadAsync(
        ReloadGiftCardParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        if (parameters.Amount <= 0m)
        {
            result.AddErrorMessage("Reload amount must be greater than zero.");
            return result;
        }

        var snapshot = await GetGiftCardAsync(parameters.GiftCardId, cancellationToken);
        if (snapshot == null)
        {
            result.AddErrorMessage("Gift card not found.");
            return result;
        }

        if (!snapshot.IsReloadable)
        {
            result.AddErrorMessage("This gift card is not reloadable.");
            return result;
        }

        if (snapshot.Status is GiftCardStatus.Cancelled or GiftCardStatus.Suspended or GiftCardStatus.Expired)
        {
            result.AddErrorMessage($"Cannot reload a gift card in {snapshot.Status} status.");
            return result;
        }

        if (snapshot.ExpirationDate.HasValue && snapshot.ExpirationDate.Value <= DateTime.UtcNow)
        {
            result.AddErrorMessage("Cannot reload an expired gift card.");
            return result;
        }

        var reloading = new GiftCardReloadingNotification(snapshot, parameters.Amount);
        if (await notificationPublisher.PublishCancelableAsync(reloading, cancellationToken))
        {
            result.AddErrorMessage(reloading.CancelReason ?? "Gift card reload was cancelled.");
            return result;
        }

        GiftCard? updated = null;
        GiftCardTransaction? tx = null;
        var wasIdempotentReplay = false;
        using (await AcquireCardLockAsync(parameters.GiftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    wasIdempotentReplay = false;
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == parameters.GiftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                result.AddErrorMessage("Gift card not found.");
                                return false;
                            }

                            // Idempotency check on TransactionReference prevents duplicate balance minting on retries
                            if (!string.IsNullOrWhiteSpace(parameters.TransactionReference))
                            {
                                var existingReload = await db.GiftCardTransactions
                                    .AsNoTracking()
                                    .FirstOrDefaultAsync(
                                        t => t.GiftCardId == tracked.Id &&
                                             t.TransactionType == GiftCardTransactionType.Reload &&
                                             t.TransactionReference == parameters.TransactionReference,
                                        cancellationToken);
                                if (existingReload != null)
                                {
                                    updated = tracked;
                                    tx = existingReload;
                                    wasIdempotentReplay = true;
                                    return true;
                                }
                            }

                            // Authoritatively re-validate state inside the card lock to eliminate TOCTOU resurrection
                            if (!tracked.IsReloadable)
                            {
                                result.AddErrorMessage("This gift card is not reloadable.");
                                return false;
                            }

                            if (tracked.Status is GiftCardStatus.Cancelled or GiftCardStatus.Suspended or GiftCardStatus.Expired)
                            {
                                result.AddErrorMessage($"Cannot reload a gift card in {tracked.Status} status.");
                                return false;
                            }

                            if (tracked.ExpirationDate.HasValue && tracked.ExpirationDate.Value <= DateTime.UtcNow)
                            {
                                result.AddErrorMessage("Cannot reload an expired gift card.");
                                return false;
                            }

                            var credit = currencyService.Round(parameters.Amount, tracked.CurrencyCode);
                            tracked.CurrentBalance = currencyService.Round(tracked.CurrentBalance + credit, tracked.CurrencyCode);
                            if (tracked.Status == GiftCardStatus.Depleted)
                            {
                                tracked.Status = GiftCardStatus.Active;
                            }

                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            tx = giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Reload,
                                credit,
                                tracked.CurrentBalance,
                                description: parameters.Description ?? "Gift card reloaded",
                                transactionReference: parameters.TransactionReference,
                                performedBy: parameters.PerformedBy);
                            db.GiftCardTransactions.Add(tx);
                            await db.SaveChangesAsync(cancellationToken);
                            updated = tracked;
                            return true;
                        });

                        if (ok)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict reloading gift card {GiftCardId}; retrying attempt {Attempt}", parameters.GiftCardId, attempt + 1);
                }
            }
        }

        if (updated == null || tx == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            }

            return result;
        }

        if (!wasIdempotentReplay)
        {
            await notificationPublisher.PublishAsync(new GiftCardReloadedNotification(updated, tx), cancellationToken);
        }

        result.ResultObject = updated;
        return result;
    }

    public Task<CrudResult<GiftCard>> RefundToGiftCardAsync(
        RefundToGiftCardParameters parameters,
        CancellationToken cancellationToken = default) =>
        parameters.IsReversal ? ReverseRedemptionAsync(parameters, cancellationToken) : CreditAsync(parameters, cancellationToken);

    private async Task<CrudResult<GiftCard>> CreditAsync(
        RefundToGiftCardParameters parameters,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<GiftCard>();
        if (parameters.Amount <= 0m)
        {
            result.AddErrorMessage("Refund amount must be greater than zero.");
            return result;
        }

        GiftCard? updated = null;
        GiftCardTransaction? tx = null;
        var wasIdempotentReplay = false;
        using (await AcquireCardLockAsync(parameters.GiftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    wasIdempotentReplay = false;
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await (parameters.IsReversal ? db.GiftCards : ApplyStoreFilter(db.GiftCards))
                                .FirstOrDefaultAsync(g => g.Id == parameters.GiftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                result.AddErrorMessage("Gift card not found.");
                                return false;
                            }

                            // Idempotency check on TransactionReference prevents duplicate balance minting on retries
                            if (!string.IsNullOrWhiteSpace(parameters.TransactionReference))
                            {
                                var existingRefund = await db.GiftCardTransactions
                                    .AsNoTracking()
                                    .FirstOrDefaultAsync(
                                        t => t.GiftCardId == tracked.Id &&
                                             t.TransactionType == GiftCardTransactionType.Refund &&
                                             t.TransactionReference == parameters.TransactionReference,
                                        cancellationToken);
                                if (existingRefund != null)
                                {
                                    updated = tracked;
                                    tx = existingRefund;
                                    wasIdempotentReplay = true;
                                    return true;
                                }
                            }

                            // Money that never paid for anything also goes back to a suspended card. The card stays suspended.
                            if (tracked.Status is GiftCardStatus.Cancelled or GiftCardStatus.Expired ||
                                (tracked.Status == GiftCardStatus.Suspended && !parameters.IsReversal))
                            {
                                result.AddErrorMessage($"Cannot refund to a {tracked.Status.ToString().ToLowerInvariant()} gift card.");
                                return false;
                            }

                            if (tracked.ExpirationDate.HasValue && tracked.ExpirationDate.Value <= DateTime.UtcNow)
                            {
                                result.AddErrorMessage("Cannot refund to an expired gift card.");
                                return false;
                            }

                            var credit = currencyService.Round(parameters.Amount, tracked.CurrencyCode);
                            tracked.CurrentBalance = currencyService.Round(tracked.CurrentBalance + credit, tracked.CurrencyCode);
                            if (tracked.Status == GiftCardStatus.Depleted &&
                                (!tracked.ExpirationDate.HasValue || tracked.ExpirationDate.Value > DateTime.UtcNow))
                            {
                                tracked.Status = GiftCardStatus.Active;
                            }

                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            tx = giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Refund,
                                credit,
                                tracked.CurrentBalance,
                                invoiceId: parameters.InvoiceId,
                                paymentId: parameters.PaymentId,
                                returnId: parameters.ReturnId,
                                description: parameters.Description ?? "Refunded back to gift card",
                                transactionReference: parameters.TransactionReference,
                                performedBy: parameters.PerformedBy);
                            db.GiftCardTransactions.Add(tx);
                            await db.SaveChangesAsync(cancellationToken);
                            updated = tracked;
                            return true;
                        });

                        if (ok)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict refunding gift card {GiftCardId}; retrying attempt {Attempt}", parameters.GiftCardId, attempt + 1);
                }
                catch (DbUpdateException) when (!string.IsNullOrWhiteSpace(parameters.TransactionReference) || parameters.ReturnId.HasValue)
                {
                    // Replay lookup if a concurrent node already inserted this idempotent refund transaction
                    using var lookupScope = efCoreScopeProvider.CreateScope();
                    var (replayCard, replayTx) = await lookupScope.ExecuteWithContextAsync(async db =>
                    {
                        var existingTx = !string.IsNullOrWhiteSpace(parameters.TransactionReference)
                            ? await db.GiftCardTransactions
                                .AsNoTracking()
                                .FirstOrDefaultAsync(
                                    t => t.GiftCardId == parameters.GiftCardId &&
                                         t.TransactionType == GiftCardTransactionType.Refund &&
                                         t.TransactionReference == parameters.TransactionReference,
                                    cancellationToken)
                            : await db.GiftCardTransactions
                                .AsNoTracking()
                                .FirstOrDefaultAsync(
                                    t => t.ReturnId == parameters.ReturnId &&
                                         t.TransactionType == GiftCardTransactionType.Refund,
                                    cancellationToken);

                        if (existingTx == null)
                        {
                            return ((GiftCard?)null, (GiftCardTransaction?)null);
                        }

                        var existingCard = await db.GiftCards
                            .AsNoTracking()
                            .FirstOrDefaultAsync(g => g.Id == existingTx.GiftCardId, cancellationToken);
                        return (existingCard, existingTx);
                    });
                    lookupScope.Complete();

                    if (replayCard != null && replayTx != null)
                    {
                        updated = replayCard;
                        tx = replayTx;
                        wasIdempotentReplay = true;
                        break;
                    }

                    throw;
                }
            }
        }

        if (updated == null || tx == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            }

            return result;
        }

        if (!wasIdempotentReplay)
        {
            await notificationPublisher.PublishAsync(new GiftCardBalanceAdjustedNotification(updated, tx), cancellationToken);
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<CrudResult<GiftCard>> AdjustBalanceAsync(
        AdjustGiftCardBalanceParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<GiftCard>();
        if (parameters.DeltaAmount == 0m)
        {
            result.AddErrorMessage("Adjustment amount cannot be zero.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Reason))
        {
            result.AddErrorMessage("A reason is required for balance adjustments.");
            return result;
        }

        GiftCard? updated = null;
        GiftCardTransaction? tx = null;
        using (await AcquireCardLockAsync(parameters.GiftCardId, cancellationToken))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var tracked = await ApplyStoreFilter(db.GiftCards).FirstOrDefaultAsync(g => g.Id == parameters.GiftCardId, cancellationToken);
                            if (tracked == null)
                            {
                                result.AddErrorMessage("Gift card not found.");
                                return false;
                            }

                            if (tracked.Status == GiftCardStatus.Cancelled)
                            {
                                result.AddErrorMessage("Cannot adjust a cancelled gift card.");
                                return false;
                            }

                            if (tracked.Status == GiftCardStatus.Expired ||
                                (tracked.ExpirationDate.HasValue && tracked.ExpirationDate.Value <= DateTime.UtcNow && parameters.DeltaAmount > 0m))
                            {
                                result.AddErrorMessage("Cannot adjust an expired gift card.");
                                return false;
                            }

                            var delta = currencyService.Round(parameters.DeltaAmount, tracked.CurrencyCode);
                            var nextBalance = currencyService.Round(tracked.CurrentBalance + delta, tracked.CurrencyCode);
                            if (nextBalance < 0m)
                            {
                                result.AddErrorMessage("Adjustment would result in a negative balance.");
                                return false;
                            }

                            tracked.CurrentBalance = nextBalance;
                            if (nextBalance == 0m && tracked.Status == GiftCardStatus.Active)
                            {
                                tracked.Status = GiftCardStatus.Depleted;
                            }
                            else if (nextBalance > 0m && tracked.Status == GiftCardStatus.Depleted &&
                                     (!tracked.ExpirationDate.HasValue || tracked.ExpirationDate.Value > DateTime.UtcNow))
                            {
                                tracked.Status = GiftCardStatus.Active;
                            }

                            tracked.DateUpdated = DateTime.UtcNow;
                            tracked.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                            tx = giftCardFactory.CreateTransaction(
                                tracked.Id,
                                GiftCardTransactionType.Adjustment,
                                delta,
                                tracked.CurrentBalance,
                                description: parameters.Reason.Trim(),
                                performedBy: parameters.PerformedBy);
                            db.GiftCardTransactions.Add(tx);
                            await db.SaveChangesAsync(cancellationToken);
                            updated = tracked;
                            return true;
                        });

                        if (ok)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 2)
                {
                    logger.LogWarning("Concurrency conflict adjusting gift card {GiftCardId}; retrying attempt {Attempt}", parameters.GiftCardId, attempt + 1);
                }
            }
        }

        if (updated == null || tx == null)
        {
            if (result.Success)
            {
                result.AddErrorMessage("Gift card balance was updated concurrently. Please try again.");
            }

            return result;
        }

        await notificationPublisher.PublishAsync(new GiftCardBalanceAdjustedNotification(updated, tx), cancellationToken);
        result.ResultObject = updated;
        return result;
    }

    public async Task<CheckGiftCardBalanceResult> CheckBalanceAsync(
        string code,
        string? pin = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return CheckGiftCardBalanceResult.Invalid(GenericInvalidCardMessage);
        }

        var card = await GetGiftCardByCodeAsync(code, cancellationToken);
        if (card == null)
        {
            return CheckGiftCardBalanceResult.Invalid(GenericInvalidCardMessage);
        }

        if (HasStoredPin(card))
        {
            using (await AcquireCardLockAsync(card.Id, cancellationToken))
            {
                if (!TryVerifyPinWithThrottle(card, pin, out var pinError))
                {
                    return CheckGiftCardBalanceResult.Invalid(pinError);
                }
            }
        }

        var now = DateTime.UtcNow;
        if (!IsRedeemable(card, now))
        {
            return CheckGiftCardBalanceResult.Invalid(GenericInvalidCardMessage);
        }

        return new CheckGiftCardBalanceResult
        {
            IsValid = true,
            GiftCardId = card.Id,
            MaskedCode = MaskCode(card.Code),
            CurrentBalance = card.CurrentBalance,
            CurrencyCode = card.CurrencyCode,
            Status = card.Status,
            CardType = card.CardType,
            ExpirationDate = card.ExpirationDate
        };
    }

    public async Task<bool> ValidateCodeAsync(string code, string? pin = null, CancellationToken cancellationToken = default)
    {
        var check = await CheckBalanceAsync(code, pin, cancellationToken);
        return check.IsValid;
    }

    public async Task<GiftCard?> GetGiftCardAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var card = await scope.ExecuteWithContextAsync(async db =>
            await ApplyStoreFilter(db.GiftCards.AsNoTracking())
                .Include(g => g.Transactions)
                .AsSplitQuery()
                .FirstOrDefaultAsync(g => g.Id == id, cancellationToken));
        scope.Complete();
        return card;
    }

    public async Task<GiftCard?> GetGiftCardByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        var normalized = giftCardFactory.NormalizeCode(code);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var card = await scope.ExecuteWithContextAsync(async db =>
            await ApplyStoreFilter(db.GiftCards.AsNoTracking())
                .FirstOrDefaultAsync(g => g.Code == normalized, cancellationToken));
        scope.Complete();
        return card;
    }

    public async Task<List<GiftCard>> GetGiftCardsForCustomerAsync(
        Guid customerId,
        string? customerEmail = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedEmail = string.IsNullOrWhiteSpace(customerEmail) ? null : customerEmail.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var cards = await scope.ExecuteWithContextAsync(async db =>
            await ApplyStoreFilter(db.GiftCards.AsNoTracking())
                .Where(g =>
                    g.IssuedToCustomerId == customerId ||
                    (g.IssuedToCustomerId == null && normalizedEmail != null && g.RecipientEmail != null && g.RecipientEmail.ToLower() == normalizedEmail))
                .OrderByDescending(g => g.DateCreated)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return cards
            .Where(g => g.IssuedToCustomerId == customerId || EmailAddressMatch.IsSame(g.RecipientEmail, normalizedEmail))
            .ToList();
    }

    public async Task<List<GiftCard>> GetAvailableStoreCreditForCustomerAsync(
        Guid customerId,
        string currencyCode,
        CancellationToken cancellationToken = default)
    {
        if (customerId == Guid.Empty || string.IsNullOrWhiteSpace(currencyCode))
        {
            return [];
        }

        var normalizedCurrency = currencyCode.Trim().ToUpperInvariant();
        var nowUtc = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var candidates = await scope.ExecuteWithContextAsync(async db =>
            await ApplyStoreFilter(db.GiftCards.AsNoTracking())
                .Where(g =>
                    g.IssuedToCustomerId == customerId &&
                    g.CardType == GiftCardType.StoreCredit &&
                    g.Status == GiftCardStatus.Active &&
                    g.CurrencyCode == normalizedCurrency)
                .ToListAsync(cancellationToken));
        scope.Complete();

        // Filter CurrentBalance > 0 and PIN-free status in memory (SQLite-safe: avoids ef_compare decimal filter)
        return candidates
            .Where(g =>
                IsRedeemable(g, nowUtc) &&
                string.IsNullOrWhiteSpace(g.PinHash) &&
                string.IsNullOrWhiteSpace(g.Pin))
            .OrderBy(g => g.ExpirationDate ?? DateTime.MaxValue)
            .ThenBy(g => g.DateCreated)
            .ThenBy(g => g.Id)
            .ToList();
    }

    public async Task<PaginatedList<GiftCard>> QueryGiftCardsAsync(
        GiftCardQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var paged = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = ApplyStoreFilter(db.GiftCards.AsNoTracking());

            if (parameters.Status.HasValue)
            {
                query = query.Where(g => g.Status == parameters.Status.Value);
            }

            if (parameters.CardType.HasValue)
            {
                query = query.Where(g => g.CardType == parameters.CardType.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.BatchNumber))
            {
                var batch = parameters.BatchNumber.Trim();
                query = query.Where(g => g.BatchNumber == batch);
            }

            if (parameters.CustomerId.HasValue)
            {
                var cid = parameters.CustomerId.Value;
                query = query.Where(g => g.IssuedToCustomerId == cid || g.PurchasedByCustomerId == cid);
            }

            if (parameters.SourceInvoiceId.HasValue)
            {
                var sourceInvoiceId = parameters.SourceInvoiceId.Value;
                query = query.Where(g => g.SourceInvoiceId == sourceInvoiceId);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();

                // The whole code, or its last four characters as staff see them ("****-1234"). Any other part would let
                // somebody who sees masked codes find the rest one character at a time.
                var code = giftCardFactory.NormalizeCode(parameters.Search);
                var lastFour = code[(code.LastIndexOf('*') + 1)..].TrimStart('-');
                lastFour = lastFour.Length == 4 ? lastFour : null;
                if (parameters.ExcludeSensitiveCodeSearch)
                {
                    if (parameters.CanSearchCustomerEmail)
                    {
                        query = query.Where(g =>
                            (g.RecipientName != null && g.RecipientName.ToLower().Contains(term)) ||
                            (g.BatchNumber != null && g.BatchNumber.ToLower().Contains(term)));
                    }
                    else
                    {
                        query = query.Where(g =>
                            g.BatchNumber != null && g.BatchNumber.ToLower().Contains(term));
                    }
                }
                else if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(g =>
                        g.Code == code || (lastFour != null && g.Code.Length >= MinLengthToFindByLastFour && g.Code.EndsWith(lastFour)) ||
                        (g.RecipientEmail != null && g.RecipientEmail.ToLower().Contains(term)) ||
                        (g.RecipientName != null && g.RecipientName.ToLower().Contains(term)) ||
                        (g.BatchNumber != null && g.BatchNumber.ToLower().Contains(term)));
                }
                else
                {
                    query = query.Where(g =>
                        g.Code == code || (lastFour != null && g.Code.Length >= MinLengthToFindByLastFour && g.Code.EndsWith(lastFour)) ||
                        (g.BatchNumber != null && g.BatchNumber.ToLower().Contains(term)));
                }
            }

            var totalCount = await query.CountAsync(cancellationToken);
            var items = await query
                .OrderByDescending(g => g.DateCreated)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            return new PaginatedList<GiftCard>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return paged;
    }

    public async Task<List<GiftCard>> GetGiftCardsBySourceInvoiceAsync(
        Guid sourceInvoiceId,
        CancellationToken cancellationToken = default)
    {
        if (sourceInvoiceId == Guid.Empty)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var cards = await scope.ExecuteWithContextAsync(async db =>
            await db.GiftCards
                .AsNoTracking()
                .Where(g => g.SourceInvoiceId == sourceInvoiceId)
                .OrderBy(g => g.SourceLineItemId)
                .ThenBy(g => g.IssuanceIndex)
                .ThenBy(g => g.DateCreated)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return cards;
    }

    public async Task<List<GiftCardTransaction>> GetTransactionsAsync(
        Guid giftCardId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var txs = await scope.ExecuteWithContextAsync(async db =>
        {
            var visible = await ApplyStoreFilter(db.GiftCards)
                .AsNoTracking()
                .AnyAsync(g => g.Id == giftCardId, cancellationToken);
            if (!visible)
            {
                return [];
            }

            return await db.GiftCardTransactions
                .AsNoTracking()
                .Where(t => t.GiftCardId == giftCardId)
                .OrderByDescending(t => t.DateCreated)
                .ToListAsync(cancellationToken);
        });
        scope.Complete();
        return txs;
    }

    public async Task<int> ProcessExpirationsAsync(
        int expiringWarningDays = 7,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var expiredCards = new List<(GiftCard Card, decimal PreviousBalance)>();
        var expiringCards = new List<(GiftCard Card, int DaysLeft)>();

        // Phase 1: Collect candidate IDs in a single short read-only ExecuteWithContextAsync call
        List<Guid> toExpireIds;
        List<Guid> soonExpiringIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (toExpireIds, soonExpiringIds) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var expireList = await ApplyStoreFilter(db.GiftCards)
                    .AsNoTracking()
                    .Where(g =>
                        (g.Status == GiftCardStatus.Active || g.Status == GiftCardStatus.Inactive) &&
                        g.ExpirationDate.HasValue &&
                        g.ExpirationDate.Value <= now)
                    .Select(g => g.Id)
                    .ToListAsync(cancellationToken);

                List<Guid> warnList = [];
                if (expiringWarningDays > 0)
                {
                    var warnCutoff = now.AddDays(expiringWarningDays);
                    if (db.Database.IsSqlite())
                    {
                        // On SQLite (especially under Umbraco's ProfiledDbConnection wrapper), EF Core's decimal
                        // ef_compare SQL function is unavailable. Filter status + date window in SQL and evaluate
                        // the decimal balance predicate in memory.
                        var candidates = await ApplyStoreFilter(db.GiftCards)
                            .AsNoTracking()
                            .Where(g =>
                                g.Status == GiftCardStatus.Active &&
                                g.ExpirationDate.HasValue &&
                                g.ExpirationDate.Value > now &&
                                g.ExpirationDate.Value <= warnCutoff)
                            .Select(g => new { g.Id, g.CurrentBalance })
                            .ToListAsync(cancellationToken);

                        warnList = candidates
                            .Where(g => g.CurrentBalance > 0m)
                            .Select(g => g.Id)
                            .ToList();
                    }
                    else
                    {
                        warnList = await ApplyStoreFilter(db.GiftCards)
                            .AsNoTracking()
                            .Where(g =>
                                g.Status == GiftCardStatus.Active &&
                                g.CurrentBalance > 0m &&
                                g.ExpirationDate.HasValue &&
                                g.ExpirationDate.Value > now &&
                                g.ExpirationDate.Value <= warnCutoff)
                            .Select(g => g.Id)
                            .ToListAsync(cancellationToken);
                    }
                }

                return (expireList, warnList);
            });

            readScope.Complete();
        }

        // Phase 2: Expire each card in an isolated per-card lock + scope with bounded concurrency retry
        // so a single concurrently redeemed card never aborts expiration for the rest of the store batch.
        foreach (var cardId in toExpireIds)
        {
            using (await AcquireCardLockAsync(cardId, cancellationToken))
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        (GiftCard Card, decimal PreviousBalance)? expiredEntry = null;
                        await TransientDatabaseRetry.ExecuteAsync(async () =>
                        {
                            expiredEntry = null;
                            using var scope = efCoreScopeProvider.CreateScope();
                            var committed = await scope.ExecuteWriteWithContextAsync(async db =>
                            {
                                var card = await ApplyStoreFilter(db.GiftCards)
                                    .FirstOrDefaultAsync(g => g.Id == cardId, cancellationToken);
                                if (card == null ||
                                    (card.Status != GiftCardStatus.Active && card.Status != GiftCardStatus.Inactive) ||
                                    !card.ExpirationDate.HasValue ||
                                    card.ExpirationDate.Value > now)
                                {
                                    return false;
                                }

                                var prevBalance = card.CurrentBalance;
                                card.Status = GiftCardStatus.Expired;
                                card.CurrentBalance = 0m;
                                card.DateUpdated = now;
                                card.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                                db.GiftCardTransactions.Add(giftCardFactory.CreateTransaction(
                                    card.Id,
                                    GiftCardTransactionType.Expiration,
                                    -prevBalance,
                                    0m,
                                    description: "Gift card expired automatically",
                                    performedBy: "System"));

                                await db.SaveChangesAsync(cancellationToken);
                                expiredEntry = (card, prevBalance);
                                return true;
                            });

                            if (committed)
                            {
                                scope.Complete();
                            }
                        }, logger, $"Expiring gift card {cardId}", cancellationToken);

                        if (expiredEntry.HasValue)
                        {
                            expiredCards.Add(expiredEntry.Value);
                        }

                        break;
                    }
                    catch (DbUpdateConcurrencyException) when (attempt < 2)
                    {
                        logger.LogWarning(
                            "Concurrency conflict expiring gift card {GiftCardId}; retrying attempt {Attempt}",
                            cardId,
                            attempt + 1);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex,
                            "Skipping gift card {GiftCardId} expiration for now, because it could not be saved; remaining batch continues.",
                            cardId);
                        break;
                    }
                }
            }
        }

        // Phase 3: Mark expiring-soon warnings per card with concurrency isolation
        foreach (var cardId in soonExpiringIds)
        {
            using (await AcquireCardLockAsync(cardId, cancellationToken))
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        (GiftCard Card, int DaysLeft)? expiringEntry = null;
                        await TransientDatabaseRetry.ExecuteAsync(async () =>
                        {
                            expiringEntry = null;
                            using var scope = efCoreScopeProvider.CreateScope();
                            var committed = await scope.ExecuteWriteWithContextAsync(async db =>
                            {
                                var card = await ApplyStoreFilter(db.GiftCards)
                                    .FirstOrDefaultAsync(g => g.Id == cardId, cancellationToken);
                                if (card == null ||
                                    card.Status != GiftCardStatus.Active ||
                                    card.CurrentBalance <= 0m ||
                                    !card.ExpirationDate.HasValue ||
                                    card.ExpirationDate.Value <= now)
                                {
                                    return false;
                                }

                                if (card.ExtendedData.TryGetValue("ExpiryWarningSentUtc", out var sentObj) &&
                                    sentObj.UnwrapJsonElement() != null)
                                {
                                    return false;
                                }

                                card.ExtendedData["ExpiryWarningSentUtc"] = now.ToString("O");
                                card.DateUpdated = now;
                                card.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                                var daysLeft = Math.Max(1, (int)Math.Ceiling((card.ExpirationDate.Value - now).TotalDays));

                                await db.SaveChangesAsync(cancellationToken);
                                expiringEntry = (card, daysLeft);
                                return true;
                            });

                            if (committed)
                            {
                                scope.Complete();
                            }
                        }, logger, $"Marking the expiry warning of gift card {cardId}", cancellationToken);

                        if (expiringEntry.HasValue)
                        {
                            expiringCards.Add(expiringEntry.Value);
                        }

                        break;
                    }
                    catch (DbUpdateConcurrencyException) when (attempt < 2)
                    {
                        logger.LogWarning(
                            "Concurrency conflict marking expiry warning on gift card {GiftCardId}; retrying attempt {Attempt}",
                            cardId,
                            attempt + 1);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex,
                            "Skipping expiry warning on gift card {GiftCardId} for now, because it could not be saved; remaining batch continues.",
                            cardId);
                        break;
                    }
                }
            }
        }

        foreach (var (card, previousBalance) in expiredCards)
        {
            try
            {
                await notificationPublisher.PublishAsync(new GiftCardExpiredNotification(card, previousBalance), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing GiftCardExpiredNotification for gift card {GiftCardId}", card.Id);
            }
        }

        foreach (var (card, daysLeft) in expiringCards)
        {
            try
            {
                await notificationPublisher.PublishAsync(new GiftCardExpiringNotification(card, daysLeft), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing GiftCardExpiringNotification for gift card {GiftCardId}", card.Id);
            }
        }

        return expiredCards.Count;
    }

    /// <summary>
    /// Lets one server at a time save this code, so that the check before it is right. Without it the second one gets a
    /// database error that EF Core logs with the code in it. On SQLite the write scope does this.
    /// </summary>
    private static async Task LockCodeAsync(MerchelloDbContext db, string code, CancellationToken cancellationToken)
    {
        if (OrderRowLock.IsSqlServer(db))
        {
            var resource = $"merchello:gift-card:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)))}";
            await db.Database.ExecuteSqlAsync(
                $"EXEC sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction'",
                cancellationToken);
        }
    }

    private static bool IsDuplicate(DbUpdateException exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is SqlException { Number: 2601 or 2627 } ||
                current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private IQueryable<GiftCard> ApplyStoreFilter(IQueryable<GiftCard> query) =>
        query.ApplyStoreScope(storeContext, g => g.StoreId);

    private static bool IsRedeemable(GiftCard card, DateTime utcNow)
    {
        if (card.Status != GiftCardStatus.Active)
        {
            return false;
        }

        if (card.CurrentBalance <= 0m)
        {
            return false;
        }

        if (card.ActivationDate.HasValue && card.ActivationDate.Value > utcNow)
        {
            return false;
        }

        if (card.ExpirationDate.HasValue && card.ExpirationDate.Value <= utcNow)
        {
            return false;
        }

        return true;
    }

    private async Task<string> GenerateUniqueCodeAsync(string prefix, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 10; i++)
        {
            var candidate = giftCardFactory.GenerateCode(prefix);
            var exists = await GetGiftCardByCodeAsync(candidate, cancellationToken);
            if (exists == null)
            {
                return candidate;
            }
        }

        return giftCardFactory.GenerateCode(prefix, 16);
    }

    private async Task<string> ResolveStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode;
            }
        }

        return string.IsNullOrWhiteSpace(settings.Value.StoreCurrencyCode)
            ? "USD"
            : settings.Value.StoreCurrencyCode;
    }

    private static bool HasStoredPin(GiftCard card) =>
        !string.IsNullOrWhiteSpace(card.PinHash) || !string.IsNullOrWhiteSpace(card.Pin);

    private bool TryVerifyPinWithThrottle(GiftCard card, string? providedPin, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!HasStoredPin(card))
        {
            return true;
        }

        var utcNow = DateTime.UtcNow;
        if (PinFailureTracker.IsLockedOut(card.Id, utcNow))
        {
            logger.LogWarning(
                "Rejected gift card PIN verification for card {GiftCardId} due to temporary PIN lockout.",
                card.Id);
            errorMessage = PinLockoutMessage;
            return false;
        }

        if (!giftCardFactory.VerifyPin(providedPin, card.PinHash, card.Pin))
        {
            var failedAttempts = PinFailureTracker.RecordFailure(card.Id, utcNow);
            if (failedAttempts >= GiftCardPinFailureTracker.DefaultMaxFailedAttempts)
            {
                logger.LogWarning(
                    "Gift card {GiftCardId} reached {FailedAttempts} failed PIN attempts and is temporarily locked out.",
                    card.Id,
                    failedAttempts);
            }

            errorMessage = GenericInvalidCardMessage;
            return false;
        }

        PinFailureTracker.Reset(card.Id);
        return true;
    }

    private static async Task<IDisposable> AcquireCardLockAsync(Guid giftCardId, CancellationToken cancellationToken)
    {
        var entry = AcquireCardLockEntry(giftCardId);
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new CardLockLease(giftCardId, entry);
        }
        catch
        {
            ReleaseCardLockEntry(giftCardId, entry);
            throw;
        }
    }

    private static CardLockEntry AcquireCardLockEntry(Guid giftCardId)
    {
        while (true)
        {
            var entry = CardLocks.GetOrAdd(giftCardId, static _ => new CardLockEntry());
            lock (entry)
            {
                if (entry.RefCount >= 0)
                {
                    entry.RefCount++;
                    return entry;
                }
            }
        }
    }

    private static void ReleaseCardLockEntry(Guid giftCardId, CardLockEntry entry)
    {
        var shouldDispose = false;
        lock (entry)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                entry.RefCount = -1;
                CardLocks.TryRemove(new KeyValuePair<Guid, CardLockEntry>(giftCardId, entry));
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private sealed class CardLockEntry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private sealed class CardLockLease(Guid giftCardId, CardLockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                entry.Semaphore.Release();
            }
            finally
            {
                ReleaseCardLockEntry(giftCardId, entry);
            }
        }
    }
}
