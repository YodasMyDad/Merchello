using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Service for creating and managing payment links for invoices.
/// </summary>
public class PaymentLinkService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    ILogger<PaymentLinkService> logger) : IPaymentLinkService
{
    // ExtendedData keys for payment link storage
    private const string KeyPaymentLinkUrl = "PaymentLink:Url";
    private const string KeyPaymentLinkProviderId = "PaymentLink:ProviderId";
    private const string KeyPaymentLinkProviderAlias = "PaymentLink:ProviderAlias";
    private const string KeyPaymentLinkProviderDisplayName = "PaymentLink:ProviderDisplayName";
    private const string KeyPaymentLinkCreatedAt = "PaymentLink:CreatedAt";
    private const string KeyPaymentLinkCreatedBy = "PaymentLink:CreatedBy";

    /// <inheritdoc />
    public async Task<CrudResult<PaymentLinkInfo>> CreatePaymentLinkAsync(
        Guid invoiceId,
        string providerAlias,
        string? createdBy = null,
        CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<PaymentLinkInfo>();

        // Get the provider
        var registeredProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, cancellationToken);
        if (registeredProvider is null)
        {
            crudResult.AddErrorMessage($"Payment provider '{providerAlias}' not found or not enabled.");
            return crudResult;
        }

        // Check if provider supports payment links
        if (!registeredProvider.Metadata.SupportsPaymentLinks)
        {
            crudResult.AddErrorMessage($"Payment provider '{providerAlias}' does not support payment links.");
            return crudResult;
        }

        // Load the invoice in a short-lived read scope before external provider calls
        Invoice? invoice;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            invoice = await readScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, cancellationToken));
            readScope.Complete();
        }

        if (invoice is null)
        {
            crudResult.AddErrorMessage("Invoice not found, deleted, or cancelled.");
            return crudResult;
        }

        // Calculate balance due using the single source of truth
        var payments = await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken);
        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        if (paymentDetails.Status == InvoicePaymentStatus.Paid)
        {
            crudResult.AddErrorMessage("Cannot create payment link for an already paid invoice.");
            return crudResult;
        }

        if (paymentDetails.BalanceDue <= 0m)
        {
            crudResult.AddErrorMessage("No balance due on this invoice.");
            return crudResult;
        }

        // Check if there's an existing active payment link
        var existingUrl = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkUrl);
        if (!string.IsNullOrEmpty(existingUrl))
        {
            // Deactivate the existing link first
            var existingProviderId = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId);
            var existingProviderAlias = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias);

            if (!string.IsNullOrEmpty(existingProviderId) && !string.IsNullOrEmpty(existingProviderAlias))
            {
                var existingProvider = await providerManager.GetProviderAsync(existingProviderAlias, requireEnabled: false, cancellationToken);
                if (existingProvider is not null)
                {
                    await existingProvider.Provider.DeactivatePaymentLinkAsync(existingProviderId, cancellationToken);
                }
            }
        }

        // Build the payment link request
        var request = new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = paymentDetails.BalanceDue,
            Currency = invoice.CurrencyCode,
            CustomerEmail = invoice.BillingAddress.Email,
            CustomerName = invoice.BillingAddress.Name,
            Description = $"Invoice {invoice.InvoiceNumber} - Balance due",
            Metadata = new Dictionary<string, string>
            {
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
            return crudResult;
        }

        // Store the payment link data in ExtendedData inside a short write scope
        var now = DateTime.UtcNow;
        bool saved;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            saved = await writeScope.ExecuteWithContextAsync(async db =>
            {
                var trackedInvoice = await db.Invoices
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted && !x.IsCancelled, cancellationToken);

                if (trackedInvoice is null)
                {
                    return false;
                }

                trackedInvoice.ExtendedData[KeyPaymentLinkUrl] = result.PaymentUrl!;
                trackedInvoice.ExtendedData[KeyPaymentLinkProviderId] = result.ProviderLinkId!;
                trackedInvoice.ExtendedData[KeyPaymentLinkProviderAlias] = providerAlias;
                trackedInvoice.ExtendedData[KeyPaymentLinkProviderDisplayName] = registeredProvider.DisplayName;
                trackedInvoice.ExtendedData[KeyPaymentLinkCreatedAt] = now.ToString("O");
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
                return true;
            });
            writeScope.Complete();
        }

        if (!saved)
        {
            crudResult.AddErrorMessage("Invoice not found, deleted, or cancelled.");
            return crudResult;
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
            IsPaid = false
        };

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
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken));
            scope.Complete();
        }

        if (invoice is null)
        {
            return null;
        }

        // Check if there's a payment link stored
        var paymentUrl = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkUrl);
        if (string.IsNullOrEmpty(paymentUrl))
        {
            return null;
        }

        // Get payment status
        var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);

        // Extract stored values
        var providerLinkId = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId);
        var providerAlias = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias);
        var providerDisplayName = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderDisplayName);
        var createdAtStr = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkCreatedAt);
        var createdBy = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkCreatedBy);

        DateTime? createdAt = null;
        if (!string.IsNullOrEmpty(createdAtStr) &&
            DateTime.TryParse(createdAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            createdAt = parsed;
        }

        return new PaymentLinkInfo
        {
            PaymentUrl = paymentUrl,
            ProviderLinkId = providerLinkId,
            ProviderAlias = providerAlias,
            ProviderDisplayName = providerDisplayName,
            CreatedAt = createdAt,
            CreatedBy = createdBy,
            IsPaid = paymentStatus == InvoicePaymentStatus.Paid
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeactivatePaymentLinkAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var crudResult = new CrudResult<bool>();

        Invoice? invoice;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            invoice = await readScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == invoiceId && !x.IsDeleted, cancellationToken));
            readScope.Complete();
        }

        if (invoice is null)
        {
            crudResult.AddErrorMessage("Invoice not found.");
            return crudResult;
        }

        // Check if there's a payment link to deactivate
        var providerLinkId = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderId);
        if (string.IsNullOrEmpty(providerLinkId))
        {
            crudResult.AddErrorMessage("No active payment link found.");
            return crudResult;
        }

        var providerAlias = GetExtendedDataString(invoice.ExtendedData, KeyPaymentLinkProviderAlias);

        // Call the provider to deactivate outside any DB scope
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
            await writeScope.ExecuteWithContextAsync<bool>(async db =>
            {
                var trackedInvoice = await db.Invoices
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
                trackedInvoice.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        logger.LogInformation("Deactivated payment link for invoice {InvoiceId}", invoiceId);

        crudResult.ResultObject = true;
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
