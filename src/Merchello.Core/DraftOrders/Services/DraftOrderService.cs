using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DraftOrders.Services;

public class DraftOrderService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    DraftOrderFactory draftOrderFactory,
    InvoiceFactory invoiceFactory,
    OrderFactory orderFactory,
    LineItemFactory lineItemFactory,
    AddressFactory addressFactory,
    ILineItemService lineItemService,
    ITaxService taxService,
    ITaxProviderManager taxProviderManager,
    ICustomerService customerService,
    IInventoryService inventoryService,
    ICurrencyService currencyService,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<MerchelloSettings> settings,
    ILogger<DraftOrderService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IInvoiceNumberGenerator? invoiceNumberGenerator = null,
    IPaymentService? paymentService = null,
    IPdfService? pdfService = null,
    IStoreContext? storeContext = null) : IDraftOrderService
{
    private readonly IInvoiceNumberGenerator _invoiceNumberGenerator = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();

    public async Task<CrudResult<DraftOrder>> CreateAsync(
        CreateDraftOrderDto dto,
        string? createdBy = null,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DraftOrder>();
        var (storeCurrency, storeSymbol, defaultCountry) = await ResolveStoreDefaultsAsync(ct);
        var currencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
            ? storeCurrency
            : dto.CurrencyCode.Trim().ToUpperInvariant();
        var currencyInfo = currencyService.GetCurrency(currencyCode);

        var billing = MapAddress(dto.BillingAddress);
        var shipping = dto.ShippingSameAsBilling || dto.ShippingAddress == null
            ? MapAddress(dto.BillingAddress)
            : MapAddress(dto.ShippingAddress);

        var draftNumber = await GenerateNextDraftNumberAsync(ct);
        var draft = draftOrderFactory.Create(
            draftNumber,
            currencyCode,
            currencyInfo.Symbol,
            storeCurrency,
            dto.CustomerId,
            dto.CustomerEmail ?? billing.Email,
            billing,
            shipping,
            dto.ShippingSameAsBilling,
            dto.TaxExempt,
            createdBy);

        draft.StoreId = storeContext?.GetStampStoreId();
        draft.SelectedShippingOptionId = dto.SelectedShippingOptionId;
        draft.ShippingName = dto.ShippingName?.Trim();
        draft.ShippingAmount = Math.Max(0m, currencyService.Round(dto.ShippingAmount, currencyCode));
        draft.DiscountAmount = Math.Max(0m, currencyService.Round(dto.DiscountAmount, currencyCode));
        draft.DiscountDescription = dto.DiscountDescription?.Trim();
        draft.PurchaseOrder = dto.PurchaseOrder?.Trim();
        draft.Notes = dto.Notes?.Trim();
        draft.ReserveInventory = dto.ReserveInventory;
        draft.ReserveInventoryUntilUtc = dto.ReserveInventory
            ? DateTime.UtcNow.AddMinutes(Math.Clamp(dto.ReserveInventoryMinutes ?? 1440, 15, 43200))
            : null;

        await PopulateAndCalculateLineItemsAsync(draft, dto.LineItems, defaultCountry, ct);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.DraftOrders.Add(draft);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        if (draft.ReserveInventory)
        {
            await ReserveDraftInventoryAsync(draft, ct);
        }

        await notificationPublisher.PublishAsync(new DraftOrderCreatedNotification(draft), ct);
        result.ResultObject = draft;
        return result;
    }

    public async Task<CrudResult<DraftOrder>> UpdateAsync(
        Guid id,
        CreateDraftOrderDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DraftOrder>();
        var existing = await GetByIdAsync(id, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Draft order not found.");
            return result;
        }

        if (existing.Status is DraftOrderStatus.Completed or DraftOrderStatus.Cancelled)
        {
            result.AddErrorMessage($"Cannot edit a draft order in {existing.Status} status.");
            return result;
        }

        if (existing.ReserveInventory)
        {
            await ReleaseDraftInventoryAsync(existing, ct);
        }

        var (storeCurrency, _, defaultCountry) = await ResolveStoreDefaultsAsync(ct);
        var currencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
            ? existing.CurrencyCode
            : dto.CurrencyCode.Trim().ToUpperInvariant();
        var currencyInfo = currencyService.GetCurrency(currencyCode);

        DraftOrder? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DraftOrders
                    .Include(d => d.LineItems)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(d => d.Id == id, ct);
                if (tracked == null)
                {
                    return null;
                }

                tracked.CustomerId = dto.CustomerId;
                tracked.CustomerEmail = string.IsNullOrWhiteSpace(dto.CustomerEmail) ? dto.BillingAddress?.Email : dto.CustomerEmail.Trim();
                tracked.BillingAddress = MapAddress(dto.BillingAddress);
                tracked.ShippingAddress = dto.ShippingSameAsBilling || dto.ShippingAddress == null
                    ? MapAddress(dto.BillingAddress)
                    : MapAddress(dto.ShippingAddress);
                tracked.ShippingSameAsBilling = dto.ShippingSameAsBilling;
                tracked.CurrencyCode = currencyCode;
                tracked.CurrencySymbol = currencyInfo.Symbol;
                tracked.StoreCurrencyCode = storeCurrency;
                tracked.TaxExempt = dto.TaxExempt;
                tracked.SelectedShippingOptionId = dto.SelectedShippingOptionId;
                tracked.ShippingName = dto.ShippingName?.Trim();
                tracked.ShippingAmount = Math.Max(0m, currencyService.Round(dto.ShippingAmount, currencyCode));
                tracked.DiscountAmount = Math.Max(0m, currencyService.Round(dto.DiscountAmount, currencyCode));
                tracked.DiscountDescription = dto.DiscountDescription?.Trim();
                tracked.PurchaseOrder = dto.PurchaseOrder?.Trim();
                tracked.Notes = dto.Notes?.Trim();
                tracked.ReserveInventory = dto.ReserveInventory;
                tracked.ReserveInventoryUntilUtc = dto.ReserveInventory
                    ? DateTime.UtcNow.AddMinutes(Math.Clamp(dto.ReserveInventoryMinutes ?? 1440, 15, 43200))
                    : null;
                tracked.DateUpdated = DateTime.UtcNow;

                db.DraftOrderLineItems.RemoveRange(tracked.LineItems);
                tracked.LineItems.Clear();

                await PopulateAndCalculateLineItemsAsync(tracked, dto.LineItems, defaultCountry, ct);
                foreach (var li in tracked.LineItems)
                {
                    db.DraftOrderLineItems.Add(li);
                }

                await db.SaveChangesAsync(ct);
                return tracked;
            });
            scope.Complete();
        }

        if (updated == null)
        {
            result.AddErrorMessage("Draft order not found.");
            return result;
        }

        if (updated.ReserveInventory)
        {
            await ReserveDraftInventoryAsync(updated, ct);
        }

        result.ResultObject = updated;
        return result;
    }

    public async Task<DraftOrder?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var draft = await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .AsNoTracking()
                .Include(d => d.LineItems.OrderBy(li => li.SortOrder))
                .AsSplitQuery()
                .FirstOrDefaultAsync(d => d.Id == id, ct));
        scope.Complete();
        return draft;
    }

    public async Task<DraftOrder?> GetByTokenAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var trimmed = token.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var draft = await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .AsNoTracking()
                .Include(d => d.LineItems.OrderBy(li => li.SortOrder))
                .AsSplitQuery()
                .FirstOrDefaultAsync(d => d.PaymentLinkToken == trimmed, ct));
        scope.Complete();
        return draft;
    }

    public async Task<PaginatedList<DraftOrder>> QueryAsync(DraftOrderQueryParameters parameters, CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var paged = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.DraftOrders
                .AsNoTracking()
                .Include(d => d.LineItems)
                .AsSplitQuery()
                .AsQueryable();

            if (storeContext != null)
            {
                var sf = storeContext.GetScopeFilter();
                if (!sf.IsAllStores)
                {
                    query = sf.IsDefaultStore
                        ? query.Where(d => d.StoreId == null || d.StoreId == sf.StoreId)
                        : query.Where(d => d.StoreId == sf.StoreId);
                }
            }

            if (parameters.Status.HasValue)
            {
                query = query.Where(d => d.Status == parameters.Status.Value);
            }

            if (parameters.CustomerId.HasValue)
            {
                query = query.Where(d => d.CustomerId == parameters.CustomerId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(d =>
                    d.DraftNumber.ToLower().Contains(term) ||
                    (d.CustomerEmail != null && d.CustomerEmail.ToLower().Contains(term)) ||
                    (d.PurchaseOrder != null && d.PurchaseOrder.ToLower().Contains(term)) ||
                    (d.BillingAddress.Name != null && d.BillingAddress.Name.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync(ct);
            var items = await query
                .OrderByDescending(d => d.DateCreated)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new PaginatedList<DraftOrder>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return paged;
    }

    public async Task<CrudResult<DraftPaymentLinkResultDto>> GeneratePaymentLinkAsync(
        GenerateDraftPaymentLinkParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DraftPaymentLinkResultDto>();
        var expiryMinutes = Math.Clamp(parameters.ExpiryMinutes <= 0 ? 1440 : parameters.ExpiryMinutes, 5, 43200);
        var expiresAtUtc = DateTime.UtcNow.AddMinutes(expiryMinutes);
        var token = draftOrderFactory.GeneratePaymentLinkToken();

        var relativePath = $"/checkout/draft/{token}";
        var fullUrl = string.IsNullOrWhiteSpace(parameters.BaseOriginUrl)
            ? relativePath
            : $"{parameters.BaseOriginUrl.TrimEnd('/')}{relativePath}";

        DraftOrder? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DraftOrders
                    .Include(d => d.LineItems)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(d => d.Id == parameters.DraftOrderId, ct);

                if (tracked == null)
                {
                    result.AddErrorMessage("Draft order not found.");
                    return false;
                }

                if (tracked.Status is DraftOrderStatus.Completed or DraftOrderStatus.Cancelled)
                {
                    result.AddErrorMessage($"Cannot generate a payment link for a draft order in {tracked.Status} status.");
                    return false;
                }

                if (tracked.LineItems.Count == 0)
                {
                    result.AddErrorMessage("Add at least one line item before generating a payment link.");
                    return false;
                }

                tracked.PaymentLinkToken = token;
                tracked.PaymentLinkUrl = fullUrl;
                tracked.PaymentLinkExpiresAtUtc = expiresAtUtc;
                tracked.PaymentLinkLandingUrl = string.IsNullOrWhiteSpace(parameters.CustomLandingUrl)
                    ? null
                    : parameters.CustomLandingUrl.Trim();
                tracked.Status = DraftOrderStatus.LinkSent;
                tracked.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                updated = tracked;
                return true;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        if (updated == null)
        {
            return result;
        }

        await notificationPublisher.PublishAsync(
            new DraftOrderLinkSentNotification(updated, fullUrl, expiresAtUtc),
            ct);

        result.ResultObject = new DraftPaymentLinkResultDto
        {
            DraftOrderId = updated.Id,
            DraftNumber = updated.DraftNumber,
            Token = token,
            PaymentLinkUrl = fullUrl,
            CustomLandingUrl = updated.PaymentLinkLandingUrl,
            ExpiresAtUtc = expiresAtUtc
        };
        return result;
    }

    public async Task<CrudResult<Invoice>> ConvertToInvoiceAsync(
        ConvertDraftOrderParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<Invoice>();
        var draft = await GetByIdAsync(parameters.DraftOrderId, ct);
        if (draft == null)
        {
            result.AddErrorMessage("Draft order not found.");
            return result;
        }

        if (draft.Status == DraftOrderStatus.Completed && draft.ConvertedInvoiceId.HasValue)
        {
            using var existingScope = efCoreScopeProvider.CreateScope();
            var existingInv = await existingScope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == draft.ConvertedInvoiceId.Value, ct));
            existingScope.Complete();
            if (existingInv != null)
            {
                result.ResultObject = existingInv;
                return result;
            }
        }

        if (draft.Status is DraftOrderStatus.Cancelled or DraftOrderStatus.Expired)
        {
            result.AddErrorMessage($"Cannot convert a draft order in {draft.Status} status.");
            return result;
        }

        if (draft.LineItems.Count == 0)
        {
            result.AddErrorMessage("Draft order must contain at least one line item.");
            return result;
        }

        // Resolve or create customer
        var customerId = draft.CustomerId;
        var email = draft.CustomerEmail ?? draft.BillingAddress.Email;
        if (!customerId.HasValue)
        {
            var resolvedEmail = string.IsNullOrWhiteSpace(email)
                ? $"draft-{draft.Id:N}@merchello.local"
                : email.Trim();
            var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
            {
                Email = resolvedEmail,
                BillingAddress = draft.BillingAddress
            }, ct);
            customerId = customer.Id;
        }

        // Release temporary draft inventory hold before creating the live order
        if (draft.ReserveInventory)
        {
            await ReleaseDraftInventoryAsync(draft, ct);
        }

        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var prefix = runtimeSettings?.Merchello.InvoiceNumberPrefix ?? settings.Value.InvoiceNumberPrefix;
        var template = runtimeSettings?.Merchello.InvoiceNumberTemplate ?? settings.Value.InvoiceNumberTemplate;

        Invoice? createdInvoice = null;
        Order? createdOrder = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWithContextAsync(async db =>
            {
                var trackedDraft = await db.DraftOrders
                    .Include(d => d.LineItems.OrderBy(li => li.SortOrder))
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(d => d.Id == parameters.DraftOrderId, ct);

                if (trackedDraft == null)
                {
                    result.AddErrorMessage("Draft order not found.");
                    return false;
                }

                // Resolve warehouse & shipping option for order FK integrity
                var warehouseId = trackedDraft.LineItems.FirstOrDefault(li => li.WarehouseId.HasValue)?.WarehouseId
                    ?? await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                var shippingOptionId = trackedDraft.SelectedShippingOptionId
                    ?? await db.ShippingOptions.AsNoTracking()
                        .Where(o => warehouseId == Guid.Empty || o.WarehouseId == warehouseId)
                        .Select(o => o.Id)
                        .FirstOrDefaultAsync(ct);

                var invoiceNumber = await _invoiceNumberGenerator.GenerateNextAsync(db, new InvoiceNumberGenerationContext
                {
                    Prefix = prefix,
                    Template = template,
                    UtcNow = DateTime.UtcNow
                }, ct);

                var billingCopy = CloneAddress(trackedDraft.BillingAddress);
                var shippingCopy = trackedDraft.ShippingSameAsBilling
                    ? CloneAddress(trackedDraft.BillingAddress)
                    : CloneAddress(trackedDraft.ShippingAddress);

                var invoice = invoiceFactory.CreateManual(
                    invoiceNumber,
                    customerId!.Value,
                    billingCopy,
                    shippingCopy,
                    trackedDraft.CurrencyCode,
                    trackedDraft.SubTotal,
                    trackedDraft.Tax,
                    trackedDraft.Total,
                    authorName: parameters.PerformedBy ?? trackedDraft.CreatedBy ?? "Draft Order");

                invoice.Discount = trackedDraft.DiscountAmount;
                invoice.AdjustedSubTotal = Math.Max(0m, currencyService.Round(trackedDraft.SubTotal - trackedDraft.DiscountAmount, trackedDraft.CurrencyCode));
                invoice.SubTotalInStoreCurrency = trackedDraft.SubTotal;
                invoice.DiscountInStoreCurrency = trackedDraft.DiscountAmount;
                invoice.TaxInStoreCurrency = trackedDraft.Tax;
                invoice.TotalInStoreCurrency = trackedDraft.Total;
                invoice.PurchaseOrder = trackedDraft.PurchaseOrder;
                invoice.Source = new InvoiceSource
                {
                    Type = Constants.InvoiceSources.Draft,
                    DisplayName = $"Draft Order {trackedDraft.DraftNumber}",
                    SourceId = trackedDraft.Id.ToString(),
                    SourceName = trackedDraft.DraftNumber,
                    RecordedAtUtc = DateTime.UtcNow
                };
                invoice.ExtendedData[Constants.ExtendedDataKeys.DraftOrderId] = trackedDraft.Id.ToString();
                invoice.ExtendedData[Constants.ExtendedDataKeys.DraftOrderNumber] = trackedDraft.DraftNumber;
                if (trackedDraft.TaxExempt)
                {
                    invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
                }

                var order = orderFactory.Create(
                    invoice,
                    warehouseId,
                    shippingOptionId,
                    trackedDraft.ShippingAmount,
                    trackedDraft.ShippingAmount,
                    OrderStatus.Pending);

                foreach (var item in trackedDraft.LineItems)
                {
                    var li = LineItemFactory.CreateCustomLineItem(
                        order.Id,
                        item.Name,
                        item.Sku ?? $"DRAFT-{item.SortOrder + 1}",
                        item.UnitPrice,
                        item.Cost,
                        item.Quantity,
                        item.IsTaxable && !trackedDraft.TaxExempt,
                        trackedDraft.TaxExempt ? 0m : item.TaxRate);
                    li.ProductId = item.ProductId;
                    li.LineItemType = item.LineItemType;
                    if (item.TaxGroupId.HasValue)
                    {
                        li.ExtendedData[Constants.ExtendedDataKeys.TaxGroupId] = item.TaxGroupId.Value.ToString();
                    }

                    order.LineItems!.Add(li);
                }

                if (trackedDraft.DiscountAmount > 0m)
                {
                    var discountLine = lineItemFactory.CreateDiscountLineItem(
                        string.IsNullOrWhiteSpace(trackedDraft.DiscountDescription) ? "Draft Order Discount" : trackedDraft.DiscountDescription,
                        $"DRAFT-DISC-{trackedDraft.DraftNumber}",
                        -trackedDraft.DiscountAmount,
                        dependantLineItemSku: null,
                        orderId: order.Id);
                    order.LineItems!.Add(discountLine);
                }

                invoice.StoreId = trackedDraft.StoreId ?? storeContext?.GetStampStoreId();
                order.StoreId = invoice.StoreId;
                invoice.Orders = [order];
                db.Invoices.Add(invoice);

                trackedDraft.Status = DraftOrderStatus.Completed;
                trackedDraft.ConvertedInvoiceId = invoice.Id;
                trackedDraft.ReserveInventory = false;
                trackedDraft.ReserveInventoryUntilUtc = null;
                trackedDraft.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsync(ct);
                createdInvoice = invoice;
                createdOrder = order;
                return true;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        if (createdInvoice == null || createdOrder == null)
        {
            return result;
        }

        // Reserve inventory for live order items when warehouse & product are present
        foreach (var item in draft.LineItems.Where(li => li.ProductId.HasValue && li.WarehouseId.HasValue))
        {
            await inventoryService.ReserveStockAsync(item.ProductId!.Value, item.WarehouseId!.Value, item.Quantity, ct);
        }

        if (parameters.MarkAsPaid && paymentService != null)
        {
            await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = createdInvoice.Id,
                ProviderAlias = string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias)
                    ? Constants.PaymentProviders.Aliases.Manual
                    : parameters.PaymentProviderAlias.Trim(),
                MethodAlias = Constants.PaymentProviders.Aliases.Manual,
                MethodDisplayName = "Draft Order Payment",
                TransactionId = $"draft-{draft.Id:N}",
                IdempotencyKey = $"draft-pay-{draft.Id:N}",
                Amount = createdInvoice.Total,
                CurrencyCode = createdInvoice.CurrencyCode,
                CaptureStatus = PaymentCaptureStatus.Captured
            }, ct);
        }

        await notificationPublisher.PublishAsync(new InvoiceSavedNotification(createdInvoice), ct);
        await notificationPublisher.PublishAsync(new OrderCreatedNotification(createdOrder), ct);
        await notificationPublisher.PublishAsync(new DraftOrderConvertedNotification(draft, createdInvoice.Id, createdInvoice.InvoiceNumber), ct);

        result.ResultObject = createdInvoice;
        return result;
    }

    public async Task<CrudResult<DraftOrder>> CancelAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<DraftOrder>();
        var existing = await GetByIdAsync(id, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Draft order not found.");
            return result;
        }

        if (existing.Status == DraftOrderStatus.Completed)
        {
            result.AddErrorMessage("Completed draft orders cannot be cancelled.");
            return result;
        }

        if (existing.ReserveInventory)
        {
            await ReleaseDraftInventoryAsync(existing, ct);
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DraftOrders.FirstOrDefaultAsync(d => d.Id == id, ct);
                if (tracked == null)
                {
                    return false;
                }

                tracked.Status = DraftOrderStatus.Cancelled;
                tracked.ReserveInventory = false;
                tracked.ReserveInventoryUntilUtc = null;
                tracked.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                result.ResultObject = tracked;
                return true;
            });
            scope.Complete();
        }

        return result;
    }

    public async Task<int> ProcessExpirationsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        List<DraftOrder> expiredDrafts;
        List<DraftOrder> holdReleaseDrafts;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (expiredDrafts, holdReleaseDrafts) = await scope.ExecuteWithContextAsync(async db =>
            {
                var expiredLinks = await db.DraftOrders
                    .Include(d => d.LineItems)
                    .AsSplitQuery()
                    .Where(d =>
                        d.Status == DraftOrderStatus.LinkSent &&
                        d.PaymentLinkExpiresAtUtc.HasValue &&
                        d.PaymentLinkExpiresAtUtc.Value <= now)
                    .ToListAsync(ct);

                foreach (var d in expiredLinks)
                {
                    d.Status = DraftOrderStatus.Expired;
                    d.DateUpdated = now;
                }

                var expiredHolds = await db.DraftOrders
                    .Include(d => d.LineItems)
                    .AsSplitQuery()
                    .Where(d =>
                        d.ReserveInventory &&
                        d.ReserveInventoryUntilUtc.HasValue &&
                        d.ReserveInventoryUntilUtc.Value <= now)
                    .ToListAsync(ct);

                foreach (var d in expiredHolds)
                {
                    d.ReserveInventory = false;
                    d.ReserveInventoryUntilUtc = null;
                    d.DateUpdated = now;
                }

                if (expiredLinks.Count > 0 || expiredHolds.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                return (expiredLinks, expiredHolds);
            });
            scope.Complete();
        }

        foreach (var d in holdReleaseDrafts)
        {
            await ReleaseDraftInventoryAsync(d, ct);
        }

        foreach (var d in expiredDrafts)
        {
            await notificationPublisher.PublishAsync(new DraftOrderExpiredNotification(d), ct);
        }

        return expiredDrafts.Select(d => d.Id)
            .Union(holdReleaseDrafts.Select(d => d.Id))
            .Count();
    }

    public async Task<RenderedDocumentResult?> RenderQuotePdfAsync(Guid id, CancellationToken ct = default)
    {
        if (pdfService == null)
        {
            return null;
        }

        var draft = await GetByIdAsync(id, ct);
        if (draft == null)
        {
            return null;
        }

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var storeName = !string.IsNullOrWhiteSpace(runtime?.Merchello.Store.Name)
            ? runtime!.Merchello.Store.Name
            : settings.Value.Store.Name;
        var storeAddress = runtime?.Merchello.Store.Address ?? settings.Value.Store.Address;

        using var document = pdfService.CreateDocument($"Quote {draft.DraftNumber}");
        var (page, gfx) = pdfService.AddPage(document);
        var y = pdfService.DrawHeader(gfx, page, $"QUOTE / PROFORMA — {draft.DraftNumber}", string.IsNullOrWhiteSpace(storeName) ? "Merchello Store" : storeName, storeAddress);

        y += 10;
        pdfService.DrawText(gfx, $"Quote Number: {draft.DraftNumber}", pdfService.Margins.Left, y, pdfService.Fonts.BodyBold);
        pdfService.DrawText(gfx, $"Date: {draft.DateCreated:yyyy-MM-dd}", 340, y, pdfService.Fonts.Body);
        y += 16;

        if (!string.IsNullOrWhiteSpace(draft.BillingAddress.Name) || !string.IsNullOrWhiteSpace(draft.CustomerEmail))
        {
            pdfService.DrawText(gfx, $"Customer: {draft.BillingAddress.Name ?? draft.CustomerEmail}", pdfService.Margins.Left, y, pdfService.Fonts.Body);
            if (draft.PaymentLinkExpiresAtUtc.HasValue)
            {
                pdfService.DrawText(gfx, $"Valid Until: {draft.PaymentLinkExpiresAtUtc.Value:yyyy-MM-dd HH:mm} UTC", 340, y, pdfService.Fonts.Body);
            }

            y += 16;
        }

        y += 10;
        var columns = new List<PdfTableColumn>
        {
            new("Item", 220, PdfTextAlignment.Left),
            new("SKU", 90, PdfTextAlignment.Left),
            new("Qty", 50, PdfTextAlignment.Right),
            new("Unit Price", 75, PdfTextAlignment.Right),
            new("Total", 80, PdfTextAlignment.Right)
        };

        var rows = draft.LineItems.Select(li =>
        {
            var lineTotal = currencyService.Round(li.UnitPrice * li.Quantity, draft.CurrencyCode);
            return new[]
            {
                li.Name,
                li.Sku ?? "-",
                li.Quantity.ToString(),
                currencyService.FormatWithSymbol(li.UnitPrice, draft.CurrencySymbol),
                currencyService.FormatWithSymbol(lineTotal, draft.CurrencySymbol)
            };
        }).ToList();

        y = pdfService.DrawTable(gfx, y, columns, rows, pdfService.Margins.Left);
        y += 16;

        void DrawSummaryRow(string label, decimal amount, bool bold = false)
        {
            var font = bold ? pdfService.Fonts.BodyBold : pdfService.Fonts.Body;
            pdfService.DrawText(gfx, label, 360, y, font);
            pdfService.DrawText(gfx, currencyService.FormatWithSymbol(amount, draft.CurrencySymbol), 460, y, font);
            y += 16;
        }

        DrawSummaryRow("Subtotal:", draft.SubTotal);
        if (draft.DiscountAmount > 0m) DrawSummaryRow("Discount:", -draft.DiscountAmount);
        if (draft.ShippingAmount > 0m) DrawSummaryRow("Shipping:", draft.ShippingAmount);
        DrawSummaryRow("Tax:", draft.Tax);
        DrawSummaryRow("Total:", draft.Total, bold: true);

        if (!string.IsNullOrWhiteSpace(draft.PaymentLinkUrl))
        {
            y += 12;
            pdfService.DrawText(gfx, $"Pay online: {draft.PaymentLinkUrl}", pdfService.Margins.Left, y, pdfService.Fonts.Small);
        }

        pdfService.DrawFooter(gfx, page, 1, 1, DateTime.UtcNow);

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = $"Quote-{draft.DraftNumber}.pdf"
        };
    }

    private async Task PopulateAndCalculateLineItemsAsync(
        DraftOrder draft,
        List<CreateDraftOrderLineItemDto> incomingItems,
        string defaultCountry,
        CancellationToken ct)
    {
        var countryCode = !string.IsNullOrWhiteSpace(draft.ShippingAddress.CountryCode)
            ? draft.ShippingAddress.CountryCode!
            : !string.IsNullOrWhiteSpace(draft.BillingAddress.CountryCode)
                ? draft.BillingAddress.CountryCode!
                : defaultCountry;
        var regionCode = draft.ShippingAddress.CountyState?.RegionCode ?? draft.BillingAddress.CountyState?.RegionCode;

        var calcItems = new List<LineItem>();
        for (var i = 0; i < incomingItems.Count; i++)
        {
            var dtoItem = incomingItems[i];
            decimal taxRate = 0m;
            if (!draft.TaxExempt && dtoItem.IsTaxable)
            {
                if (dtoItem.TaxRate.HasValue)
                {
                    taxRate = dtoItem.TaxRate.Value;
                }
                else if (dtoItem.TaxGroupId.HasValue)
                {
                    taxRate = await taxService.GetApplicableRateAsync(dtoItem.TaxGroupId.Value, countryCode, regionCode, ct);
                }
            }

            var entity = draftOrderFactory.CreateLineItem(
                draft.Id,
                dtoItem.Name,
                dtoItem.Quantity,
                currencyService.Round(dtoItem.UnitPrice, draft.CurrencyCode),
                currencyService.Round(dtoItem.Cost, draft.CurrencyCode),
                dtoItem.IsTaxable,
                dtoItem.TaxGroupId,
                taxRate,
                dtoItem.ProductId,
                dtoItem.WarehouseId,
                dtoItem.Sku,
                dtoItem.LineItemType,
                i);
            draft.LineItems.Add(entity);

            var calcItem = LineItemFactory.CreateCustomLineItem(
                Guid.Empty,
                entity.Name,
                entity.Sku ?? $"DRAFT-{i + 1}",
                entity.UnitPrice,
                entity.Cost,
                entity.Quantity,
                entity.IsTaxable && !draft.TaxExempt,
                draft.TaxExempt ? 0m : entity.TaxRate);
            calcItem.Id = entity.Id;
            calcItem.LineItemType = entity.LineItemType;
            calcItems.Add(calcItem);
        }

        if (draft.DiscountAmount > 0m)
        {
            calcItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Draft Discount",
                "DRAFT-DISC",
                -draft.DiscountAmount));
        }

        var shippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, ct);
        var isShippingTaxable = !draft.TaxExempt && shippingTaxConfig.Mode != Core.Tax.Providers.Models.ShippingTaxMode.NotTaxed;
        decimal? shippingTaxRate = shippingTaxConfig.Mode == Core.Tax.Providers.Models.ShippingTaxMode.FixedRate
            ? shippingTaxConfig.Rate
            : null;

        var totals = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = calcItems,
            ShippingAmount = draft.ShippingAmount,
            CurrencyCode = draft.CurrencyCode,
            IsShippingTaxable = isShippingTaxable,
            ShippingTaxRate = shippingTaxRate
        });

        draft.SubTotal = totals.SubTotal;
        draft.Tax = draft.TaxExempt ? 0m : totals.Tax;
        draft.Total = currencyService.Round(
            Math.Max(0m, totals.SubTotal - draft.DiscountAmount) + draft.ShippingAmount + draft.Tax,
            draft.CurrencyCode);
    }

    private async Task ReserveDraftInventoryAsync(DraftOrder draft, CancellationToken ct)
    {
        foreach (var item in draft.LineItems.Where(li => li.ProductId.HasValue && li.WarehouseId.HasValue && li.Quantity > 0))
        {
            try
            {
                await inventoryService.ReserveStockAsync(item.ProductId!.Value, item.WarehouseId!.Value, item.Quantity, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to reserve temporary draft stock for product {ProductId} on draft {DraftNumber}", item.ProductId, draft.DraftNumber);
            }
        }
    }

    private async Task ReleaseDraftInventoryAsync(DraftOrder draft, CancellationToken ct)
    {
        foreach (var item in draft.LineItems.Where(li => li.ProductId.HasValue && li.WarehouseId.HasValue && li.Quantity > 0))
        {
            try
            {
                await inventoryService.ReleaseReservationAsync(item.ProductId!.Value, item.WarehouseId!.Value, item.Quantity, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to release temporary draft stock for product {ProductId} on draft {DraftNumber}", item.ProductId, draft.DraftNumber);
            }
        }
    }

    private async Task<string> GenerateNextDraftNumberAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db => await db.DraftOrders.CountAsync(ct));
        scope.Complete();
        return draftOrderFactory.GenerateDraftNumber(count + 1);
    }

    private async Task<(string CurrencyCode, string CurrencySymbol, string DefaultCountry)> ResolveStoreDefaultsAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            return (
                string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode) ? settings.Value.StoreCurrencyCode : runtime.Merchello.StoreCurrencyCode,
                string.IsNullOrWhiteSpace(runtime.Merchello.CurrencySymbol) ? settings.Value.CurrencySymbol : runtime.Merchello.CurrencySymbol,
                string.IsNullOrWhiteSpace(runtime.Merchello.DefaultShippingCountry) ? Constants.FallbackCountryCode : runtime.Merchello.DefaultShippingCountry);
        }

        return (settings.Value.StoreCurrencyCode, settings.Value.CurrencySymbol, Constants.FallbackCountryCode);
    }

    private Address MapAddress(AddressDto? dto)
    {
        if (dto == null)
        {
            return new Address();
        }

        return addressFactory.CreateAddress(
            dto.Name,
            dto.AddressOne,
            dto.AddressTwo,
            dto.TownCity,
            dto.PostalCode,
            dto.CountryCode,
            dto.CountyState ?? dto.RegionCode,
            dto.RegionCode,
            dto.Company,
            dto.Phone,
            dto.Email);
    }

    private Address CloneAddress(Address source) =>
        addressFactory.CreateAddress(
            source.Name ?? string.Empty,
            source.AddressOne ?? string.Empty,
            source.AddressTwo,
            source.TownCity ?? string.Empty,
            source.PostalCode ?? string.Empty,
            source.CountryCode ?? string.Empty,
            source.CountyState?.Name,
            source.CountyState?.RegionCode,
            source.Phone,
            source.Email);
}
