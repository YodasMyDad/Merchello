using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Service for creating and managing payment links for invoices.
/// </summary>
public class PaymentLinkService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    ILogger<PaymentLinkService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IPaymentLinkService, IPaymentLinkConfirmationService
{
    private PaymentLinkCloser Closer { get; } = new(efCoreScopeProvider, providerManager, logger, storeContext, multiStoreService);

    /// <inheritdoc />
    public async Task<CrudResult<PaymentLinkInfo>> CreatePaymentLinkAsync(
        Guid invoiceId,
        string providerAlias,
        string? createdBy = null,
        CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<PaymentLinkInfo>();

        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            // Load the invoice FIRST using caller's store scope so out-of-scope access fails closed
            // and provider resolution uses the invoice's own store scope rather than ambient All-Stores/Global.
            Invoice? invoice;
            PaymentLinkHold? hold = null;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                invoice = await readScope.ExecuteWithContextAsync(async db =>
                {
                    var found = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, cancellationToken);
                    hold = found == null ? null : await GetHoldAsync(db, found, cancellationToken);
                    return found;
                });
                readScope.Complete();
            }

            if (invoice is null)
            {
                crudResult.AddErrorMessage("Invoice not found, deleted, or cancelled.");
                return;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            // Get the provider in the invoice's own store scope
            var registeredProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, cancellationToken);
            if (registeredProvider is null)
            {
                crudResult.AddErrorMessage($"Payment provider '{providerAlias}' not found or not enabled.");
                return;
            }

            // Check if provider supports payment links
            if (!registeredProvider.Metadata.SupportsPaymentLinks)
            {
                crudResult.AddErrorMessage($"Payment provider '{providerAlias}' does not support payment links.");
                return;
            }

            // Calculate balance due using the single source of truth
            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken)).ToList();
            var paymentDetails = GetStatus(invoice, payments);

            if (paymentDetails.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack)
            {
                crudResult.AddErrorMessage("Cannot create payment link for an already paid, refunded, or charged back invoice.");
                return;
            }

            if (paymentDetails.Status == InvoicePaymentStatus.Authorized ||
                (paymentDetails.TotalAuthorized > 0m && paymentDetails.TotalAuthorized >= paymentDetails.BalanceDue))
            {
                crudResult.AddErrorMessage("Cannot create payment link for an invoice with an existing authorized payment awaiting capture.");
                return;
            }

            if (paymentDetails.BalanceDue <= 0m)
            {
                crudResult.AddErrorMessage("No balance due on this invoice.");
                return;
            }

            if (hold != null)
            {
                crudResult.AddErrorMessage(hold.Message);
                return;
            }

            // The links to close once the replacement exists
            var openLinks = PaymentLinks.GetOpen(invoice);

            // Build the payment link request:
            // - WebhookUrl targets host-root PaymentWebhookController (/umbraco/merchello/webhooks/payments/{alias}[/{storeKey}])
            // - ReturnUrl targets storefront checkout return route preserving any store path prefix (e.g. /eu/checkout/return)
            var websiteUrl = storeSettingsService != null
                ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.Store.WebsiteUrl
                : merchelloSettings?.Value.Store.WebsiteUrl;
            var activeStoreKey = storeContext != null && !storeContext.IsDefaultStore && !storeContext.IsAllStoresScope
                ? storeContext.CurrentStoreKey
                : null;
            var webhookPath = registeredProvider.Metadata.WebhookPath;
            if (!string.IsNullOrWhiteSpace(webhookPath) && !string.IsNullOrWhiteSpace(activeStoreKey))
            {
                webhookPath = $"{webhookPath.TrimEnd('/')}/{Uri.EscapeDataString(activeStoreKey)}";
            }

            var webhookUrl = StoreUrlHelper.TryBuildOriginRootUrl(websiteUrl, webhookPath);
            var returnUrl = StoreUrlHelper.TryBuildStorefrontUrl(
                websiteUrl,
                $"/checkout/return?invoiceId={invoiceId}&provider={Uri.EscapeDataString(providerAlias)}&source={PaymentLinks.ReturnSource}");

            var linkAmount = paymentDetails.BalanceDue;
            var request = new PaymentLinkRequest
            {
                InvoiceId = invoiceId,
                Amount = linkAmount,
                Currency = invoice.CurrencyCode,
                CustomerEmail = invoice.BillingAddress.Email,
                CustomerName = invoice.BillingAddress.Name,
                Description = $"Invoice {invoice.InvoiceNumber} - Balance due",
                WebhookUrl = webhookUrl,
                ReturnUrl = returnUrl,
                Metadata = new Dictionary<string, string>
                {
                    ["invoiceId"] = invoiceId.ToString(),
                    ["invoiceNumber"] = invoice.InvoiceNumber,
                    ["customerId"] = invoice.CustomerId.ToString()
                }
            };

            // Call the provider to create the payment link outside any DB scope
            var result = await registeredProvider.Provider.CreatePaymentLinkAsync(request, cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Failed to create payment link for invoice {InvoiceId} with provider {Provider}: {Error}",
                    invoiceId, providerAlias, result.ErrorMessage);
                crudResult.AddErrorMessage(result.ErrorMessage ?? "Failed to create payment link.");
                return;
            }

            // Two live links would let the customer pay twice, so the new one is only kept when the others are closed
            List<PaymentLinkReference> closed = [];
            List<PaymentLinkReference> stillLive = [];
            foreach (var link in openLinks.Where(l => !string.Equals(l.LinkId, result.ProviderLinkId, StringComparison.Ordinal)))
            {
                (await Closer.CloseAtGatewayAsync(invoice, link) ? closed : stillLive).Add(link);
            }

            var newLink = new PaymentLinkReference
            {
                LinkId = result.ProviderLinkId ?? string.Empty,
                ProviderAlias = providerAlias,
                ProviderDisplayName = registeredProvider.DisplayName
            };
            if (stillLive.Count > 0)
            {
                await DiscardAsync(invoice, newLink, registeredProvider);
                await Closer.SaveAsync(invoiceId, closed, stillLive);
                crudResult.AddErrorMessage($"{DescribeStillLive(stillLive)} No new link was made, because the customer could then pay twice.");
                return;
            }

            // Store the payment link data in ExtendedData inside a short write scope,
            // re-verifying that the invoice is still active and has a balance due. The link is live by now, so this is
            // not cancelled halfway.
            var now = DateTime.UtcNow;
            var linkInfo = new PaymentLinkInfo
            {
                PaymentUrl = result.PaymentUrl,
                ProviderLinkId = result.ProviderLinkId,
                ProviderAlias = providerAlias,
                ProviderDisplayName = registeredProvider.DisplayName,
                CreatedAt = now,
                CreatedBy = createdBy,
                Amount = linkAmount,
                CurrencyCode = invoice.CurrencyCode,
                IsPaid = false,
                IsCancelled = false,
                IsAmountStale = false,
                CanBePaidAgain = PaymentAttempts.WithoutReturnedUnmatched(invoice, payments).Count < payments.Count
            };
            string? saveBlockedError = null;
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
                saveBlockedError = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    // What another server saves for this order is either seen below or waits for this
                    await LatePaymentHandler.LockInvoiceAndBasketAsync(db, invoiceId, CancellationToken.None);
                    var trackedInvoice = await db.Invoices
                        .Include(x => x.Payments)
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, CancellationToken.None);

                    if (trackedInvoice is null)
                    {
                        return "Invoice not found, deleted, or cancelled.";
                    }

                    var latestPaymentDetails = GetStatus(trackedInvoice, trackedInvoice.Payments ?? []);

                    if (latestPaymentDetails.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack)
                    {
                        return "Cannot create payment link for an already paid, refunded, or charged back invoice.";
                    }

                    if (latestPaymentDetails.Status == InvoicePaymentStatus.Authorized ||
                        (latestPaymentDetails.TotalAuthorized > 0m && latestPaymentDetails.TotalAuthorized >= latestPaymentDetails.BalanceDue))
                    {
                        return "Cannot create payment link for an invoice with an existing authorized payment awaiting capture.";
                    }

                    if (latestPaymentDetails.BalanceDue <= 0m)
                    {
                        return "No balance due on this invoice.";
                    }

                    // A checkout payment can have started meanwhile
                    if (await GetHoldAsync(db, trackedInvoice, CancellationToken.None) is { } newHold)
                    {
                        return newHold.Message;
                    }

                    closed.ForEach(link => PaymentLinks.Remove(trackedInvoice, link.LinkId));
                    PaymentLinks.SaveCurrent(trackedInvoice, linkInfo);
                    trackedInvoice.DateUpdated = now;
                    await db.SaveChangesAsync(CancellationToken.None);
                    return (string?)null;
                });
                writeScope.Complete();
            }, logger, $"Saving the payment link of invoice {invoiceId}", CancellationToken.None);

            if (saveBlockedError is not null)
            {
                await DiscardAsync(invoice, newLink, registeredProvider);
                await Closer.SaveAsync(invoiceId, closed, []);
                crudResult.AddErrorMessage(saveBlockedError);
                return;
            }

            logger.LogInformation(
                "Created payment link for invoice {InvoiceId} with provider {Provider}",
                invoiceId, providerAlias);

            crudResult.ResultObject = linkInfo;
        }, cancellationToken);

        return crudResult;

        async Task DiscardAsync(Invoice invoice, PaymentLinkReference link, RegisteredPaymentProvider provider)
        {
            if (!string.IsNullOrEmpty(link.LinkId) && !await Closer.CloseAtGatewayAsync(invoice, link, provider: provider))
            {
                await Closer.SaveAsync(invoiceId, [], [link]);
            }
        }
    }

    /// <inheritdoc />
    public async Task<PaymentLinkInfo?> GetPaymentLinkForInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        Invoice? invoice;
        PaymentLinkHold? hold = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken);
                hold = found == null || found.IsCancelled ? null : await GetHoldAsync(db, found, cancellationToken);
                return found;
            });
            scope.Complete();
        }

        if (invoice is null)
        {
            return null;
        }

        // Compute payment status & balance due using the single source of truth
        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken)).ToList();
        var paymentDetails = GetStatus(invoice, payments);

        var isChargedBack = paymentDetails.Status == InvoicePaymentStatus.ChargedBack;
        var isRefunded = paymentDetails.Status == InvoicePaymentStatus.Refunded;
        var isPaid = !isChargedBack && !isRefunded &&
                     (paymentDetails.Status == InvoicePaymentStatus.Paid || paymentDetails.BalanceDue <= 0m);

        if (isPaid || isRefunded || isChargedBack)
        {
            hold = null; // No link is needed
        }

        var canBePaidAgain = !isPaid && !isRefunded && !isChargedBack && !invoice.IsCancelled &&
                             PaymentAttempts.WithoutReturnedUnmatched(invoice, payments).Count < payments.Count;

        var stillLive = GetLinksToClose(invoice, paymentDetails)
            .Select(link => new LivePaymentLink
            {
                LinkId = link.LinkId,
                ProviderName = link.ProviderDisplayName ?? link.ProviderAlias,
                CloseFailedUtc = link.CloseFailedUtc
            })
            .ToList();

        // Check if there's a payment link stored
        var paymentUrl = PaymentLinks.Read(invoice, PaymentLinks.UrlKey);
        if (string.IsNullOrEmpty(paymentUrl) || isRefunded || isChargedBack)
        {
            if (isPaid || invoice.IsCancelled || isRefunded || isChargedBack || canBePaidAgain || hold != null || stillLive.Count > 0)
            {
                return new PaymentLinkInfo
                {
                    IsPaid = isPaid,
                    IsCancelled = invoice.IsCancelled,
                    IsRefunded = isRefunded,
                    IsChargedBack = isChargedBack,
                    CanBePaidAgain = canBePaidAgain,
                    PaymentHold = hold,
                    StillLiveLinks = stillLive
                };
            }

            return null;
        }

        // Extract stored values
        var providerLinkId = PaymentLinks.Read(invoice, PaymentLinks.ProviderIdKey);
        var providerAlias = PaymentLinks.Read(invoice, PaymentLinks.ProviderAliasKey);
        var providerDisplayName = PaymentLinks.Read(invoice, PaymentLinks.ProviderDisplayNameKey);
        var createdAtStr = PaymentLinks.Read(invoice, PaymentLinks.CreatedAtKey);
        var createdBy = PaymentLinks.Read(invoice, PaymentLinks.CreatedByKey);
        var amountStr = PaymentLinks.Read(invoice, PaymentLinks.AmountKey);
        var currencyCode = PaymentLinks.Read(invoice, PaymentLinks.CurrencyKey) ?? invoice.CurrencyCode;

        DateTime? createdAt = null;
        if (!string.IsNullOrEmpty(createdAtStr) &&
            DateTime.TryParse(createdAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            createdAt = parsed;
        }

        decimal? linkAmount = null;
        if (!string.IsNullOrEmpty(amountStr) &&
            decimal.TryParse(amountStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAmount))
        {
            linkAmount = parsedAmount;
        }

        var isAmountStale = !isPaid && !invoice.IsCancelled &&
                            linkAmount.HasValue &&
                            linkAmount.Value != paymentDetails.BalanceDue;

        return new PaymentLinkInfo
        {
            PaymentUrl = paymentUrl,
            ProviderLinkId = providerLinkId,
            ProviderAlias = providerAlias,
            ProviderDisplayName = providerDisplayName,
            CreatedAt = createdAt,
            CreatedBy = createdBy,
            Amount = linkAmount,
            CurrencyCode = currencyCode,
            IsPaid = isPaid,
            IsCancelled = invoice.IsCancelled,
            IsAmountStale = isAmountStale,
            CanBePaidAgain = canBePaidAgain,
            PaymentHold = hold,
            StillLiveLinks = stillLive
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeactivatePaymentLinkAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<bool>();
        if (await LoadAsync(invoiceId, cancellationToken) is not { } invoice)
        {
            crudResult.AddErrorMessage("Invoice not found.");
            return crudResult;
        }

        if (PaymentLinks.GetOpen(invoice).Count == 0)
        {
            crudResult.AddErrorMessage("No active payment link found.");
            return crudResult;
        }

        var (stillLive, _) = await Closer.CloseAllAsync(invoiceId);
        if (stillLive.Count > 0)
        {
            crudResult.AddErrorMessage(DescribeStillLive(stillLive));
            return crudResult;
        }

        logger.LogInformation("Deactivated payment link for invoice {InvoiceId}", invoiceId);
        crudResult.ResultObject = true;
        return crudResult;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> AllowAnotherPaymentAsync(AllowAnotherPaymentParameters parameters, CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<bool>();
        if (await LoadAsync(parameters.InvoiceId, cancellationToken) is not { IsDeleted: false })
        {
            crudResult.AddErrorMessage("Invoice not found.");
            return crudResult;
        }

        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var error = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var invoiceIds = await LatePaymentHandler.LockInvoiceAndBasketAsync(db, parameters.InvoiceId, cancellationToken);
                var invoices = await LatePaymentHandler.LoadEachAsync(
                    db.Invoices.Include(i => i.Payments).Where(i => !i.IsDeleted),
                    invoiceIds,
                    cancellationToken);
                var nowUtc = DateTime.UtcNow;
                if (PaymentLinkHolds.Get(invoices, nowUtc) is not { } hold)
                {
                    return "No payment is waiting any more. Reload the order.";
                }

                if (hold.HoldId != parameters.HoldId)
                {
                    return "The payments of this order have changed. Reload the order and look again.";
                }

                if (PaymentLinkHolds.Release(invoices, parameters.StaffId, parameters.StaffName, nowUtc) is { } remaining)
                {
                    return remaining.Message;
                }

                await db.SaveChangesAsync(cancellationToken);
                return null;
            });
            scope.Complete();
            if (error != null)
            {
                crudResult.AddErrorMessage(error);
                return;
            }

            crudResult.ResultObject = true;
        }, cancellationToken);
        return crudResult;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> ConfirmPaymentLinkClosedAsync(ConfirmPaymentLinkClosedParameters parameters, CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<bool>();
        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            if (await LoadAsync(parameters.InvoiceId, cancellationToken) is not { } invoice)
            {
                crudResult.AddErrorMessage("Invoice not found.");
                return;
            }

            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
            if (GetLinksToClose(invoice, GetStatus(invoice, payments)).FirstOrDefault(l => l.LinkId == parameters.LinkId) is not { } link)
            {
                crudResult.AddErrorMessage("This payment link is no longer in the list. Reload the order and look again.");
                return;
            }

            var name = link.ProviderDisplayName ?? link.ProviderAlias;
            var isClosedNow = await Closer.CloseAtGatewayAsync(invoice, link);
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoice.Id, cancellationToken);
                var tracked = await db.Invoices.FirstAsync(i => i.Id == invoice.Id, cancellationToken);
                PaymentLinks.Remove(tracked, link.LinkId);
                tracked.DateUpdated = DateTime.UtcNow;
                tracked.Notes.Add(new InvoiceNote
                {
                    DateCreated = tracked.DateUpdated,
                    AuthorId = parameters.StaffId,
                    Author = parameters.StaffName,
                    VisibleToCustomer = false,
                    Description = isClosedNow
                        ? $"The payment link {link.LinkId} is now closed at {name}."
                        : $"{parameters.StaffName} confirmed that the payment link {link.LinkId} was closed at {name}."
                });
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
            crudResult.ResultObject = true;
        }, cancellationToken);
        return crudResult;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PaymentLinkProviderInfo>> GetPaymentLinkProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken);

        return providers
            .Where(p => p.Metadata.SupportsPaymentLinks)
            .Select(p => new PaymentLinkProviderInfo
            {
                Alias = p.Metadata.Alias,
                DisplayName = p.DisplayName,
                IconHtml = p.Metadata.IconHtml
            })
            .ToList();
    }

    /// <summary>
    /// The links that staff have to deal with: the ones that could not be closed, and every link of an order that takes no
    /// payment any more.
    /// </summary>
    private static List<PaymentLinkReference> GetLinksToClose(Invoice invoice, PaymentStatusDetails status) =>
        invoice.IsCancelled || status.Status is InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack
            ? PaymentLinks.GetOpen(invoice)
            : PaymentLinks.GetStillLive(invoice);

    private PaymentStatusDetails GetStatus(Invoice invoice, IEnumerable<Payment> payments) =>
        paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = PaymentAttempts.WithoutReturnedUnmatched(invoice, payments.ToList()),
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

    /// <summary>
    /// Loads an invoice of the current store. A deleted one too: its link can still be live.
    /// </summary>
    private async Task<Invoice?> LoadAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == invoiceId, cancellationToken));
        scope.Complete();
        return invoice;
    }

    /// <summary>
    /// Whether an earlier payment for the same basket may still come through.
    /// </summary>
    private static async Task<PaymentLinkHold?> GetHoldAsync(MerchelloDbContext db, Invoice invoice, CancellationToken cancellationToken) =>
        PaymentLinkHolds.Get(
            await LatePaymentHandler.LoadEachAsync(
                db.Invoices.AsNoTracking().Include(i => i.Payments).Where(i => !i.IsDeleted),
                await LatePaymentHandler.GetInvoiceIdsAsync(db, invoice.BasketId, invoice.Id, cancellationToken),
                cancellationToken),
            DateTime.UtcNow);

    private static string DescribeStillLive(IEnumerable<PaymentLinkReference> links) =>
        string.Join(' ', links.Select(link =>
            $"The payment link {link.LinkId} could not be closed at {link.ProviderDisplayName ?? link.ProviderAlias}, so the customer can still pay with it. Close it there, then confirm that on this order."));
}
