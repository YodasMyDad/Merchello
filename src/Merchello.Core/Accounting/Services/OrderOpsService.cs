using System.Net.Mail;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Implements Order Ops Cockpit operations: invoice tags, archiving, dynamic filter options,
/// bulk order actions, email delivery logs, resending order emails, and duplicating orders to draft orders.
/// </summary>
public class OrderOpsService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    IShipmentService shipmentService,
    IPaymentService paymentService,
    ICustomOrderStatusService customOrderStatusService,
    IDraftOrderService draftOrderService,
    IEmailConfigurationService emailConfigurationService,
    IEmailService emailService,
    ILogger<OrderOpsService> logger,
    IPaymentProviderManager? paymentProviderManager = null,
    IStoreContext? storeContext = null,
    IOrderStatusLookupService? orderStatusLookupService = null,
    ICurrencyService? currencyService = null,
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : IOrderOpsService
{
    public const int MaxBulkBatchSize = 200;

    /// <inheritdoc />
    public async Task<List<string>> GetAllInvoiceTagsAsync(
        string? search = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 200);
        using var scope = efCoreScopeProvider.CreateScope();
        var rawTagColumns = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .AsNoTracking()
                .Where(i => !i.IsDeleted && i.TagsJson != null && i.TagsJson != "")
                .Select(i => i.TagsJson!)
                .Distinct()
                .ToListAsync(ct));
        scope.Complete();

        var uniqueTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawJson in rawTagColumns)
        {
            foreach (var tag in InvoiceTagHelper.ParseTags(rawJson))
            {
                uniqueTags.TryAdd(tag, tag);
            }
        }

        IEnumerable<string> filtered = uniqueTags.Values;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(t => t.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return filtered
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<OrderFilterOptionsDto> GetOrderFilterOptionsAsync(CancellationToken ct = default)
    {
        (List<string> channels,
            List<string> currencies,
            List<InvoiceSource> rawSources,
            List<string> rawTags,
            List<string> paymentAliases,
            List<OrderFilterWarehouseOptionDto> warehouses,
            List<OrderFilterCustomStatusOptionDto> customStatuses) snapshot;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            snapshot = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoicesQuery = db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .AsNoTracking()
                    .Where(i => !i.IsDeleted);

                var channels = await invoicesQuery
                    .Where(i => i.Channel != null && i.Channel != "")
                    .Select(i => i.Channel)
                    .Distinct()
                    .ToListAsync(ct);

                var currencies = await invoicesQuery
                    .Where(i => i.CurrencyCode != null && i.CurrencyCode != "")
                    .Select(i => i.CurrencyCode)
                    .Distinct()
                    .ToListAsync(ct);

                var rawSources = await invoicesQuery
                    .Where(i => i.Source != null)
                    .Select(i => i.Source!)
                    .Distinct()
                    .ToListAsync(ct);

                var rawTags = await invoicesQuery
                    .Where(i => i.TagsJson != null && i.TagsJson != "")
                    .Select(i => i.TagsJson!)
                    .Distinct()
                    .ToListAsync(ct);

                var paymentAliases = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.PaymentProviderAlias != null && p.PaymentProviderAlias != "")
                    .Join(
                        invoicesQuery.Select(i => i.Id),
                        p => p.InvoiceId,
                        id => id,
                        (p, _) => p.PaymentProviderAlias!)
                    .Distinct()
                    .ToListAsync(ct);

                var warehouseQuery = db.Warehouses.AsNoTracking();
                if (storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty)
                {
                    var activeStoreId = storeContext.CurrentStoreId;
                    var scopedWarehouseIds = await db.MerchelloStoreWarehouses
                        .AsNoTracking()
                        .Where(sw => sw.StoreId == activeStoreId)
                        .Select(sw => sw.WarehouseId)
                        .ToListAsync(ct);
                    if (scopedWarehouseIds.Count > 0)
                    {
                        warehouseQuery = warehouseQuery.Where(w => scopedWarehouseIds.Contains(w.Id));
                    }
                }

                var warehouses = await warehouseQuery
                    .OrderBy(w => w.Name)
                    .Select(w => new OrderFilterWarehouseOptionDto
                    {
                        Id = w.Id,
                        Name = w.Name ?? "Warehouse"
                    })
                    .ToListAsync(ct);

                var customStatuses = await db.CustomOrderStatuses
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .AsNoTracking()
                    .Where(s => s.IsActive)
                    .OrderBy(s => s.SortOrder)
                    .ThenBy(s => s.Name)
                    .Select(s => new OrderFilterCustomStatusOptionDto
                    {
                        Id = s.Id,
                        Alias = s.Alias,
                        Name = s.Name,
                        ColorHex = s.ColorHex
                    })
                    .ToListAsync(ct);

                return (channels, currencies, rawSources, rawTags, paymentAliases, warehouses, customStatuses);
            });
            scope.Complete();
        }

        var sourceTypes = snapshot.rawSources
            .Select(s => s.Type?.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tagMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawTagJson in snapshot.rawTags)
        {
            foreach (var tag in InvoiceTagHelper.ParseTags(rawTagJson))
            {
                tagMap.TryAdd(tag, tag);
            }
        }

        var providerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (paymentProviderManager != null)
        {
            var registeredProviders = await paymentProviderManager.GetAvailableProvidersAsync(ct);
            foreach (var registered in registeredProviders)
            {
                if (!string.IsNullOrWhiteSpace(registered.Metadata.Alias))
                {
                    providerMap.TryAdd(
                        registered.Metadata.Alias,
                        string.IsNullOrWhiteSpace(registered.DisplayName)
                            ? registered.Metadata.DisplayName
                            : registered.DisplayName);
                }
            }
        }

        foreach (var alias in snapshot.paymentAliases)
        {
            providerMap.TryAdd(alias, alias);
        }

        var paymentProviders = providerMap
            .OrderBy(kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new OrderFilterProviderOptionDto
            {
                Alias = kvp.Key,
                DisplayName = kvp.Value
            })
            .ToList();

        return new OrderFilterOptionsDto
        {
            Channels = snapshot.channels
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            SourceTypes = sourceTypes,
            Currencies = snapshot.currencies
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Tags = tagMap.Values
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Warehouses = snapshot.warehouses,
            CustomOrderStatuses = snapshot.customStatuses,
            PaymentProviders = paymentProviders
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<List<string>>> UpdateInvoiceTagsAsync(
        UpdateInvoiceTagsParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<List<string>>();
        var normalizedTags = InvoiceTagHelper.NormalizeTags(parameters.Tags);

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, ct);

            if (invoice == null)
            {
                return (Found: false, Tags: new List<string>());
            }

            invoice.SetTags(normalizedTags);
            invoice.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return (Found: true, Tags: invoice.Tags);
        }, ct);
        scope.Complete();

        if (!updated.Found)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        result.ResultObject = updated.Tags;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Invoice>> SetInvoiceArchivedAsync(
        SetInvoiceArchivedParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Invoice>();

        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var found = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, ct);

            if (found == null)
            {
                return null;
            }

            if (found.IsArchived != parameters.IsArchived)
            {
                var now = DateTime.UtcNow;
                found.IsArchived = parameters.IsArchived;
                found.ArchivedAtUtc = parameters.IsArchived ? now : null;
                found.DateUpdated = now;
                found.Notes ??= [];
                found.Notes.Add(new InvoiceNote
                {
                    DateCreated = now,
                    AuthorId = parameters.AuthorId,
                    Author = parameters.AuthorName ?? "Staff",
                    VisibleToCustomer = false,
                    Description = parameters.IsArchived ? "Order archived" : "Order unarchived"
                });
                await db.SaveChangesAsync(ct);
            }

            return found;
        }, ct);
        scope.Complete();

        if (invoice == null)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        result.ResultObject = invoice;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkUpdateTagsAsync(
        BulkOrderTagsParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        var addTags = InvoiceTagHelper.NormalizeTags(parameters.AddTags);
        var removeTags = new HashSet<string>(
            InvoiceTagHelper.NormalizeTags(parameters.RemoveTags),
            StringComparer.OrdinalIgnoreCase);

        if (addTags.Count == 0 && removeTags.Count == 0)
        {
            result.AddErrorMessage("Specify at least one tag to add or remove.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var batchResult = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invoices = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                .ToListAsync(ct);

            var byId = invoices.ToDictionary(i => i.Id);
            var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };
            var now = DateTime.UtcNow;
            var anyModified = false;

            foreach (var invoiceId in distinctIds)
            {
                if (!byId.TryGetValue(invoiceId, out var invoice))
                {
                    response.FailedCount++;
                    response.Items.Add(new BulkOrderActionItemResultDto
                    {
                        InvoiceId = invoiceId,
                        Succeeded = false,
                        Message = "Invoice not found or outside store scope."
                    });
                    continue;
                }

                var currentTags = invoice.Tags;
                var updatedTags = currentTags
                    .Where(t => !removeTags.Contains(t))
                    .Concat(addTags)
                    .ToList();
                var normalizedUpdated = InvoiceTagHelper.NormalizeTags(updatedTags);

                var unchanged = currentTags.Count == normalizedUpdated.Count &&
                                currentTags.Zip(normalizedUpdated)
                                    .All(pair => string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));

                if (unchanged)
                {
                    response.SkippedCount++;
                    response.Items.Add(new BulkOrderActionItemResultDto
                    {
                        InvoiceId = invoice.Id,
                        InvoiceNumber = invoice.InvoiceNumber,
                        Succeeded = true,
                        Skipped = true,
                        Message = "Tags unchanged."
                    });
                    continue;
                }

                invoice.SetTags(normalizedUpdated);
                invoice.DateUpdated = now;
                anyModified = true;
                response.SucceededCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true
                });
            }

            if (anyModified)
            {
                await db.SaveChangesAsync(ct);
            }

            return response;
        }, ct);
        scope.Complete();

        result.ResultObject = batchResult;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkSetArchivedAsync(
        BulkOrderArchiveParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var batchResult = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invoices = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                .ToListAsync(ct);

            var byId = invoices.ToDictionary(i => i.Id);
            var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };
            var now = DateTime.UtcNow;
            var anyModified = false;

            foreach (var invoiceId in distinctIds)
            {
                if (!byId.TryGetValue(invoiceId, out var invoice))
                {
                    response.FailedCount++;
                    response.Items.Add(new BulkOrderActionItemResultDto
                    {
                        InvoiceId = invoiceId,
                        Succeeded = false,
                        Message = "Invoice not found or outside store scope."
                    });
                    continue;
                }

                if (invoice.IsArchived == parameters.IsArchived)
                {
                    response.SkippedCount++;
                    response.Items.Add(new BulkOrderActionItemResultDto
                    {
                        InvoiceId = invoice.Id,
                        InvoiceNumber = invoice.InvoiceNumber,
                        Succeeded = true,
                        Skipped = true,
                        Message = parameters.IsArchived ? "Already archived." : "Already active."
                    });
                    continue;
                }

                invoice.IsArchived = parameters.IsArchived;
                invoice.ArchivedAtUtc = parameters.IsArchived ? now : null;
                invoice.DateUpdated = now;
                invoice.Notes ??= [];
                invoice.Notes.Add(new InvoiceNote
                {
                    DateCreated = now,
                    AuthorId = parameters.AuthorId,
                    Author = parameters.AuthorName ?? "Staff",
                    VisibleToCustomer = false,
                    Description = parameters.IsArchived ? "Order archived (bulk action)" : "Order unarchived (bulk action)"
                });
                anyModified = true;
                response.SucceededCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true
                });
            }

            if (anyModified)
            {
                await db.SaveChangesAsync(ct);
            }

            return response;
        }, ct);
        scope.Complete();

        result.ResultObject = batchResult;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkFulfillAsync(
        BulkOrderFulfillParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        // Load minimal invoice/order/shipment graph outside nested mutation scopes
        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.Shipments)!
                            .ThenInclude(s => s.Warehouse)
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var byId = invoices.ToDictionary(i => i.Id);
        var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };

        foreach (var invoiceId in distinctIds)
        {
            if (!byId.TryGetValue(invoiceId, out var invoice))
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceId,
                    Succeeded = false,
                    Message = "Invoice not found or outside store scope."
                });
                continue;
            }

            if (invoice.IsCancelled)
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "Cancelled invoice skipped."
                });
                continue;
            }

            var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoice.StoreId, ct);
            using var invoiceStoreScope = storeScopeTarget.HasValue
                ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
                : null;

            var shipmentsCreated = 0;
            string? firstError = null;

            foreach (var order in invoice.Orders ?? [])
            {
                if (order.Status is OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.Cancelled
                    or OrderStatus.OnHold or OrderStatus.AwaitingStock)
                {
                    continue;
                }

                var remainingByLineId = CalculateRemainingShippableQuantities(order);
                if (remainingByLineId.Count == 0)
                {
                    continue;
                }

                var createResult = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
                {
                    OrderId = order.Id,
                    LineItems = remainingByLineId,
                    Carrier = string.IsNullOrWhiteSpace(parameters.Carrier) ? null : parameters.Carrier.Trim(),
                    MarkAsShipped = parameters.MarkAsShipped
                }, ct);

                if (createResult.Success && createResult.ResultObject != null)
                {
                    shipmentsCreated++;
                }
                else
                {
                    firstError ??= createResult.Messages
                        .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                        ?? "Failed to create shipment.";
                }
            }

            if (shipmentsCreated > 0 && firstError == null)
            {
                response.SucceededCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true
                });
            }
            else if (firstError != null)
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = false,
                    Message = firstError
                });
            }
            else
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "No fulfillable items remaining."
                });
            }
        }

        result.ResultObject = response;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkCaptureAsync(
        BulkOrderCaptureParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Payments)
                    .AsNoTracking()
                    .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var byId = invoices.ToDictionary(i => i.Id);
        var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };

        foreach (var invoiceId in distinctIds)
        {
            if (!byId.TryGetValue(invoiceId, out var invoice))
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceId,
                    Succeeded = false,
                    Message = "Invoice not found or outside store scope."
                });
                continue;
            }

            if (invoice.IsCancelled)
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "Cancelled invoice skipped."
                });
                continue;
            }

            var authorizedPayments = (invoice.Payments ?? [])
                .Where(p => p.PaymentSuccess &&
                            p.PaymentType == PaymentType.Payment &&
                            p.CaptureStatus == PaymentCaptureStatus.Authorized)
                .ToList();

            if (authorizedPayments.Count == 0)
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "No authorized payments to capture."
                });
                continue;
            }

            var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoice.StoreId, ct);
            using var invoiceStoreScope = storeScopeTarget.HasValue
                ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
                : null;

            var capturedCount = 0;
            string? firstError = null;
            List<string> remarks = [];
            foreach (var payment in authorizedPayments)
            {
                var captureResult = await paymentService.CapturePaymentAsync(new CapturePaymentParameters
                {
                    PaymentId = payment.Id,
                    IdempotencyKey = $"bulk-capture-{payment.Id:N}"
                }, ct);

                var error = captureResult.Success
                    ? null
                    : captureResult.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message ?? "Failed to capture payment.";
                if (error == null)
                {
                    capturedCount++;
                    remarks.AddRange(captureResult.Messages.Select(m => m.Message).OfType<string>());
                }
                else if (error == PaymentAttemptLedger.NothingToCapture)
                {
                    remarks.Add(error);
                }
                else
                {
                    firstError ??= error;
                }
            }

            if (firstError == null)
            {
                var isSkipped = capturedCount == 0;
                response.SucceededCount += isSkipped ? 0 : 1;
                response.SkippedCount += isSkipped ? 1 : 0;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = isSkipped,
                    Message = remarks.Count == 0 ? null : string.Join(" ", remarks.Distinct())
                });
            }
            else
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = false,
                    Message = firstError
                });
            }
        }

        result.ResultObject = response;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkAssignCustomStatusAsync(
        BulkOrderCustomStatusParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders)
                    .AsNoTracking()
                    .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var byId = invoices.ToDictionary(i => i.Id);
        var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };

        foreach (var invoiceId in distinctIds)
        {
            if (!byId.TryGetValue(invoiceId, out var invoice))
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceId,
                    Succeeded = false,
                    Message = "Invoice not found or outside store scope."
                });
                continue;
            }

            var eligibleOrders = (invoice.Orders ?? [])
                .Where(o => o.Status != OrderStatus.Cancelled)
                .ToList();

            if (eligibleOrders.Count == 0)
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "No active orders to update."
                });
                continue;
            }

            var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoice.StoreId, ct);
            using var invoiceStoreScope = storeScopeTarget.HasValue
                ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
                : null;

            var updatedOrders = 0;
            var stayedOnHold = false;
            string? firstError = null;

            foreach (var order in eligibleOrders)
            {
                var assignResult = await customOrderStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
                {
                    OrderId = order.Id,
                    CustomOrderStatusId = parameters.CustomOrderStatusId,
                    SyncMappedOrderStatus = parameters.SyncMappedOrderStatus
                }, ct);

                if (assignResult.Success)
                {
                    updatedOrders++;
                    stayedOnHold |= parameters.SyncMappedOrderStatus &&
                                    assignResult.ResultObject?.IsHeldDespiteCustomStatus() == true;
                }
                else
                {
                    firstError ??= assignResult.Messages
                        .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                        ?? "Failed to assign custom status.";
                }
            }

            if (updatedOrders > 0 && firstError == null)
            {
                response.SucceededCount++;
                response.StayedOnHoldCount += stayedOnHold ? 1 : 0;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = true,
                    StayedOnHold = stayedOnHold
                });
            }
            else
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoice.Id,
                    InvoiceNumber = invoice.InvoiceNumber,
                    Succeeded = false,
                    StayedOnHold = stayedOnHold,
                    Message = firstError ?? "Failed to assign custom status."
                });
            }
        }

        result.ResultObject = response;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<BulkOrderActionResultDto>> BulkCancelAsync(
        BulkOrderCancelParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<BulkOrderActionResultDto>();
        var distinctIds = ValidateBatchIds(parameters.InvoiceIds, result);
        if (distinctIds == null)
        {
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Reason))
        {
            result.AddErrorMessage("Cancellation reason is required.");
            return result;
        }

        List<(Guid Id, string InvoiceNumber, Guid? StoreId, bool IsCancelled)> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
                (await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .AsNoTracking()
                    .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                    .Select(i => new { i.Id, i.InvoiceNumber, i.StoreId, i.IsCancelled })
                    .ToListAsync(ct))
                .Select(i => (i.Id, i.InvoiceNumber, i.StoreId, i.IsCancelled))
                .ToList());
            scope.Complete();
        }

        var byId = invoices.ToDictionary(i => i.Id);
        var response = new BulkOrderActionResultDto { RequestedCount = distinctIds.Count };

        foreach (var invoiceId in distinctIds)
        {
            if (!byId.TryGetValue(invoiceId, out var invoiceInfo))
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceId,
                    Succeeded = false,
                    Message = "Invoice not found or outside store scope."
                });
                continue;
            }

            if (invoiceInfo.IsCancelled)
            {
                response.SkippedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceInfo.Id,
                    InvoiceNumber = invoiceInfo.InvoiceNumber,
                    Succeeded = true,
                    Skipped = true,
                    Message = "Already cancelled."
                });
                continue;
            }

            var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoiceInfo.StoreId, ct);
            using var invoiceStoreScope = storeScopeTarget.HasValue
                ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
                : null;

            var cancelResult = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
            {
                InvoiceId = invoiceInfo.Id,
                Reason = parameters.Reason.Trim(),
                AuthorId = parameters.AuthorId,
                AuthorName = parameters.AuthorName
            }, ct);

            if (cancelResult.Success)
            {
                response.SucceededCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceInfo.Id,
                    InvoiceNumber = invoiceInfo.InvoiceNumber,
                    Succeeded = true
                });
            }
            else
            {
                response.FailedCount++;
                response.Items.Add(new BulkOrderActionItemResultDto
                {
                    InvoiceId = invoiceInfo.Id,
                    InvoiceNumber = invoiceInfo.InvoiceNumber,
                    Succeeded = false,
                    Message = cancelResult.Messages
                        .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                        ?? "Unable to cancel invoice."
                });
            }
        }

        result.ResultObject = response;
        return result;
    }

    /// <inheritdoc />
    public async Task<List<OrderEmailDeliveryDto>> GetInvoiceEmailDeliveriesAsync(
        Guid invoiceId,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var deliveries = await scope.ExecuteWithContextAsync(async db =>
        {
            var exists = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .AsNoTracking()
                .AnyAsync(i => i.Id == invoiceId && !i.IsDeleted, ct);

            if (!exists)
            {
                return [];
            }

            var orderIds = await db.Orders
                .AsNoTracking()
                .Where(o => o.InvoiceId == invoiceId)
                .Select(o => o.Id)
                .ToListAsync(ct);

            var shipmentIds = orderIds.Count > 0
                ? await db.Shipments
                    .AsNoTracking()
                    .Where(s => orderIds.Contains(s.OrderId))
                    .Select(s => s.Id)
                    .ToListAsync(ct)
                : [];

            var paymentIds = await db.Payments
                .AsNoTracking()
                .Where(p => p.InvoiceId == invoiceId)
                .Select(p => p.Id)
                .ToListAsync(ct);

            var returnIds = await db.Returns
                .AsNoTracking()
                .Where(r => r.InvoiceId == invoiceId)
                .Select(r => r.Id)
                .ToListAsync(ct);

            return await db.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email &&
                            d.EntityId.HasValue &&
                            ((d.EntityType == "Invoice" && d.EntityId == invoiceId) ||
                             (d.EntityType == "Order" && orderIds.Contains(d.EntityId.Value)) ||
                             (d.EntityType == "Shipment" && shipmentIds.Contains(d.EntityId.Value)) ||
                             (d.EntityType == "Payment" && paymentIds.Contains(d.EntityId.Value)) ||
                             (d.EntityType == "Return" && returnIds.Contains(d.EntityId.Value))))
                .OrderByDescending(d => d.DateCreated)
                .Take(100)
                .ToListAsync(ct);
        });
        scope.Complete();

        return deliveries.Select(MapDeliveryDto).ToList();
    }

    /// <inheritdoc />
    public async Task<CrudResult<ResendOrderEmailResultDto>> ResendOrderEmailAsync(
        ResendOrderEmailParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ResendOrderEmailResultDto>();

        string? recipientOverride = null;
        if (!string.IsNullOrWhiteSpace(parameters.RecipientEmail))
        {
            var trimmed = parameters.RecipientEmail.Trim();
            if (!MailAddress.TryCreate(trimmed, out var parsed) ||
                !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                result.AddErrorMessage("Invalid recipient email address.");
                return result;
            }

            recipientOverride = parsed.Address;
        }

        // Load fully hydrated invoice graph inside active store scope
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.Shipments)!
                            .ThenInclude(s => s.Warehouse)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.CustomOrderStatus)
                    .Include(i => i.Payments)
                    .AsNoTracking()
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, ct));
            scope.Complete();
        }

        if (invoice == null)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        // Re-link inverse navigation properties for Razor templates and token resolvers
        foreach (var order in invoice.Orders ?? [])
        {
            order.Invoice = invoice;
            foreach (var shipment in order.Shipments ?? [])
            {
                shipment.Order = order;
            }
        }

        foreach (var payment in invoice.Payments ?? [])
        {
            payment.Invoice = invoice;
        }

        var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoice.StoreId, ct);
        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        string? orderStatusUrl = null;
        if (orderStatusLookupService != null)
        {
            try
            {
                orderStatusUrl = await orderStatusLookupService.BuildOrderStatusUrlAsync(invoice, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not build signed OrderStatusUrl when resending email for invoice {InvoiceId}.", invoice.Id);
            }
        }

        void EnrichStatusUrl(MerchelloNotification notif)
        {
            if (!string.IsNullOrWhiteSpace(orderStatusUrl))
            {
                notif.State[Constants.NotificationStateKeys.OrderStatusUrl] = orderStatusUrl;
            }
        }

        var queuedDeliveries = new List<OutboundDelivery>();
        var deliveredCount = 0;
        string resolvedTopic;
        string emailLabel;

        switch (parameters.EmailType)
        {
            case OrderEmailType.OrderConfirmation:
            {
                emailLabel = "Order Confirmation";
                var configs = FilterCustomerFacingConfigs(
                    await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.InvoiceCreated, ct));
                if (configs.Count > 0)
                {
                    resolvedTopic = Constants.EmailTopics.InvoiceCreated;
                    var notification = new InvoiceSavedNotification(invoice);
                    EnrichStatusUrl(notification);
                    (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                        configs, notification, invoice.Id, "Invoice", recipientOverride, ct);
                }
                else
                {
                    var orderConfigs = FilterCustomerFacingConfigs(
                        await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.OrderCreated, ct));
                    var firstOrder = invoice.Orders?.FirstOrDefault();
                    if (orderConfigs.Count == 0 || firstOrder == null)
                    {
                        result.AddErrorMessage("No enabled customer-facing Order Confirmation email configuration was found. Enable an 'invoice.created' email under Settings > Emails.");
                        return result;
                    }

                    resolvedTopic = Constants.EmailTopics.OrderCreated;
                    var notification = new OrderCreatedNotification(firstOrder);
                    EnrichStatusUrl(notification);
                    (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                        orderConfigs, notification, firstOrder.Id, "Order", recipientOverride, ct);
                }

                break;
            }

            case OrderEmailType.Invoice:
            {
                emailLabel = "Invoice";
                var latestPayment = (invoice.Payments ?? [])
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                    .OrderByDescending(p => p.DateCreated)
                    .FirstOrDefault();

                IReadOnlyList<EmailConfiguration> configs = [];
                if (latestPayment != null)
                {
                    configs = FilterCustomerFacingConfigs(
                        await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.InvoicePaid, ct));
                    if (configs.Count > 0)
                    {
                        resolvedTopic = Constants.EmailTopics.InvoicePaid;
                        var notification = new PaymentCreatedNotification(latestPayment);
                        EnrichStatusUrl(notification);
                        (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                            configs, notification, invoice.Id, "Invoice", recipientOverride, ct);
                        break;
                    }

                    configs = FilterCustomerFacingConfigs(
                        await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.PaymentCreated, ct));
                    if (configs.Count > 0)
                    {
                        resolvedTopic = Constants.EmailTopics.PaymentCreated;
                        var notification = new PaymentCreatedNotification(latestPayment);
                        EnrichStatusUrl(notification);
                        (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                            configs, notification, latestPayment.Id, "Payment", recipientOverride, ct);
                        break;
                    }
                }

                configs = FilterCustomerFacingConfigs(
                    await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.InvoiceCreated, ct));
                if (configs.Count == 0)
                {
                    result.AddErrorMessage("No enabled customer-facing Invoice or Payment Receipt email configuration was found. Enable an 'invoice.paid', 'payment.created', or 'invoice.created' email under Settings > Emails.");
                    return result;
                }

                resolvedTopic = Constants.EmailTopics.InvoiceCreated;
                var fallbackNotification = new InvoiceSavedNotification(invoice);
                EnrichStatusUrl(fallbackNotification);
                (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                    configs, fallbackNotification, invoice.Id, "Invoice", recipientOverride, ct);
                break;
            }

            case OrderEmailType.ShippingConfirmation:
            {
                emailLabel = "Shipping Confirmation";
                var dispatchedShipments = (invoice.Orders ?? [])
                    .SelectMany(o => o.Shipments ?? [])
                    .Where(s => s.Status is ShipmentStatus.Shipped
                        or ShipmentStatus.Delivered
                        or ShipmentStatus.ReadyForPickup
                        or ShipmentStatus.PickedUp)
                    .ToList();

                var targetShipment = parameters.ShipmentId.HasValue
                    ? dispatchedShipments.FirstOrDefault(s => s.Id == parameters.ShipmentId.Value)
                    : dispatchedShipments
                        .OrderByDescending(s => s.PickedUpDate ?? s.ReadyForPickupDate ?? s.ShippedDate ?? s.ActualDeliveryDate ?? s.DateCreated)
                        .FirstOrDefault();

                if (targetShipment == null)
                {
                    result.AddErrorMessage("No dispatched or ready-for-pickup shipment exists on this order to resend a confirmation for.");
                    return result;
                }

                if (targetShipment.ShipmentType == ShipmentType.LocalPickup)
                {
                    var isPickedUp = targetShipment.Status == ShipmentStatus.PickedUp;
                    emailLabel = isPickedUp ? "Pickup Confirmation" : "Ready for Pickup";
                    var pickupTopic = isPickedUp
                        ? Constants.EmailTopics.ShipmentPickedUp
                        : Constants.EmailTopics.ShipmentReadyForPickup;
                    var pickupConfigs = FilterCustomerFacingConfigs(
                        await emailConfigurationService.GetEnabledByTopicAsync(pickupTopic, ct));
                    if (pickupConfigs.Count == 0)
                    {
                        result.AddErrorMessage($"No enabled customer-facing '{pickupTopic}' email configuration was found under Settings > Emails.");
                        return result;
                    }

                    resolvedTopic = pickupTopic;
                    var pickupNotification = new ShipmentStatusChangedNotification(
                        targetShipment,
                        isPickedUp ? ShipmentStatus.ReadyForPickup : ShipmentStatus.Preparing,
                        targetShipment.Status);
                    EnrichStatusUrl(pickupNotification);
                    (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                        pickupConfigs, pickupNotification, targetShipment.Id, "Shipment", recipientOverride, ct);
                    break;
                }

                var shippedConfigs = FilterCustomerFacingConfigs(
                    await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.ShipmentShipped, ct));
                if (shippedConfigs.Count > 0)
                {
                    resolvedTopic = Constants.EmailTopics.ShipmentShipped;
                    var notification = new ShipmentStatusChangedNotification(
                        targetShipment,
                        ShipmentStatus.Preparing,
                        targetShipment.Status);
                    EnrichStatusUrl(notification);
                    (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                        shippedConfigs, notification, targetShipment.Id, "Shipment", recipientOverride, ct);
                }
                else
                {
                    var createdConfigs = FilterCustomerFacingConfigs(
                        await emailConfigurationService.GetEnabledByTopicAsync(Constants.EmailTopics.ShipmentCreated, ct));
                    if (createdConfigs.Count == 0)
                    {
                        result.AddErrorMessage("No enabled customer-facing Shipping Confirmation email configuration was found. Enable a 'shipment.shipped' or 'shipment.created' email under Settings > Emails.");
                        return result;
                    }

                    resolvedTopic = Constants.EmailTopics.ShipmentCreated;
                    var notification = new ShipmentCreatedNotification(targetShipment);
                    EnrichStatusUrl(notification);
                    (queuedDeliveries, deliveredCount) = await QueueAndDeliverAsync(
                        createdConfigs, notification, targetShipment.Id, "Shipment", recipientOverride, ct);
                }

                break;
            }

            default:
                result.AddErrorMessage("Unsupported order email type.");
                return result;
        }

        // Reload fresh delivery statuses from DB after inline delivery attempts
        var deliveryIds = queuedDeliveries.Select(d => d.Id).ToList();
        List<OutboundDelivery> refreshedDeliveries = [];
        if (deliveryIds.Count > 0)
        {
            using var readScope = efCoreScopeProvider.CreateScope();
            refreshedDeliveries = await readScope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .AsNoTracking()
                    .Where(d => deliveryIds.Contains(d.Id))
                    .OrderByDescending(d => d.DateCreated)
                    .ToListAsync(CancellationToken.None));
            readScope.Complete();
        }

        var recipientSummary = recipientOverride
            ?? refreshedDeliveries.FirstOrDefault()?.EmailRecipients
            ?? invoice.BillingAddress?.Email
            ?? "customer";

        await AppendTimelineNoteAsync(
            invoice.Id,
            $"Resent {emailLabel} email to {recipientSummary}",
            parameters.AuthorId,
            parameters.AuthorName,
            CancellationToken.None);

        result.ResultObject = new ResendOrderEmailResultDto
        {
            Topic = resolvedTopic,
            QueuedCount = queuedDeliveries.Count,
            DeliveredCount = deliveredCount,
            Deliveries = refreshedDeliveries.Select(MapDeliveryDto).ToList()
        };
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<DraftOrder>> DuplicateOrderToDraftAsync(
        DuplicateOrderToDraftParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DraftOrder>();

        Invoice? invoice;
        bool customerActive = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, customerActive) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundInvoice = await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .AsNoTracking()
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, ct);

                if (foundInvoice == null)
                {
                    return ((Invoice?)null, false);
                }

                var isCustomerActive = foundInvoice.CustomerId != Guid.Empty &&
                    await db.Customers
                        .AsNoTracking()
                        .AnyAsync(c => c.Id == foundInvoice.CustomerId && !c.IsAnonymized, ct);

                return (foundInvoice, isCustomerActive);
            });
            scope.Complete();
        }

        if (invoice == null)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        var storeScopeTarget = await ResolveInvoiceStoreScopeTargetAsync(invoice.StoreId, ct);
        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        var orders = invoice.Orders?.ToList() ?? [];
        var lineItemDtos = new List<CreateDraftOrderLineItemDto>();
        var hadSubscriptionLines = false;
        var hadZeroTrialLines = false;
        var allLocalPickupOrders = orders.Count > 0 && orders.All(o => o.FulfillmentType == ShipmentType.LocalPickup);
        var hadAnyLocalPickupOrder = orders.Any(o => o.FulfillmentType == ShipmentType.LocalPickup);
        var nonPickupOrders = orders.Where(o => o.FulfillmentType != ShipmentType.LocalPickup).ToList();

        var storeSettings = storeSettingsService != null ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello : null;
        var storeCurrencyCode = !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? invoice.StoreCurrencyCode.Trim()
            : storeSettings?.StoreCurrencyCode ?? invoice.CurrencyCode;
        var invoiceCurrencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? invoice.CurrencyCode.Trim()
            : storeCurrencyCode;
        var isMultiCurrency = !string.IsNullOrWhiteSpace(storeCurrencyCode) &&
                              !string.Equals(invoiceCurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);

        decimal? presentmentToStoreRate = null;
        if (isMultiCurrency)
        {
            if (invoice.PricingExchangeRate is > 0m)
            {
                presentmentToStoreRate = invoice.PricingExchangeRate.Value;
            }
            else if (exchangeRateCache != null)
            {
                var cachedRate = await exchangeRateCache.GetRateAsync(invoiceCurrencyCode, storeCurrencyCode, ct);
                if (cachedRate is > 0m)
                {
                    presentmentToStoreRate = cachedRate.Value;
                }
            }
        }

        decimal ConvertStoreFallbackToPresentment(decimal storeAmount)
        {
            if (!isMultiCurrency || presentmentToStoreRate is not > 0m)
            {
                return storeAmount;
            }

            var converted = storeAmount / presentmentToStoreRate.Value;
            return currencyService != null
                ? currencyService.Round(converted, invoiceCurrencyCode)
                : Math.Round(converted, 2, MidpointRounding.AwayFromZero);
        }

        // Pre-load live variant prices only if any line is a $0 trial so we never duplicate a $0 trial into a $0 one-time draft.
        var zeroTrialProductIds = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.IsZeroUpfrontTrialLine() && li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();
        Dictionary<Guid, decimal> liveFallbackPricesByProductId = [];
        if (zeroTrialProductIds.Count > 0)
        {
            using var priceScope = efCoreScopeProvider.CreateScope();
            var prods = await priceScope.ExecuteWithContextAsync(async db =>
                await db.Products.AsNoTracking()
                    .Where(p => zeroTrialProductIds.Contains(p.Id))
                    .ToListAsync(ct));
            priceScope.Complete();
            foreach (var prod in prods)
            {
                liveFallbackPricesByProductId[prod.Id] = prod.GetEffectiveSalePricing().EffectivePrice;
            }
        }

        var isTaxExempt = invoice.ExtendedData != null &&
            invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var taxExemptVal) &&
            taxExemptVal.UnwrapJsonElement() is bool b && b;

        var wasTaxedByProvider = invoice.ExtendedData != null &&
            invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxProviderAlias, out var taxProvider) &&
            !string.Equals(taxProvider.UnwrapJsonElement()?.ToString(), "manual", StringComparison.OrdinalIgnoreCase);

        foreach (var order in orders)
        {
            foreach (var li in order.LineItems ?? [])
            {
                if (li.LineItemType is LineItemType.Discount or LineItemType.PaymentFee || li.Quantity <= 0)
                {
                    continue;
                }

                var isSubscription = li.IsSubscriptionLine();
                if (isSubscription)
                {
                    hadSubscriptionLines = true;
                }

                var unitPrice = Math.Max(0m, li.Amount);
                bool? pricesIncludeTax = li.GetPricesIncludeTax(invoice.PricesIncludeTax);
                if (li.IsZeroUpfrontTrialLine() && unitPrice <= 0m)
                {
                    hadZeroTrialLines = true;
                    var recurringPresentment = li.GetSubscriptionRecurringPresentmentUnitAmount();
                    if (recurringPresentment is > 0m)
                    {
                        unitPrice = recurringPresentment.Value;
                    }
                    else if (li.GetSubscriptionRecurringUnitAmount() is { } recurringStore and > 0m)
                    {
                        unitPrice = ConvertStoreFallbackToPresentment(recurringStore);
                    }
                    else if (li.ProductId.HasValue && liveFallbackPricesByProductId.TryGetValue(li.ProductId.Value, out var livePrice))
                    {
                        // A price from the catalogue means what the store's prices mean now
                        unitPrice = ConvertStoreFallbackToPresentment(livePrice);
                        pricesIncludeTax = null;
                    }
                }

                // DraftOrderLineItem has no parent-addon link; preserve add-ons as Custom lines with ProductId = null
                // so they survive draft checkout without being stripped or double-reserving parent stock.
                // The tax is worked out for the new draft order. Only a line without a tax group keeps the rate it was sold at,
                // when no tax provider worked that out.
                var isAddon = li.LineItemType == LineItemType.Addon;
                var keepsTaxRate = li.TaxGroupId is null && (isTaxExempt || !wasTaxedByProvider);
                lineItemDtos.Add(new CreateDraftOrderLineItemDto
                {
                    ProductId = isAddon ? null : li.ProductId,
                    WarehouseId = order.WarehouseId != Guid.Empty ? order.WarehouseId : null,
                    Sku = li.Sku,
                    Name = string.IsNullOrWhiteSpace(li.Name) ? (li.Sku ?? "Item") : li.Name,
                    Quantity = li.Quantity,
                    UnitPrice = unitPrice,
                    PricesIncludeTax = pricesIncludeTax,
                    Cost = Math.Max(0m, li.Cost),
                    IsTaxable = li.IsTaxable,
                    TaxGroupId = li.TaxGroupId,
                    TaxRate = keepsTaxRate ? li.TaxRate : null,
                    LineItemType = isAddon ? LineItemType.Custom : li.LineItemType
                });
            }
        }

        if (lineItemDtos.Count == 0)
        {
            result.AddErrorMessage("This order has no line items that can be duplicated.");
            return result;
        }

        var billingDto = MapAddressToDto(invoice.BillingAddress);
        // When ALL orders are Local Pickup, invoice.ShippingAddress holds the store warehouse street address — do NOT copy it as the buyer's parcel destination.
        // For mixed pickup + delivery orders, preserve the buyer's real delivery shipping address.
        var shippingDto = allLocalPickupOrders ? billingDto : MapAddressToDto(invoice.ShippingAddress);
        var shippingSameAsBilling = allLocalPickupOrders || AreAddressesEqual(invoice.BillingAddress, invoice.ShippingAddress);

        // Resolve raw pre-VAT-adjusted shipping only across non-pickup delivery orders so gross tax-exempt / cross-border orders never double-strip VAT
        // and mixed pickup + delivery orders retain delivery shipping charges.
        var totalShipping = nonPickupOrders.Count > 0
            ? InvoiceTaxShippingHelper.ResolveRawOrderShippingCosts(nonPickupOrders).Sum()
            : 0m;
        var singleDeliveryOrder = nonPickupOrders.Count == 1 ? nonPickupOrders[0] : null;
        var hadOriginalDiscounts = invoice.Discount > 0m;

        var notesParts = new List<string> { $"Duplicated from {invoice.InvoiceNumber}" };
        if (!string.IsNullOrWhiteSpace(invoice.CustomerNote))
        {
            notesParts.Add($"Customer note: {invoice.CustomerNote.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(invoice.DeliveryInstructions))
        {
            notesParts.Add($"Delivery instructions: {invoice.DeliveryInstructions.Trim()}");
        }
        if (invoice.IsGift)
        {
            notesParts.Add(string.IsNullOrWhiteSpace(invoice.GiftMessage)
                ? "Gift order"
                : $"Gift message: {invoice.GiftMessage.Trim()}");
        }

        // Do not blindly copy original coupons/discounts onto the new draft (they may be expired, single-use,
        // or shipping-only); warn the operator so they can re-apply any still-valid discount intentionally.
        var createDto = new CreateDraftOrderDto
        {
            CustomerId = customerActive ? invoice.CustomerId : null,
            CustomerEmail = invoice.BillingAddress?.Email,
            BillingAddress = billingDto,
            ShippingAddress = shippingSameAsBilling ? null : shippingDto,
            ShippingSameAsBilling = shippingSameAsBilling,
            CurrencyCode = invoice.CurrencyCode,
            TaxExempt = isTaxExempt,
            SelectedShippingOptionId = !allLocalPickupOrders && singleDeliveryOrder is { ShippingOptionId: var optId } && optId != Guid.Empty ? optId : null,
            ShippingName = allLocalPickupOrders ? null : singleDeliveryOrder?.ShippingServiceName,
            ShippingAmount = Math.Max(0m, totalShipping),
            ShippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(
                invoice.ExtendedData, storeSettings?.ShippingPricesIncludeTax ?? false),
            DiscountAmount = 0m,
            DiscountDescription = null,
            ReserveInventory = false,
            PurchaseOrder = invoice.PurchaseOrder,
            Notes = string.Join("\n", notesParts),
            LineItems = lineItemDtos
        };

        var createResult = await draftOrderService.CreateAsync(createDto, parameters.AuthorName, ct);
        if (!createResult.Success || createResult.ResultObject == null)
        {
            foreach (var msg in createResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (!result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Error))
            {
                result.AddErrorMessage("Failed to create duplicate draft order.");
            }

            return result;
        }

        await AppendTimelineNoteAsync(
            invoice.Id,
            $"Duplicated to draft order {createResult.ResultObject.DraftNumber}",
            parameters.AuthorId,
            parameters.AuthorName,
            ct);

        if (hadOriginalDiscounts)
        {
            result.AddWarningMessage(
                $"Original discounts on {invoice.InvoiceNumber} were not copied automatically. Re-apply any still-valid discounts on the new draft order.");
        }

        var personalisedNames = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.Quantity > 0 && li.GetCustomProperties().Values.Any(v => !string.IsNullOrWhiteSpace(v)))
            .Select(li => string.IsNullOrWhiteSpace(li.Name) ? (li.Sku ?? "Item") : li.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (personalisedNames.Count > 0 || orders.Any(o => CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(o.CustomPropertiesJson).Count > 0))
        {
            result.AddWarningMessage(personalisedNames.Count > 0
                ? $"Personalisation and uploaded files on {invoice.InvoiceNumber} were not copied: {string.Join(", ", personalisedNames)}. Look up the details on the original order and add them to the draft notes."
                : $"Custom details on {invoice.InvoiceNumber} were not copied. Look them up on the original order and add them to the draft notes.");
        }

        if (hadSubscriptionLines)
        {
            result.AddWarningMessage(hadZeroTrialLines
                ? $"Subscription items on {invoice.InvoiceNumber} (including $0 upfront trial items) were duplicated as one-time items at standard/recurring pricing. Review unit prices before sending."
                : $"Subscription items on {invoice.InvoiceNumber} were duplicated as one-time draft line items.");
        }

        if (allLocalPickupOrders)
        {
            result.AddWarningMessage(
                $"{invoice.InvoiceNumber} used Click & Collect local pickup. Shipping address was reset to the billing address and shipping method was cleared — select a shipping method if delivery is required.");
        }
        else if (hadAnyLocalPickupOrder)
        {
            result.AddWarningMessage(
                $"{invoice.InvoiceNumber} included Click & Collect local pickup items alongside delivery items. Only delivery shipping charges were carried over — review fulfillment and shipping before sending.");
        }

        result.Messages.AddRange(createResult.Messages);
        result.ResultObject = createResult.ResultObject;
        return result;
    }

    private static IReadOnlyList<EmailConfiguration> FilterCustomerFacingConfigs(IReadOnlyList<EmailConfiguration> configs)
    {
        if (configs.Count == 0)
        {
            return configs;
        }

        // Only resend email configurations targeting the customer/order recipient (token-based customer emails),
        // excluding static internal admin/staff/supplier alert addresses so override resends never leak staff alerts.
        return configs
            .Where(IsCustomerFacingEmailConfiguration)
            .ToList();
    }

    private static bool IsCustomerFacingEmailConfiguration(EmailConfiguration config)
    {
        var to = config.ToExpression?.Trim();
        if (string.IsNullOrWhiteSpace(to))
        {
            return false;
        }

        if (!to.Contains("{{", StringComparison.Ordinal))
        {
            return false;
        }

        // Exclude store/admin/supplier recipient expressions
        if (to.Contains("store.email", StringComparison.OrdinalIgnoreCase) ||
            to.Contains("supplier.", StringComparison.OrdinalIgnoreCase) ||
            to.Contains("warehouse.", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private async Task<(List<OutboundDelivery> Queued, int Delivered)> QueueAndDeliverAsync<TNotification>(
        IReadOnlyList<EmailConfiguration> configs,
        TNotification notification,
        Guid entityId,
        string entityType,
        string? recipientOverride,
        CancellationToken ct)
        where TNotification : MerchelloNotification
    {
        var queued = new List<OutboundDelivery>();
        var delivered = 0;

        foreach (var config in configs)
        {
            // Once one e-mail is queued, the others follow even if staff close the page
            var sendToken = queued.Count == 0 ? ct : CancellationToken.None;
            var delivery = await emailService.QueueDeliveryAsync(
                config,
                notification,
                entityId,
                entityType,
                toOverride: recipientOverride,
                suppressReviewAfs: true,
                sendToken);
            queued.Add(delivery);

            if (delivery.Status == OutboundDeliveryStatus.Pending)
            {
                try
                {
                    if (await emailService.TryDeliverInlineAsync(delivery.Id, CancellationToken.None))
                    {
                        delivered++;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Inline delivery attempt failed for resent email delivery {DeliveryId}", delivery.Id);
                }
            }
        }

        return (queued, delivered);
    }

    private async Task AppendTimelineNoteAsync(
        Guid invoiceId,
        string description,
        Guid? authorId,
        string? authorName,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, ct);
            if (invoice == null)
            {
                return false;
            }

            var now = DateTime.UtcNow;
            invoice.Notes ??= [];
            invoice.Notes.Add(new InvoiceNote
            {
                DateCreated = now,
                AuthorId = authorId,
                Author = authorName ?? "Staff",
                VisibleToCustomer = false,
                Description = description
            });
            invoice.DateUpdated = now;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
        scope.Complete();
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveInvoiceStoreScopeTargetAsync(
        Guid? invoiceStoreId,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        var needsSwitch = storeContext.IsAllStoresScope ||
                          (invoiceStoreId.HasValue && invoiceStoreId.Value != Guid.Empty && storeContext.CurrentStoreId != invoiceStoreId.Value);
        if (!needsSwitch)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var target = await scope.ExecuteWithContextAsync(async db =>
        {
            if (invoiceStoreId.HasValue && invoiceStoreId.Value != Guid.Empty)
            {
                var st = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => s.Id == invoiceStoreId.Value)
                    .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                    .FirstOrDefaultAsync(ct);
                return st != null
                    ? ((Guid StoreId, string? StoreKey, bool IsDefault)?)(st.Id, st.StoreKey, st.IsDefault)
                    : (invoiceStoreId.Value, (string?)null, false);
            }

            var defaultStore = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.IsDefault)
                .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                .FirstOrDefaultAsync(ct);
            return defaultStore != null
                ? ((Guid StoreId, string? StoreKey, bool IsDefault)?)(defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault)
                : null;
        });
        scope.Complete();

        return target;
    }

    private static List<Guid>? ValidateBatchIds(List<Guid>? ids, CrudResult<BulkOrderActionResultDto> result)
    {
        var distinct = (ids ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinct.Count == 0)
        {
            result.AddErrorMessage("At least one order must be selected.");
            return null;
        }

        if (distinct.Count > MaxBulkBatchSize)
        {
            result.AddErrorMessage($"Bulk actions are limited to {MaxBulkBatchSize} orders at a time.");
            return null;
        }

        return distinct;
    }

    private static Dictionary<Guid, int> CalculateRemainingShippableQuantities(Order order)
    {
        var committedByLine = new Dictionary<Guid, int>();
        foreach (var shipment in (order.Shipments ?? []).Where(s => s.Status != ShipmentStatus.Cancelled))
        {
            foreach (var sli in shipment.LineItems ?? [])
            {
                committedByLine[sli.Id] = committedByLine.GetValueOrDefault(sli.Id, 0) + sli.Quantity;
            }
        }

        var remaining = new Dictionary<Guid, int>();
        foreach (var li in order.LineItems ?? [])
        {
            if (li.LineItemType is not (LineItemType.Product or LineItemType.Custom))
            {
                continue;
            }

            if (li.ExtendedData != null &&
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var isDigitalVal) &&
                isDigitalVal.UnwrapJsonElement() is true)
            {
                continue;
            }

            var committed = committedByLine.GetValueOrDefault(li.Id, 0);
            var unfulfilled = li.Quantity - committed;
            if (unfulfilled > 0)
            {
                remaining[li.Id] = unfulfilled;
            }
        }

        return remaining;
    }

    private static OrderEmailDeliveryDto MapDeliveryDto(OutboundDelivery delivery)
    {
        var (label, cssClass) = delivery.Status switch
        {
            OutboundDeliveryStatus.Succeeded => ("Delivered", "positive"),
            OutboundDeliveryStatus.Failed => ("Failed", "danger"),
            OutboundDeliveryStatus.Retrying => ("Retrying", "warning"),
            OutboundDeliveryStatus.Sending => ("Sending", "info"),
            OutboundDeliveryStatus.Abandoned => ("Abandoned", "danger"),
            _ => ("Pending", "default")
        };

        return new OrderEmailDeliveryDto
        {
            Id = delivery.Id,
            Topic = delivery.Topic,
            Subject = delivery.EmailSubject ?? delivery.Topic,
            Recipients = delivery.EmailRecipients ?? string.Empty,
            Status = delivery.Status.ToString(),
            StatusLabel = label,
            StatusCssClass = cssClass,
            ErrorMessage = delivery.ErrorMessage,
            DateCreated = delivery.DateCreated,
            DateSent = delivery.DateSent,
            AttemptNumber = delivery.AttemptNumber
        };
    }

    private static AddressDto? MapAddressToDto(Address? address)
    {
        if (address == null)
        {
            return null;
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    private static bool AreAddressesEqual(Address? left, Address? right)
    {
        if (left == null && right == null) return true;
        if (left == null || right == null) return false;

        return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.Company, right.Company, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.AddressOne, right.AddressOne, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.AddressTwo, right.AddressTwo, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.TownCity, right.TownCity, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.PostalCode, right.PostalCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.CountryCode, right.CountryCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.CountyState?.RegionCode, right.CountyState?.RegionCode, StringComparison.OrdinalIgnoreCase);
    }
}
