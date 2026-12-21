using System.Globalization;
using Merchello.Core.Accounting.Models;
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
    IMerchelloMultiStoreService? multiStoreService = null) : IPaymentLinkService
{
    // ExtendedData keys for payment link storage
    private const string KeyPaymentLinkUrl = "PaymentLink:Url";
    private const string KeyPaymentLinkProviderId = "PaymentLink:ProviderId";
    private const string KeyPaymentLinkProviderAlias = "PaymentLink:ProviderAlias";
    private const string KeyPaymentLinkProviderDisplayName = "PaymentLink:ProviderDisplayName";
    private const string KeyPaymentLinkCreatedAt = "PaymentLink:CreatedAt";
    private const string KeyPaymentLinkCreatedBy = "PaymentLink:CreatedBy";
    private const string KeyPaymentLinkAmount = "PaymentLink:Amount";
    private const string KeyPaymentLinkCurrency = "PaymentLink:Currency";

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
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                invoice = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, cancellationToken));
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
            var payments = await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken);
            var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });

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

            // Capture any existing active payment link so we only deactivate it AFTER the replacement succeeds
            var existingUrl = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkUrl);
            var existingProviderId = !string.IsNullOrEmpty(existingUrl)
                ? GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId)
                : null;
            var existingProviderAlias = !string.IsNullOrEmpty(existingUrl)
                ? GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias)
                : null;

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
                $"/checkout/return?invoiceId={invoiceId}&provider={Uri.EscapeDataString(providerAlias)}");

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

            // Store the payment link data in ExtendedData inside a short write scope,
            // re-verifying that the invoice is still active and has a balance due.
            var now = DateTime.UtcNow;
            string? saveBlockedError = null;
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                saveBlockedError = await writeScope.ExecuteWriteWithContextAsync(async db =>
                {
                    var trackedInvoice = await db.Invoices
                        .Include(x => x.Payments)
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, cancellationToken);

                    if (trackedInvoice is null)
                    {
                        return "Invoice not found, deleted, or cancelled.";
                    }

                    var latestPaymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                    {
                        Payments = trackedInvoice.Payments ?? [],
                        InvoiceTotal = trackedInvoice.Total,
                        CurrencyCode = trackedInvoice.CurrencyCode
                    });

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

                    trackedInvoice.ExtendedData[KeyPaymentLinkUrl] = result.PaymentUrl!;
                    trackedInvoice.ExtendedData[KeyPaymentLinkProviderId] = result.ProviderLinkId!;
                    trackedInvoice.ExtendedData[KeyPaymentLinkProviderAlias] = providerAlias;
                    trackedInvoice.ExtendedData[KeyPaymentLinkProviderDisplayName] = registeredProvider.DisplayName;
                    trackedInvoice.ExtendedData[KeyPaymentLinkCreatedAt] = now.ToString("O");
                    trackedInvoice.ExtendedData[KeyPaymentLinkAmount] = linkAmount.ToString(CultureInfo.InvariantCulture);
                    trackedInvoice.ExtendedData[KeyPaymentLinkCurrency] = invoice.CurrencyCode;
                    if (!string.IsNullOrEmpty(createdBy))
                    {
                        trackedInvoice.ExtendedData[KeyPaymentLinkCreatedBy] = createdBy;
                    }
                    else
                    {
                        trackedInvoice.ExtendedData.Remove(KeyPaymentLinkCreatedBy);
                    }

                    trackedInvoice.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    return (string?)null;
                });
                writeScope.Complete();
            }

            if (saveBlockedError is not null)
            {
                if (!string.IsNullOrEmpty(result.ProviderLinkId))
                {
                    try
                    {
                        await registeredProvider.Provider.DeactivatePaymentLinkAsync(result.ProviderLinkId, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to deactivate orphaned payment link {LinkId} for invoice {InvoiceId} after invoice status changed.",
                            result.ProviderLinkId, invoiceId);
                    }
                }

                crudResult.AddErrorMessage(saveBlockedError);
                return;
            }

            // Now that the replacement link is safely created and persisted, deactivate the old link best-effort
            if (!string.IsNullOrEmpty(existingProviderId) && !string.IsNullOrEmpty(existingProviderAlias) &&
                !string.Equals(existingProviderId, result.ProviderLinkId, StringComparison.Ordinal))
            {
                try
                {
                    var existingProvider = await providerManager.GetProviderAsync(existingProviderAlias, requireEnabled: false, cancellationToken);
                    if (existingProvider is not null)
                    {
                        await existingProvider.Provider.DeactivatePaymentLinkAsync(existingProviderId, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to deactivate superseded payment link {LinkId} for invoice {InvoiceId}",
                        existingProviderId, invoiceId);
                }
            }

            logger.LogInformation(
                "Created payment link for invoice {InvoiceId} with provider {Provider}",
                invoiceId, providerAlias);

            crudResult.ResultObject = new PaymentLinkInfo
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
                IsAmountStale = false
            };
        }, cancellationToken);

        return crudResult;
    }

    /// <inheritdoc />
    public async Task<PaymentLinkInfo?> GetPaymentLinkForInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken));
            scope.Complete();
        }

        if (invoice is null)
        {
            return null;
        }

        // Compute payment status & balance due using the single source of truth
        var payments = await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken);
        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        var isChargedBack = paymentDetails.Status == InvoicePaymentStatus.ChargedBack;
        var isRefunded = paymentDetails.Status == InvoicePaymentStatus.Refunded;
        var isPaid = !isChargedBack && !isRefunded &&
                     (paymentDetails.Status == InvoicePaymentStatus.Paid || paymentDetails.BalanceDue <= 0m);

        // Check if there's a payment link stored
        var paymentUrl = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkUrl);
        if (string.IsNullOrEmpty(paymentUrl) || isRefunded || isChargedBack)
        {
            if (isPaid || invoice.IsCancelled || isRefunded || isChargedBack)
            {
                return new PaymentLinkInfo
                {
                    IsPaid = isPaid,
                    IsCancelled = invoice.IsCancelled,
                    IsRefunded = isRefunded,
                    IsChargedBack = isChargedBack
                };
            }

            return null;
        }

        // Extract stored values
        var providerLinkId = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId);
        var providerAlias = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias);
        var providerDisplayName = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderDisplayName);
        var createdAtStr = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkCreatedAt);
        var createdBy = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkCreatedBy);
        var amountStr = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkAmount);
        var currencyCode = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkCurrency) ?? invoice.CurrencyCode;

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
            IsAmountStale = isAmountStale
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeactivatePaymentLinkAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<bool>();

        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            Invoice? invoice;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                invoice = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken));
                readScope.Complete();
            }

            if (invoice is null)
            {
                crudResult.AddErrorMessage("Invoice not found.");
                return;
            }

            // Check if there's a payment link to deactivate
            var providerLinkId = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId);
            if (string.IsNullOrEmpty(providerLinkId))
            {
                crudResult.AddErrorMessage("No active payment link found.");
                return;
            }

            var providerAlias = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias);

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            // Call the provider to deactivate outside any DB scope (inside the invoice's own store scope)
            if (!string.IsNullOrEmpty(providerAlias))
            {
                var provider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: false, cancellationToken);
                if (provider is not null)
                {
                    var deactivated = await provider.Provider.DeactivatePaymentLinkAsync(providerLinkId, cancellationToken);
                    if (!deactivated)
                    {
                        logger.LogWarning(
                            "Failed to deactivate payment link {LinkId} with provider {Provider} for invoice {InvoiceId}",
                            providerLinkId, providerAlias, invoiceId);
                        // Continue anyway to clear local data
                    }
                }
            }

            // Clear the payment link data in a short write scope
            using (var writeScope = efCoreScopeProvider.CreateScope())
            {
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var trackedInvoice = await db.Invoices
                        .ApplyStoreScope(storeContext, x => x.StoreId)
                        .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken);

                    if (trackedInvoice is null)
                    {
                        return false;
                    }

                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkUrl);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkProviderId);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkProviderAlias);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkProviderDisplayName);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkCreatedAt);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkCreatedBy);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkAmount);
                    trackedInvoice.ExtendedData.Remove(KeyPaymentLinkCurrency);
                    trackedInvoice.DateUpdated = DateTime.UtcNow;

                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });
                writeScope.Complete();
            }

            logger.LogInformation("Deactivated payment link for invoice {InvoiceId}", invoiceId);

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

    private static string? GetExtendedDataString(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var rawValue))
        {
            return null;
        }

        return rawValue.UnwrapJsonElement() as string;
    }
}
