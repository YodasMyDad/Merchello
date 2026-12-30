using System.Collections.Immutable;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <inheritdoc />
/// <remarks>
/// Which subscriptions are missing is read from the order and the subscriptions themselves, so an order from before this
/// record existed is found too. The record on the invoice only adds what is known about the last attempt.
/// </remarks>
public class SubscriptionSetUpService(
    IInvoiceService invoiceService,
    ISubscriptionService subscriptionService,
    ISubscriptionRenewalQuoteService renewalQuoteService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SubscriptionSetUpService> logger,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    ICurrencyService? currencyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPaymentService? paymentService = null,
    IShippingCostResolver? shippingCostResolver = null) : ISubscriptionSetUpService
{
    internal const string HeldVaultedMethodKey = "HeldSubscriptionPaymentMethod";
    private const string NoProviderMessage =
        "The order was not paid with a payment method that can be charged again, so its subscription cannot be set up.";
    private const string CheckProviderMessage =
        "The payment provider may already have this subscription. Look for it there first, then confirm that there is none.";
    private const string NoOwnCardMessage =
        "The buyer was not signed in, and this payment saved no card that can be charged again. The cards in the customer's " +
        "account are not used, because somebody else may have placed the order. Ask the buyer to sign in and order again.";
    private const string RefundMessage =
        "Part of the order was refunded. Set the subscription up if the refund was not for it.";

    private static readonly SemaphoreSlim[] InvoiceProvisioningLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldProvisioningStripes = new();

    public async Task SetUpForPaymentAsync(Payment payment, CancellationToken ct = default)
    {
        // Only start subscriptions on settled, captured primary payments (never refunds, pre-auths, pending, or voided)
        if (!payment.PaymentSuccess ||
            payment.InvoiceId == Guid.Empty ||
            payment.PaymentType != PaymentType.Payment ||
            payment.CaptureStatus is not (PaymentCaptureStatus.Captured or PaymentCaptureStatus.Authorized) ||
            (payment.CaptureStatus == PaymentCaptureStatus.Authorized && payment.PaymentResult?.VaultedMethodDetails is not { Success: true }) ||
            NormalizeAlias(payment.PaymentProviderAlias) == Constants.PaymentProviders.Aliases.Zero)
        {
            return;
        }

        try
        {
            await ExecuteInvoiceLockedAsync(
                payment.InvoiceId,
                async () =>
                {
                    var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
                    if (invoice != null && payment.CaptureStatus == PaymentCaptureStatus.Authorized)
                    {
                        // Staff capture it later, and nobody can say then which card it was
                        if ((await GetMissingLinesAsync(invoice, ct)).Count > 0)
                        {
                            await KeepVaultedMethodAsync(invoice, payment, ct);
                        }
                    }
                    else if (invoice != null)
                    {
                        await SetUpInvoiceAsync(invoice, payment, staffRequest: null, ct);
                    }
                },
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error setting up subscriptions for paid invoice {InvoiceId}", payment.InvoiceId);
        }
    }

    public async Task SetUpForReleasedOrderAsync(Order order, CancellationToken ct = default)
    {
        try
        {
            await ExecuteInvoiceLockedAsync(
                order.InvoiceId,
                async () =>
                {
                    var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
                    if (invoice != null && FindSettlingPayment(invoice) is { } payment)
                    {
                        await SetUpInvoiceAsync(invoice, payment, staffRequest: null, ct);
                    }
                },
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error starting subscriptions for released order {OrderId}", order.Id);
        }
    }

    public async Task<SubscriptionSetUpDto?> GetOutstandingAsync(Guid invoiceId, CancellationToken ct = default)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
        {
            return null;
        }

        var outstanding = new SubscriptionSetUpDto { InvoiceId = invoiceId };
        if (!CanHaveSubscriptions(invoice) || FindSettlingPayment(invoice) is not { } payment)
        {
            return outstanding;
        }

        var record = ReadRecord(invoice);
        foreach (var (_, line) in (await GetMissingLinesAsync(invoice, ct)).Where(x => !LatePaymentHandler.IsHeldForLatePayment(x.Order)))
        {
            var decision = DecideAfterRefunds(invoice, line, payment);
            if (decision is RefundDecision.NotPaid or RefundDecision.GivenBack)
            {
                continue;
            }

            var known = record?.Lines.GetValueOrDefault(line.Id);
            var status = known?.Status
                ?? (decision == RefundDecision.Unclear ? SubscriptionSetUpStatus.Waiting : SubscriptionSetUpStatus.NotStarted);
            var hasProvider = FindProviderPayment(invoice, payment) != null;
            outstanding.Lines.Add(new SubscriptionSetUpLineDto
            {
                LineItemId = line.Id,
                Name = line.Name ?? string.Empty,
                Quantity = line.Quantity,
                Status = status,
                StatusLabel = status.GetStatusLabel(),
                StatusCssClass = status.GetStatusCssClass(),
                Message = !hasProvider
                    ? NoProviderMessage
                    : known?.Message ?? (status == SubscriptionSetUpStatus.Waiting ? RefundMessage : null),
                LastAttemptUtc = known?.DateUtc,
                CanSetUp = hasProvider,
                RequiresProviderCheck = RequiresProviderCheck(known, status)
            });
        }

        return outstanding;
    }

    public async Task<CrudResult<Subscription>> SetUpLineAsync(SetUpSubscriptionParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Subscription>();
        await ExecuteInvoiceLockedAsync(
            parameters.InvoiceId,
            async () =>
            {
                var invoice = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct);
                if (invoice == null)
                {
                    result.AddErrorMessage("Invoice not found.");
                }
                else if (!CanHaveSubscriptions(invoice) || FindSettlingPayment(invoice) is not { } payment)
                {
                    result.AddErrorMessage("The order is not paid, or it was cancelled.");
                }
                else
                {
                    // Staff may close the page while the provider answers. The answer still has to be saved.
                    result = await SetUpInvoiceAsync(invoice, payment, parameters, CancellationToken.None);
                }
            },
            ct);
        return result;
    }

    /// <summary>
    /// Sets up every line that has no subscription yet, or only the one that staff asked for.
    /// </summary>
    private async Task<CrudResult<Subscription>> SetUpInvoiceAsync(
        Invoice invoice,
        Payment payment,
        SetUpSubscriptionParameters? staffRequest,
        CancellationToken ct)
    {
        var result = new CrudResult<Subscription>();
        if (!CanHaveSubscriptions(invoice))
        {
            return result;
        }

        var missing = await GetMissingLinesAsync(invoice, ct);
        var record = ReadRecord(invoice) ?? new SubscriptionSetUpRecord
        {
            // Without a record nobody knows when the first attempt was: the paid period then started with the payment
            FirstAttemptUtc = staffRequest != null ? payment.DateCreated : DateTime.UtcNow
        };
        var lines = missing.Where(x => !LatePaymentHandler.IsHeldForLatePayment(x.Order)).ToList();
        if (lines.Count < missing.Count)
        {
            await KeepVaultedMethodAsync(invoice, payment, ct);
            logger.LogInformation(
                "Subscriptions on invoice {InvoiceId} wait until staff release the order: it is on hold for a late or second payment.",
                invoice.Id);
        }

        if (staffRequest != null)
        {
            lines.RemoveAll(x => x.Line.Id != staffRequest.LineItemId);
            if (lines.Count == 0)
            {
                result.AddErrorMessage("This order line already has a subscription, or its order is on hold or cancelled.");
                return result;
            }
        }

        var due = new List<(Order Order, LineItem Line)>();
        foreach (var entry in lines)
        {
            var known = record.Lines.GetValueOrDefault(entry.Line.Id);
            switch (DecideAfterRefunds(invoice, entry.Line, payment))
            {
                case RefundDecision.NotPaid:
                    // Never start subscriptions on partial payments or split-tender invoices whose balance is still unpaid
                    logger.LogDebug("Subscriptions on invoice {InvoiceId} wait: it is not fully paid yet.", invoice.Id);
                    result.AddErrorMessage("The order is not fully paid.");
                    return result;
                case RefundDecision.GivenBack:
                    result.AddErrorMessage("The money for this subscription was given back, so it cannot be set up.");
                    await KeepStateAsync(
                        invoice, record, entry.Line, SubscriptionSetUpStatus.Refunded, "Its payment was refunded, so it does not start.", ct: ct);
                    continue;
                case RefundDecision.Unclear when staffRequest == null:
                    await KeepVaultedMethodAsync(invoice, payment, ct);
                    if (known == null)
                    {
                        await KeepStateAsync(invoice, record, entry.Line, SubscriptionSetUpStatus.Waiting, RefundMessage, ct: ct);
                    }

                    continue;
            }

            if (staffRequest == null && known is { Status: SubscriptionSetUpStatus.Unknown, IsRetrySafe: false })
            {
                continue; // Another request could make a second subscription, so staff look first
            }

            var status = known?.Status ?? SubscriptionSetUpStatus.NotStarted;
            if (staffRequest is { HasCheckedProvider: false } && RequiresProviderCheck(known, status))
            {
                result.AddErrorMessage(CheckProviderMessage);
                return result;
            }

            due.Add(entry);
        }

        if (due.Count > 0)
        {
            result = await SetUpLinesAsync(invoice, payment, due, record, staffRequest, ct);
        }

        // The card is needed until every subscription that can still start has started
        if (invoice.ExtendedData.ContainsKey(HeldVaultedMethodKey) &&
            missing.All(x => !LatePaymentHandler.IsHeldForLatePayment(x.Order) &&
                             record.Lines.GetValueOrDefault(x.Line.Id) is null or { Status: SubscriptionSetUpStatus.Refunded }))
        {
            await invoiceService.UpdateExtendedDataPropertyAsync(invoice.Id, HeldVaultedMethodKey, null, ct);
        }

        return result;
    }

    private async Task<CrudResult<Subscription>> SetUpLinesAsync(
        Invoice invoice,
        Payment payment,
        List<(Order Order, LineItem Line)> lines,
        SubscriptionSetUpRecord record,
        SetUpSubscriptionParameters? staffRequest,
        CancellationToken ct)
    {
        var result = new CrudResult<Subscription>();
        var providerPayment = FindProviderPayment(invoice, payment);
        if (providerPayment == null)
        {
            logger.LogDebug("Skipping subscriptions on invoice {InvoiceId}: {Reason}", invoice.Id, NoProviderMessage);
            result.AddErrorMessage(NoProviderMessage);
            return result;
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        var returnUrl = await GetReturnUrlAsync(ct);
        var providerAlias = NormalizeAlias(providerPayment.PaymentProviderAlias) is { Length: > 0 } alias
            ? alias
            : Constants.PaymentProviders.Aliases.Manual;
        var savedMethods = savedPaymentMethodService == null
            ? []
            : (await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(invoice.CustomerId, ct))
                .Where(m => string.Equals(m.ProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase))
                .ToList();
        var vaultedMethod = (providerPayment.PaymentResult ?? RestoreVaultedMethod(invoice, providerPayment))?.VaultedMethodDetails;
        var isPlacedWithoutAccount = OrderPlacedWithoutAccount.IsMarked(invoice);
        var usesOwnCardOnly = isPlacedWithoutAccount || !await HasAccountAsync(invoice.CustomerId, ct);

        foreach (var (order, line) in lines)
        {
            var known = record.Lines.GetValueOrDefault(line.Id);
            var attempt = known == null ? 1 : known.Status == SubscriptionSetUpStatus.Failed ? known.Attempt + 1 : known.Attempt;
            var card = ChooseCard(
                vaultedMethod,
                savedMethods,
                usesOwnCardOnly,
                addedAfterUtc: known is { Status: SubscriptionSetUpStatus.Failed } ? known.DateUtc : null);
            if (usesOwnCardOnly &&
                card.ProviderMethodId == null &&
                (isPlacedWithoutAccount || savedMethods.Count > 0) &&
                !AsksBuyerForPayment(providerAlias))
            {
                // A provider that gets no card would look for one that the customer has there, which is the account holder's
                result.AddErrorMessage(NoOwnCardMessage);
                await KeepStateAsync(
                    invoice, record, line, SubscriptionSetUpStatus.Failed, NoOwnCardMessage, providerAlias, attempt, staffRequest: staffRequest, ct: ct);
                continue;
            }

            var parameters = await CreateParametersAsync(
                invoice, order, line, providerAlias, card, record.FirstAttemptUtc, returnUrl, known != null || staffRequest != null, attempt, ct);
            var created = await subscriptionService.CreateSubscriptionAsync(parameters, ct);
            if (created.Success)
            {
                result.ResultObject = created.ResultObject;
                if (record.Lines.Remove(line.Id))
                {
                    await SaveRecordAsync(invoice.Id, record, ct);
                }

                if (known != null || staffRequest != null)
                {
                    await AddNoteAsync(invoice.Id, $"The subscription for {line.Name} was set up.", staffRequest, ct);
                }

                continue;
            }

            var error = string.Join("; ", created.Messages.Select(m => m.Message));
            var isUnknown = created is CreateSubscriptionResult { IsOutcomeUnknown: true };
            if (isUnknown && (await GetMissingLinesAsync(invoice, ct)).All(x => x.Line.Id != line.Id))
            {
                // The provider refused this request because another server was sending the same one, and that one is done
                logger.LogInformation(
                    "Another server set up the subscription for invoice {InvoiceId}, line item {LineItemId}.", invoice.Id, line.Id);
                continue;
            }

            logger.LogWarning(
                "Failed to provision subscription for invoice {InvoiceId}, line item {LineItemId}: {Error}",
                invoice.Id,
                line.Id,
                error);
            foreach (var message in created.Messages)
            {
                result.Messages.Add(message);
            }

            await KeepVaultedMethodAsync(invoice, providerPayment, ct);
            await KeepStateAsync(
                invoice,
                record,
                line,
                isUnknown ? SubscriptionSetUpStatus.Unknown : SubscriptionSetUpStatus.Failed,
                error,
                providerAlias,
                attempt,
                created is CreateSubscriptionResult { IsRetrySafe: true },
                staffRequest,
                ct);
        }

        return result;
    }

    private async Task<CreateSubscriptionParameters> CreateParametersAsync(
        Invoice invoice,
        Order order,
        LineItem line,
        string providerAlias,
        Card card,
        DateTime firstAttemptUtc,
        string? returnUrl,
        bool isRetry,
        int attempt,
        CancellationToken ct)
    {
        BillingInterval? interval = null;
        if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingInterval, out var intObj) &&
            Enum.TryParse<BillingInterval>(intObj.UnwrapJsonElement()?.ToString(), ignoreCase: true, out var parsedInterval))
        {
            interval = parsedInterval;
        }

        int? intervalCount = null;
        if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount, out var countObj) &&
            int.TryParse(countObj.UnwrapJsonElement()?.ToString(), out var parsedCount) &&
            parsedCount > 0)
        {
            intervalCount = parsedCount;
        }

        int? trialDays = null;
        if (line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTrialDays, out var trialObj) &&
            int.TryParse(trialObj.UnwrapJsonElement()?.ToString(), out var parsedTrial) &&
            parsedTrial > 0)
        {
            trialDays = parsedTrial;
        }

        var sellingPlanId = line.GetSellingPlanId();
        var lineProviderPlanKey = providerAlias switch
        {
            "stripe" => Constants.ExtendedDataKeys.SubscriptionStripePriceId,
            "paypal" => Constants.ExtendedDataKeys.SubscriptionPayPalPlanId,
            "braintree" => Constants.ExtendedDataKeys.SubscriptionBraintreePlanId,
            _ => null
        };
        string? lineProviderPlanId = null;
        if (lineProviderPlanKey != null &&
            line.ExtendedData.TryGetValue(lineProviderPlanKey, out var rawPlanOverride))
        {
            var strOverride = rawPlanOverride.UnwrapJsonElement()?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(strOverride))
            {
                lineProviderPlanId = strOverride;
            }
        }

        // Defer the gateway's first recurring charge when Period 1 was already paid on the initial invoice
        // (also preserving any configured trial days on top of the paid first period so customers are never double-billed).
        // For $0 upfront free trials (line.Amount == 0m), firstBillingDateUtc stays null so the gateway runs a real Trialing period.
        DateTime? firstBillingDateUtc = null;
        if (line.Amount > 0m)
        {
            var nextPeriod = SubscriptionFactory.ComputeNextPeriodDate(
                firstAttemptUtc,
                interval ?? BillingInterval.Monthly,
                intervalCount ?? 1);
            firstBillingDateUtc = trialDays is > 0
                ? nextPeriod.AddDays(trialDays.Value)
                : nextPeriod;

            // Set up late: nothing is charged for the periods in which there was no subscription
            while (firstBillingDateUtc <= DateTime.UtcNow)
            {
                firstBillingDateUtc = SubscriptionFactory.ComputeNextPeriodDate(
                    firstBillingDateUtc.Value,
                    interval ?? BillingInterval.Monthly,
                    intervalCount ?? 1);
            }
        }

        var quote = await renewalQuoteService.QuoteLineAsync(invoice, order, line, ct);
        var isDigital = IsDigitalLineItem(line);
        return new CreateSubscriptionParameters
        {
            CustomerId = invoice.CustomerId,
            ProductId = line.ProductId!.Value,
            SellingPlanId = sellingPlanId,
            PlanName = line.GetNameWithVariant(),
            ProviderPlanId = lineProviderPlanId,
            PaymentProviderAlias = providerAlias,
            CurrencyCode = invoice.CurrencyCode,
            UnitAmount = quote.UnitAmount,
            Quantity = Math.Max(1, line.Quantity),
            BillingInterval = interval,
            BillingIntervalCount = intervalCount,
            TrialDays = trialDays,
            InitialInvoiceId = invoice.Id,
            InitialLineItemId = line.Id,
            StoreId = invoice.StoreId,
            FirstBillingDateUtc = firstBillingDateUtc,
            SavedPaymentMethodId = card.SavedMethodId,
            ProviderCustomerId = card.ProviderCustomerId,
            ProviderPaymentMethodId = card.ProviderMethodId,
            ReturnUrl = returnUrl,
            CancelUrl = returnUrl,
            TaxIncludedInRenewalAmount = quote.TaxIncluded,
            WarehouseId = order.WarehouseId != Guid.Empty ? order.WarehouseId : null,
            ShippingOptionId = order.ShippingOptionId != Guid.Empty ? order.ShippingOptionId : null,
            ShippingProviderKey = order.ShippingProviderKey,
            ShippingServiceCode = order.ShippingServiceCode,
            ShippingServiceName = order.ShippingServiceName,
            ShippingAddress = !isDigital ? CloneAddress(invoice.ShippingAddress) : null,
            // Only for orders from before the delivery terms were kept with the order line
            InitialShippingCost = !isDigital && quote.Shipping == null
                ? await ResolveInitialSubscriptionShippingCostAsync(invoice, order, line, ct)
                : null,
            RenewalShipping = quote.Shipping,
            PricesIncludeTax = quote.Shipping != null || isDigital ? quote.PricesIncludeTax : null,
            IsRetry = isRetry,
            Attempt = attempt
        };
    }

    /// <summary>
    /// Prefers the card saved with this payment, so that a new card entered at checkout is never overridden by an older
    /// default one. After a refusal, a card that the customer has added since then comes first. An order that was placed
    /// without the account may be somebody else's, so only the card of its own payment can be used.
    /// </summary>
    private static Card ChooseCard(
        VaultConfirmResult? vaultedMethod,
        List<SavedPaymentMethod> savedMethods,
        bool usesOwnCardOnly,
        DateTime? addedAfterUtc)
    {
        if (!usesOwnCardOnly &&
            addedAfterUtc.HasValue &&
            savedMethods.Where(m => m.DateCreated > addedAfterUtc.Value).MaxBy(m => m.DateCreated) is { } newer)
        {
            return new Card(newer.Id, newer.ProviderCustomerId, newer.ProviderMethodId);
        }

        if (vaultedMethod is { Success: true } && !string.IsNullOrWhiteSpace(vaultedMethod.ProviderMethodId))
        {
            var match = savedMethods.FirstOrDefault(m =>
                string.Equals(m.ProviderMethodId, vaultedMethod.ProviderMethodId, StringComparison.OrdinalIgnoreCase));
            return new Card(match?.Id, vaultedMethod.ProviderCustomerId ?? match?.ProviderCustomerId, vaultedMethod.ProviderMethodId);
        }

        if (usesOwnCardOnly)
        {
            return new Card(null, null, null);
        }

        var saved = savedMethods.OrderByDescending(m => m.IsDefault).ThenByDescending(m => m.DateCreated).FirstOrDefault();
        return new Card(saved?.Id, saved?.ProviderCustomerId, saved?.ProviderMethodId);
    }

    private async Task<bool> HasAccountAsync(Guid customerId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var hasAccount = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers.AsNoTracking().AnyAsync(c => c.Id == customerId && c.MemberKey != null, ct));
        scope.Complete();
        return hasAccount;
    }

    /// <summary>
    /// PayPal sends the buyer to its own page to agree, and staff collect manual payments. Neither charges a saved card.
    /// </summary>
    private static bool AsksBuyerForPayment(string providerAlias) =>
        providerAlias is Constants.PaymentProviders.Aliases.PayPal or Constants.PaymentProviders.Aliases.Manual;

    /// <summary>
    /// The payment whose provider bills the renewals. A gift card cannot be charged again, so when one settles the invoice
    /// this is the payment that saved a card, or null when there is none.
    /// </summary>
    private static Payment? FindProviderPayment(Invoice invoice, Payment payment)
    {
        if (!IsGiftCard(payment.PaymentProviderAlias))
        {
            return payment;
        }

        return (invoice.Payments ?? [])
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured &&
                        !string.IsNullOrWhiteSpace(p.PaymentProviderAlias) &&
                        NormalizeAlias(p.PaymentProviderAlias) is not (Constants.PaymentProviders.Aliases.GiftCard or Constants.PaymentProviders.Aliases.Zero))
            .OrderByDescending(p => p.PaymentResult?.VaultedMethodDetails is { Success: true })
            .ThenByDescending(p => NormalizeAlias(p.PaymentProviderAlias) is "stripe" or "paypal" or "braintree")
            .ThenByDescending(p => p.DateCreated)
            .FirstOrDefault();
    }

    private static Payment? FindSettlingPayment(Invoice invoice) =>
        (invoice.Payments ?? [])
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured &&
                        NormalizeAlias(p.PaymentProviderAlias) != Constants.PaymentProviders.Aliases.Zero)
            .OrderBy(p => IsGiftCard(p.PaymentProviderAlias))
            .ThenByDescending(p => p.DateCreated)
            .FirstOrDefault();

    private static bool CanHaveSubscriptions(Invoice invoice) =>
        !invoice.IsDeleted && !invoice.IsCancelled && invoice.CustomerId != Guid.Empty;

    /// <summary>
    /// The subscription lines of the invoice that no subscription was made from. Orders on hold are included.
    /// </summary>
    private async Task<List<(Order Order, LineItem Line)>> GetMissingLinesAsync(Invoice invoice, CancellationToken ct)
    {
        var lines = (invoice.Orders ?? [])
            .Where(o => o.Status != OrderStatus.Cancelled)
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, Line: li)))
            .Where(x => x.Line.ProductId.HasValue && x.Line.IsSubscriptionLine())
            .ToList();
        if (lines.Count == 0)
        {
            return lines;
        }

        List<(string? ProviderInvoiceId, Guid ProductId, Dictionary<string, object>? ExtendedData)> existingLinks;
        using (var checkScope = efCoreScopeProvider.CreateScope())
        {
            var rows = await checkScope.ExecuteWithContextAsync(async db =>
                await db.SubscriptionInvoices
                    .AsNoTracking()
                    .Where(si => si.InvoiceId == invoice.Id)
                    .Select(si => new
                    {
                        si.ProviderInvoiceId,
                        ProductId = si.Subscription != null ? si.Subscription.ProductId : Guid.Empty,
                        ExtendedData = si.Subscription != null ? si.Subscription.ExtendedData : null
                    })
                    .ToListAsync(ct));
            checkScope.Complete();
            existingLinks = rows.Select(r => (r.ProviderInvoiceId, r.ProductId, r.ExtendedData)).ToList();
        }

        // Renewal invoices are linked with a gateway ProviderInvoiceId by the renewal webhooks
        if (existingLinks.Any(l => !string.IsNullOrWhiteSpace(l.ProviderInvoiceId)))
        {
            return [];
        }

        var provisionedLineItemIds = new HashSet<Guid>();
        var legacyProvisionedByProduct = new Dictionary<Guid, int>();
        foreach (var (_, productId, extendedData) in existingLinks)
        {
            if (extendedData != null &&
                extendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionInitialLineItemId, out var rawLineId) &&
                Guid.TryParse(rawLineId.UnwrapJsonElement()?.ToString(), out var parsedLineId) &&
                parsedLineId != Guid.Empty)
            {
                provisionedLineItemIds.Add(parsedLineId);
            }
            else if (productId != Guid.Empty)
            {
                legacyProvisionedByProduct[productId] = legacyProvisionedByProduct.GetValueOrDefault(productId) + 1;
            }
        }

        var missing = new List<(Order Order, LineItem Line)>();
        foreach (var entry in lines.Where(x => !provisionedLineItemIds.Contains(x.Line.Id)))
        {
            var productId = entry.Line.ProductId!.Value;
            if (legacyProvisionedByProduct.GetValueOrDefault(productId) is var legacyRemaining and > 0)
            {
                legacyProvisionedByProduct[productId] = legacyRemaining - 1;
                continue;
            }

            missing.Add(entry);
        }

        return missing;
    }

    /// <summary>
    /// Whether the line may start after refunds: yes when the money kept still covers it for certain, no when it does not,
    /// and otherwise staff decide. Order discounts and rounding make the exact amount of a line uncertain, so the
    /// comparison uses the least and the most the line can have cost.
    /// </summary>
    private RefundDecision DecideAfterRefunds(Invoice invoice, LineItem line, Payment triggeringPayment)
    {
        if (IsInvoiceSettledAsPaid(invoice, triggeringPayment))
        {
            return RefundDecision.Start;
        }

        var payments = GetPayments(invoice, triggeringPayment).Where(p => p.PaymentSuccess).ToList();
        var paid = payments
            .Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var total = RoundCurrency(invoice.Total, invoice.CurrencyCode);
        if (RoundCurrency(paid, invoice.CurrencyCode) < total)
        {
            return RefundDecision.NotPaid;
        }

        var givenBack = payments
            .Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount));
        var kept = RoundCurrency(paid - givenBack, invoice.CurrencyCode);
        if (kept <= 0m)
        {
            return RefundDecision.GivenBack;
        }

        var refunded = total - kept;
        var allLines = (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []).ToList();
        var most = GetLineTotal(invoice, allLines, line);
        var everything = allLines
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
                .Sum(li => GetLineTotal(invoice, allLines, li)) +
            (invoice.Orders ?? []).Sum(o => o.ShippingCost);
        var least = everything > total ? most * (total / everything) : most;
        if (refunded < least && refunded <= total - most)
        {
            return RefundDecision.Start;
        }

        return most > 0m && refunded >= most && refunded > total - least
            ? RefundDecision.GivenBack
            : RefundDecision.Unclear;
    }

    private decimal GetLineTotal(Invoice invoice, List<LineItem> allLines, LineItem line)
    {
        var total = line.Amount * line.Quantity;
        total -= allLines
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         (li.GetParentLineItemId() == line.Id ||
                          (!li.GetParentLineItemId().HasValue &&
                           !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                           li.OrderId == line.OrderId &&
                           string.Equals(li.DependantLineItemSku, line.Sku, StringComparison.OrdinalIgnoreCase))))
            .Sum(li => Math.Abs(li.Amount * Math.Max(1, li.Quantity)));
        var addsTax = line.IsTaxable &&
                      line.TaxRate > 0m &&
                      !line.GetPricesIncludeTax(invoice.PricesIncludeTax) &&
                      !InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice);
        return RoundCurrency(Math.Max(0m, addsTax ? total * (1m + (line.TaxRate / 100m)) : total), invoice.CurrencyCode);
    }

    private static bool RequiresProviderCheck(SubscriptionSetUpLineRecord? known, SubscriptionSetUpStatus status) =>
        status switch
        {
            SubscriptionSetUpStatus.NotStarted => true,
            SubscriptionSetUpStatus.Unknown => known is not { IsRetrySafe: true },
            _ => false
        };

    private async Task KeepStateAsync(
        Invoice invoice,
        SubscriptionSetUpRecord record,
        LineItem line,
        SubscriptionSetUpStatus status,
        string message,
        string? providerAlias = null,
        int attempt = 1,
        bool isRetrySafe = false,
        SetUpSubscriptionParameters? staffRequest = null,
        CancellationToken ct = default)
    {
        var previous = record.Lines.GetValueOrDefault(line.Id);
        if (status == SubscriptionSetUpStatus.Refunded && previous?.Status == status)
        {
            return;
        }

        record.Lines[line.Id] = new SubscriptionSetUpLineRecord
        {
            Status = status,
            Message = message,
            ProviderAlias = providerAlias,
            DateUtc = DateTime.UtcNow,
            Attempt = attempt,
            IsRetrySafe = isRetrySafe
        };
        await SaveRecordAsync(invoice.Id, record, ct);
        if (previous?.Status == status && staffRequest == null)
        {
            return; // PaymentCreated and PaymentCaptured both try, but staff need to read it once
        }

        var intro = status switch
        {
            SubscriptionSetUpStatus.Unknown => $"It is not known whether the subscription for {line.Name} was set up.",
            SubscriptionSetUpStatus.Waiting => $"The subscription for {line.Name} waits for you.",
            _ => $"The subscription for {line.Name} was not set up."
        };
        await AddNoteAsync(invoice.Id, $"{intro} {message}", staffRequest, ct);
    }

    private Task SaveRecordAsync(Guid invoiceId, SubscriptionSetUpRecord record, CancellationToken ct) =>
        invoiceService.UpdateExtendedDataPropertyAsync(
            invoiceId,
            Constants.ExtendedDataKeys.SubscriptionSetUp,
            record.Lines.Count == 0 ? null : JsonSerializer.Serialize(record),
            ct);

    private Task AddNoteAsync(Guid invoiceId, string text, SetUpSubscriptionParameters? staffRequest, CancellationToken ct) =>
        invoiceService.AddNoteAsync(
            new AddInvoiceNoteParameters
            {
                InvoiceId = invoiceId,
                Text = text,
                VisibleToCustomer = false,
                AuthorId = staffRequest?.StaffId,
                AuthorName = staffRequest?.StaffName
            },
            ct);

    private static SubscriptionSetUpRecord? ReadRecord(Invoice invoice)
    {
        if (!invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionSetUp, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SubscriptionSetUpRecord>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The card saved with a payment is only known while the payment is being recorded, so keep it for a later attempt.
    /// </summary>
    private async Task KeepVaultedMethodAsync(Invoice invoice, Payment payment, CancellationToken ct)
    {
        if (payment.PaymentResult?.VaultedMethodDetails is { Success: true } method &&
            !string.IsNullOrWhiteSpace(method.ProviderMethodId))
        {
            var json = JsonSerializer.Serialize(new HeldVaultedMethod(payment.Id, method.ProviderMethodId, method.ProviderCustomerId));
            await invoiceService.UpdateExtendedDataPropertyAsync(invoice.Id, HeldVaultedMethodKey, json, ct);
            invoice.ExtendedData[HeldVaultedMethodKey] = json;
        }
    }

    private static PaymentResult? RestoreVaultedMethod(Invoice invoice, Payment payment)
    {
        if (!invoice.ExtendedData.TryGetValue(HeldVaultedMethodKey, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json ||
            JsonSerializer.Deserialize<HeldVaultedMethod>(json) is not { } held ||
            held.PaymentId != payment.Id)
        {
            return null;
        }

        return new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = held.ProviderMethodId,
                ProviderCustomerId = held.ProviderCustomerId
            }
        };
    }

    private static bool IsGiftCard(string? providerAlias) =>
        string.Equals(providerAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase);

    private sealed record HeldVaultedMethod(Guid PaymentId, string ProviderMethodId, string? ProviderCustomerId);

    private sealed record Card(Guid? SavedMethodId, string? ProviderCustomerId, string? ProviderMethodId);

    private enum RefundDecision
    {
        NotPaid,
        Start,
        Unclear,
        GivenBack
    }

    private static string NormalizeAlias(string? providerAlias) => providerAlias?.Trim().ToLowerInvariant() ?? string.Empty;

    private async Task<string?> GetReturnUrlAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        var websiteUrl = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store.WebsiteUrl;
        return !string.IsNullOrWhiteSpace(websiteUrl) &&
               Uri.TryCreate(StoreUrlHelper.BuildOriginRootUrl(websiteUrl, "/account?tab=subscriptions"), UriKind.Absolute, out var url) &&
               (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? url.AbsoluteUri
            : null;
    }

    private static async Task ExecuteInvoiceLockedAsync(
        Guid invoiceId,
        Func<Task> action,
        CancellationToken ct)
    {
        var stripe = (invoiceId.GetHashCode() & int.MaxValue) % InvoiceProvisioningLocks.Length;
        var held = HeldProvisioningStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            await action();
            return;
        }

        var semaphore = InvoiceProvisioningLocks[stripe];
        await semaphore.WaitAsync(ct);
        var previous = HeldProvisioningStripes.Value;
        HeldProvisioningStripes.Value = (previous ?? ImmutableHashSet<int>.Empty).Add(stripe);
        try
        {
            await action();
        }
        finally
        {
            HeldProvisioningStripes.Value = previous;
            semaphore.Release();
        }
    }

    private bool IsInvoiceSettledAsPaid(Invoice invoice, Payment triggeringPayment)
    {
        var effectivePayments = GetPayments(invoice, triggeringPayment);

        if (paymentService != null)
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = effectivePayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });
            return paymentStatus.Status == InvoicePaymentStatus.Paid;
        }

        // Fallback when optional IPaymentService is not supplied in lightweight unit tests
        var totalPaid = effectivePayments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var totalRefunded = effectivePayments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount));

        var netPaid = RoundCurrency(totalPaid - totalRefunded, invoice.CurrencyCode);
        var roundedTotal = RoundCurrency(invoice.Total, invoice.CurrencyCode);
        return roundedTotal <= 0m || netPaid >= roundedTotal;
    }

    private static List<Payment> GetPayments(Invoice invoice, Payment triggeringPayment)
    {
        var payments = (invoice.Payments ?? []).ToList();
        if (triggeringPayment.Id == Guid.Empty || payments.All(p => p.Id != triggeringPayment.Id))
        {
            payments.Add(triggeringPayment);
        }

        return payments;
    }

    private decimal RoundCurrency(decimal amount, string currencyCode) =>
        currencyService != null
            ? currencyService.Round(amount, currencyCode)
            : Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    private static Address? CloneAddress(Address? source)
    {
        if (source == null ||
            (string.IsNullOrWhiteSpace(source.AddressOne) &&
             string.IsNullOrWhiteSpace(source.TownCity) &&
             string.IsNullOrWhiteSpace(source.CountryCode)))
        {
            return null;
        }

        return new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = source.CountyState != null
                ? new CountyState { Name = source.CountyState.Name, RegionCode = source.CountyState.RegionCode }
                : new CountyState(),
            Country = source.Country,
            CountryCode = source.CountryCode,
            PostalCode = source.PostalCode,
            Email = source.Email,
            Phone = source.Phone
        };
    }

    private async Task<decimal?> ResolveInitialSubscriptionShippingCostAsync(
        Invoice invoice,
        Order owningOrder,
        LineItem subscriptionLine,
        CancellationToken ct)
    {
        var physicalLineCount = (owningOrder.LineItems ?? [])
            .Count(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigitalLineItem(li));

        if (physicalLineCount <= 1)
        {
            return owningOrder.ShippingCost > 0m ? owningOrder.ShippingCost : null;
        }

        // Multi-item order: never duplicate combined multi-item shipping onto a single subscription line;
        // re-quote single-item flat-rate shipping for the subscription line's own weight/destination instead.
        if (shippingCostResolver == null ||
            owningOrder.ShippingOptionId == Guid.Empty ||
            !subscriptionLine.ProductId.HasValue ||
            string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
        {
            return null;
        }

        ShippingOption? shippingOption;
        Products.Models.Product? product;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var data = await scope.ExecuteWithContextAsync(async db =>
            {
                var opt = await db.ShippingOptions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(so => so.Id == owningOrder.ShippingOptionId && so.IsEnabled, ct);
                var prod = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                    .FirstOrDefaultAsync(p => p.Id == subscriptionLine.ProductId.Value, ct);
                return (Option: opt, Product: prod);
            });
            scope.Complete();
            shippingOption = data.Option;
            product = data.Product;
        }

        if (shippingOption == null ||
            (!string.IsNullOrWhiteSpace(shippingOption.ProviderKey) &&
             !string.Equals(shippingOption.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var effectivePackages = product?.PackageConfigurations is { Count: > 0 } variantPackages
            ? variantPackages
            : product?.ProductRoot?.DefaultPackageConfigurations;
        var unitWeightKg = effectivePackages?.Sum(p => Math.Max(0m, p.Weight)) ?? 0m;
        decimal? totalWeightKg = unitWeightKg > 0m ? unitWeightKg * Math.Max(1, subscriptionLine.Quantity) : null;

        var singleItemStoreCost = shippingCostResolver.GetTotalShippingCost(
            shippingOption,
            invoice.ShippingAddress.CountryCode!,
            invoice.ShippingAddress.CountyState?.RegionCode,
            weightKg: totalWeightKg,
            postalCode: invoice.ShippingAddress.PostalCode);

        if (singleItemStoreCost is not > 0m)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ||
            string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return RoundCurrency(singleItemStoreCost.Value, invoice.CurrencyCode);
        }

        if (invoice.PricingExchangeRate is > 0m)
        {
            return RoundCurrency(singleItemStoreCost.Value / invoice.PricingExchangeRate.Value, invoice.CurrencyCode);
        }

        return null;
    }

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue("IsDigital", out var rawDigital) &&
        rawDigital.UnwrapJsonElement() is true or "true" or "True";
}
