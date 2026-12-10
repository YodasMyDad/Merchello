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
using Merchello.Core.ExchangeRates.Services.Interfaces;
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
using Merchello.Core.Settings.Extensions;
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
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null) : IDraftOrderService
{
    private readonly IInvoiceNumberGenerator _invoiceNumberGenerator = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();
    private static readonly SemaphoreSlim[] DraftLocks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly SemaphoreSlim DraftNumberLock = new(1, 1);

    private static SemaphoreSlim GetDraftLock(Guid draftId) =>
        DraftLocks[(draftId.GetHashCode() & int.MaxValue) % DraftLocks.Length];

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

        var draftNumber = await GenerateNextDraftNumberAsync(offset: 0, ct: ct);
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

        await DraftNumberLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                draft.DraftNumber = await GenerateNextDraftNumberAsync(attempt, ct);
                try
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        db.DraftOrders.Add(draft);
                        await db.SaveChangesAsync(ct);
                        return true;
                    });
                    scope.Complete();
                    break;
                }
                catch (DbUpdateException) when (attempt < 4)
                {
                    logger.LogWarning("Draft number collision for {DraftNumber}; retrying attempt {Attempt}", draft.DraftNumber, attempt + 1);
                }
            }
        }
        finally
        {
            DraftNumberLock.Release();
        }

        if (draft.ReserveInventory)
        {
            var reservedAll = await ReserveDraftInventoryAsync(draft, ct);
            if (!reservedAll)
            {
                await ClearReserveInventoryFlagAsync(draft.Id, ct);
                draft.ReserveInventory = false;
                draft.ReserveInventoryUntilUtc = null;
            }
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
        var draftLock = GetDraftLock(id);
        await draftLock.WaitAsync(ct);
        try
        {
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

            await ReleaseInventoryHoldInternalAsync(existing, ct);

            var (storeCurrency, _, defaultCountry) = await ResolveStoreDefaultsAsync(ct);
            var currencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
                ? existing.CurrencyCode
                : dto.CurrencyCode.Trim().ToUpperInvariant();
            var currencyInfo = currencyService.GetCurrency(currencyCode);

            // Compute line items, tax rates, and totals OUTSIDE the write EFCoreScope so tax/settings queries
            // and external tax providers never run nested scopes or HTTP I/O under a SQLite write lock.
            var computedWorking = new DraftOrder
            {
                Id = existing.Id,
                BillingAddress = MapAddress(dto.BillingAddress),
                ShippingAddress = dto.ShippingSameAsBilling || dto.ShippingAddress == null
                    ? MapAddress(dto.BillingAddress)
                    : MapAddress(dto.ShippingAddress),
                ShippingSameAsBilling = dto.ShippingSameAsBilling,
                CurrencyCode = currencyCode,
                CurrencySymbol = currencyInfo.Symbol,
                StoreCurrencyCode = storeCurrency,
                TaxExempt = dto.TaxExempt,
                SelectedShippingOptionId = dto.SelectedShippingOptionId,
                ShippingName = dto.ShippingName?.Trim(),
                ShippingAmount = Math.Max(0m, currencyService.Round(dto.ShippingAmount, currencyCode)),
                DiscountAmount = Math.Max(0m, currencyService.Round(dto.DiscountAmount, currencyCode)),
                DiscountDescription = dto.DiscountDescription?.Trim(),
                LineItems = []
            };
            await PopulateAndCalculateLineItemsAsync(computedWorking, dto.LineItems, defaultCountry, ct);

            DraftOrder? updated = null;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                updated = await scope.ExecuteWithContextAsync(async db =>
                {
                    var tracked = await db.DraftOrders
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Include(d => d.LineItems)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(d => d.Id == id, ct);
                    if (tracked == null)
                    {
                        return null;
                    }

                    tracked.CustomerId = dto.CustomerId;
                    tracked.CustomerEmail = string.IsNullOrWhiteSpace(dto.CustomerEmail) ? dto.BillingAddress?.Email : dto.CustomerEmail.Trim();
                    tracked.BillingAddress = computedWorking.BillingAddress;
                    tracked.ShippingAddress = computedWorking.ShippingAddress;
                    tracked.ShippingSameAsBilling = computedWorking.ShippingSameAsBilling;
                    tracked.CurrencyCode = computedWorking.CurrencyCode;
                    tracked.CurrencySymbol = computedWorking.CurrencySymbol;
                    tracked.StoreCurrencyCode = computedWorking.StoreCurrencyCode;
                    tracked.TaxExempt = computedWorking.TaxExempt;
                    tracked.SelectedShippingOptionId = computedWorking.SelectedShippingOptionId;
                    tracked.ShippingName = computedWorking.ShippingName;
                    tracked.ShippingAmount = computedWorking.ShippingAmount;
                    tracked.DiscountAmount = computedWorking.DiscountAmount;
                    tracked.DiscountDescription = computedWorking.DiscountDescription;
                    tracked.SubTotal = computedWorking.SubTotal;
                    tracked.Tax = computedWorking.Tax;
                    tracked.Total = computedWorking.Total;
                    tracked.PurchaseOrder = dto.PurchaseOrder?.Trim();
                    tracked.Notes = dto.Notes?.Trim();
                    tracked.ReserveInventory = dto.ReserveInventory;
                    tracked.ReserveInventoryUntilUtc = dto.ReserveInventory
                        ? DateTime.UtcNow.AddMinutes(Math.Clamp(dto.ReserveInventoryMinutes ?? 1440, 15, 43200))
                        : null;
                    tracked.DateUpdated = DateTime.UtcNow;

                    db.DraftOrderLineItems.RemoveRange(tracked.LineItems);
                    tracked.LineItems.Clear();

                    foreach (var li in computedWorking.LineItems)
                    {
                        tracked.LineItems.Add(li);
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
                var reservedAll = await ReserveDraftInventoryAsync(updated, ct);
                if (!reservedAll)
                {
                    await ClearReserveInventoryFlagAsync(updated.Id, ct);
                    updated.ReserveInventory = false;
                    updated.ReserveInventoryUntilUtc = null;
                }
            }

            result.ResultObject = updated;
            return result;
        }
        finally
        {
            draftLock.Release();
        }
    }

    public async Task<DraftOrder?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var draft = await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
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
                .ApplyStoreScope(storeContext, d => d.StoreId)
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

            query = query.ApplyStoreScope(storeContext, d => d.StoreId);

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
                    .ApplyStoreScope(storeContext, d => d.StoreId)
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
        var draftLock = GetDraftLock(parameters.DraftOrderId);
        await draftLock.WaitAsync(ct);
        try
        {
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

            var runtimeSettings = storeSettingsService != null
                ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
                : null;
            var prefix = runtimeSettings?.Merchello.InvoiceNumberPrefix ?? settings.Value.InvoiceNumberPrefix;
            var template = runtimeSettings?.Merchello.InvoiceNumberTemplate ?? settings.Value.InvoiceNumberTemplate;
            var storeCurrencyCode = !string.IsNullOrWhiteSpace(draft.StoreCurrencyCode)
                ? draft.StoreCurrencyCode
                : runtimeSettings?.Merchello.StoreCurrencyCode ?? settings.Value.StoreCurrencyCode;
            var pricesIncludeTax = runtimeSettings?.Merchello.PricesIncludeTax ?? false;

            // Lock presentment-to-store FX rate before mutating customer, inventory, or invoice state
            decimal? fxRate = null;
            string? fxSource = null;
            DateTime? fxTimestampUtc = null;
            var isMultiCurrency = !string.Equals(draft.CurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);
            if (isMultiCurrency)
            {
                var quote = exchangeRateCache != null
                    ? await exchangeRateCache.GetRateQuoteAsync(draft.CurrencyCode, storeCurrencyCode, ct)
                    : null;

                if (quote is not { Rate: > 0m })
                {
                    result.AddErrorMessage(
                        $"Unable to convert draft order: no exchange rate is available for {draft.CurrencyCode} to {storeCurrencyCode}.");
                    return result;
                }

                fxRate = quote.Rate;
                fxSource = quote.Source;
                fxTimestampUtc = quote.TimestampUtc;
            }

            decimal ConvertToStoreCurrency(decimal presentmentAmount) =>
                !isMultiCurrency
                    ? presentmentAmount
                    : currencyService.Round(presentmentAmount * fxRate!.Value, storeCurrencyCode);

            // Resolve default warehouse for lines that do not specify one (short read scope)
            var defaultWarehouseId = draft.LineItems.FirstOrDefault(li => li.WarehouseId.HasValue)?.WarehouseId
                ?? Guid.Empty;
            if (defaultWarehouseId == Guid.Empty)
            {
                using (var warehouseScope = efCoreScopeProvider.CreateScope())
                {
                    await warehouseScope.ExecuteWithContextAsync(async db =>
                    {
                        defaultWarehouseId = await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);
                        return true;
                    });
                    warehouseScope.Complete();
                }
            }

            // Pin any active draft inventory hold so DraftOrderExpiryJob cannot concurrently release it mid-conversion
            var originalHoldUntilUtc = draft.ReserveInventoryUntilUtc;
            var holdPinned = false;
            if (draft.ReserveInventory)
            {
                var minPinnedUntilUtc = DateTime.UtcNow.AddMinutes(15);
                var pinnedUntilUtc = originalHoldUntilUtc.HasValue && originalHoldUntilUtc.Value > minPinnedUntilUtc
                    ? originalHoldUntilUtc.Value
                    : minPinnedUntilUtc;

                using (var pinScope = efCoreScopeProvider.CreateScope())
                {
                    holdPinned = await pinScope.ExecuteWithContextAsync(async db =>
                    {
                        var rows = await db.DraftOrders
                            .ApplyStoreScope(storeContext, d => d.StoreId)
                            .Where(d => d.Id == draft.Id &&
                                        d.ReserveInventory &&
                                        d.Status != DraftOrderStatus.Completed &&
                                        d.Status != DraftOrderStatus.Cancelled &&
                                        d.Status != DraftOrderStatus.Expired)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(d => d.ReserveInventoryUntilUtc, pinnedUntilUtc), ct);
                        return rows > 0;
                    });
                    pinScope.Complete();
                }
            }

            // Reserve live stock atomically BEFORE creating/committing the invoice (outside any open EFCoreScope).
            // Lines with an explicit WarehouseId are already held by ReserveDraftInventoryAsync when holdPinned is true;
            // reserve any remaining physical lines (and all lines when no active hold exists).
            var newlyReserved = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
            var reservationFailed = false;
            foreach (var item in draft.LineItems
                         .OrderBy(li => li.SortOrder)
                         .Where(li => li.ProductId.HasValue && li.Quantity > 0))
            {
                var targetWarehouseId = item.WarehouseId ?? defaultWarehouseId;
                if (targetWarehouseId == Guid.Empty)
                {
                    continue;
                }

                if (holdPinned && item.WarehouseId.HasValue)
                {
                    continue;
                }

                CrudResult<bool> reserveRes;
                try
                {
                    reserveRes = await inventoryService.ReserveStockAsync(item.ProductId!.Value, targetWarehouseId, item.Quantity, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Exception reserving stock for product {ProductId} (qty {Quantity}) in warehouse {WarehouseId} while converting draft {DraftNumber}",
                        item.ProductId,
                        item.Quantity,
                        targetWarehouseId,
                        draft.DraftNumber);
                    result.AddErrorMessage($"Unable to reserve stock for '{item.Name}': {ex.Message}");
                    reservationFailed = true;
                    break;
                }

                if (!reserveRes.Success || !reserveRes.ResultObject)
                {
                    var errorDetail = reserveRes.Messages.FirstOrDefault()?.Message ?? "Insufficient stock.";
                    logger.LogWarning(
                        "Failed to reserve live stock for product {ProductId} (qty {Quantity}) in warehouse {WarehouseId} while converting draft {DraftNumber}: {Error}",
                        item.ProductId,
                        item.Quantity,
                        targetWarehouseId,
                        draft.DraftNumber,
                        errorDetail);
                    result.AddErrorMessage($"Unable to reserve stock for '{item.Name}': {errorDetail}");
                    reservationFailed = true;
                    break;
                }

                newlyReserved.Add((item.ProductId.Value, targetWarehouseId, item.Quantity));
            }

            if (reservationFailed)
            {
                await ReleaseCompensatingStockAsync(newlyReserved, draft.DraftNumber);
                if (holdPinned)
                {
                    await RestoreInventoryHoldExpiryAsync(draft.Id, originalHoldUntilUtc);
                }

                return result;
            }

            Invoice? createdInvoice = null;
            List<Order> createdOrders = [];
            var conversionPersisted = false;

            try
            {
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

                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        using var scope = efCoreScopeProvider.CreateScope();
                        var ok = await scope.ExecuteWithContextAsync(async db =>
                        {
                            // Atomic status guard inside transaction prevents concurrent double-conversion
                            var claimed = await db.DraftOrders
                                .ApplyStoreScope(storeContext, d => d.StoreId)
                                .Where(d => d.Id == parameters.DraftOrderId &&
                                            d.Status != DraftOrderStatus.Completed &&
                                            d.Status != DraftOrderStatus.Cancelled &&
                                            d.Status != DraftOrderStatus.Expired)
                                .ExecuteUpdateAsync(s => s
                                    .SetProperty(d => d.Status, DraftOrderStatus.Completed)
                                    .SetProperty(d => d.DateUpdated, DateTime.UtcNow), ct);

                            if (claimed == 0)
                            {
                                var already = await db.DraftOrders.AsNoTracking()
                                    .ApplyStoreScope(storeContext, d => d.StoreId)
                                    .FirstOrDefaultAsync(d => d.Id == parameters.DraftOrderId, ct);
                                if (already?.Status == DraftOrderStatus.Completed && already.ConvertedInvoiceId.HasValue)
                                {
                                    createdInvoice = await db.Invoices.AsNoTracking()
                                        .FirstOrDefaultAsync(i => i.Id == already.ConvertedInvoiceId.Value, ct);
                                    return false;
                                }

                                result.AddErrorMessage("Draft order can no longer be converted.");
                                return false;
                            }

                            var trackedDraft = await db.DraftOrders
                                .ApplyStoreScope(storeContext, d => d.StoreId)
                                .Include(d => d.LineItems.OrderBy(li => li.SortOrder))
                                .AsSplitQuery()
                                .FirstOrDefaultAsync(d => d.Id == parameters.DraftOrderId, ct);

                            if (trackedDraft == null)
                            {
                                result.AddErrorMessage("Draft order not found.");
                                return false;
                            }

                            var trackedItems = trackedDraft.LineItems.OrderBy(li => li.SortOrder).ToList();
                            var effectiveDefaultWarehouseId = defaultWarehouseId != Guid.Empty
                                ? defaultWarehouseId
                                : trackedItems.FirstOrDefault(li => li.WarehouseId.HasValue)?.WarehouseId
                                  ?? await db.Warehouses.AsNoTracking().Select(w => w.Id).FirstOrDefaultAsync(ct);

                            // Group line items by resolved warehouse so each Order.WarehouseId matches
                            // the exact warehouse where its physical lines were reserved
                            var warehouseGroups = trackedItems
                                .GroupBy(li => li.WarehouseId ?? effectiveDefaultWarehouseId)
                                .ToList();

                            var fallbackShippingOptionId = await db.ShippingOptions.AsNoTracking()
                                .Select(o => o.Id)
                                .FirstOrDefaultAsync(ct);

                            var invoiceNumber = await _invoiceNumberGenerator.GenerateNextAsync(db, new InvoiceNumberGenerationContext
                            {
                                Prefix = prefix,
                                Template = template,
                                StoreKey = storeContext?.CurrentStoreKey ?? Constants.MultiStore.DefaultStoreKey,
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

                            invoice.StoreCurrencyCode = storeCurrencyCode;
                            invoice.PricesIncludeTax = pricesIncludeTax;
                            invoice.Discount = trackedDraft.DiscountAmount;
                            invoice.AdjustedSubTotal = Math.Max(0m, currencyService.Round(trackedDraft.SubTotal - trackedDraft.DiscountAmount, trackedDraft.CurrencyCode));
                            invoice.PricingExchangeRate = fxRate;
                            invoice.PricingExchangeRateSource = fxSource;
                            invoice.PricingExchangeRateTimestampUtc = fxTimestampUtc;
                            invoice.SubTotalInStoreCurrency = ConvertToStoreCurrency(trackedDraft.SubTotal);
                            invoice.DiscountInStoreCurrency = ConvertToStoreCurrency(trackedDraft.DiscountAmount);
                            invoice.TaxInStoreCurrency = ConvertToStoreCurrency(trackedDraft.Tax);
                            invoice.TotalInStoreCurrency = ConvertToStoreCurrency(trackedDraft.Total);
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

                            invoice.StoreId = trackedDraft.StoreId ?? storeContext?.GetStampStoreId();

                            var orders = new List<Order>(warehouseGroups.Count);
                            for (var groupIndex = 0; groupIndex < warehouseGroups.Count; groupIndex++)
                            {
                                var group = warehouseGroups[groupIndex];
                                var groupWarehouseId = group.Key;
                                var isPrimaryOrder = groupIndex == 0;

                                Guid orderShippingOptionId;
                                if (isPrimaryOrder && trackedDraft.SelectedShippingOptionId.HasValue)
                                {
                                    orderShippingOptionId = trackedDraft.SelectedShippingOptionId.Value;
                                }
                                else
                                {
                                    var warehouseShippingOptionId = groupWarehouseId != Guid.Empty
                                        ? await db.ShippingOptions.AsNoTracking()
                                            .Where(o => o.WarehouseId == groupWarehouseId)
                                            .Select(o => o.Id)
                                            .FirstOrDefaultAsync(ct)
                                        : Guid.Empty;

                                    orderShippingOptionId = warehouseShippingOptionId != Guid.Empty
                                        ? warehouseShippingOptionId
                                        : trackedDraft.SelectedShippingOptionId ?? fallbackShippingOptionId;
                                }

                                var orderShippingCost = isPrimaryOrder ? trackedDraft.ShippingAmount : 0m;
                                var orderShippingCostInStore = isPrimaryOrder
                                    ? ConvertToStoreCurrency(trackedDraft.ShippingAmount)
                                    : 0m;

                                var order = orderFactory.Create(
                                    invoice,
                                    groupWarehouseId,
                                    orderShippingOptionId,
                                    orderShippingCost,
                                    orderShippingCostInStore,
                                    OrderStatus.Pending);
                                order.StoreId = invoice.StoreId;

                                foreach (var item in group)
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
                                    li.TaxGroupId = item.TaxGroupId;
                                    li.AmountInStoreCurrency = ConvertToStoreCurrency(item.UnitPrice);
                                    if (item.TaxGroupId.HasValue)
                                    {
                                        li.ExtendedData[Constants.ExtendedDataKeys.TaxGroupId] = item.TaxGroupId.Value.ToString();
                                    }

                                    order.LineItems!.Add(li);
                                }

                                if (isPrimaryOrder && trackedDraft.DiscountAmount > 0m)
                                {
                                    var discountLine = lineItemFactory.CreateDiscountLineItem(
                                        string.IsNullOrWhiteSpace(trackedDraft.DiscountDescription) ? "Draft Order Discount" : trackedDraft.DiscountDescription,
                                        $"DRAFT-DISC-{trackedDraft.DraftNumber}",
                                        -trackedDraft.DiscountAmount,
                                        dependantLineItemSku: null,
                                        orderId: order.Id);
                                    discountLine.AmountInStoreCurrency = ConvertToStoreCurrency(-trackedDraft.DiscountAmount);
                                    order.LineItems!.Add(discountLine);
                                }

                                orders.Add(order);
                            }

                            invoice.Orders = orders;
                            db.Invoices.Add(invoice);

                            trackedDraft.Status = DraftOrderStatus.Completed;
                            trackedDraft.ConvertedInvoiceId = invoice.Id;
                            trackedDraft.PaymentLinkToken = null;
                            trackedDraft.PaymentLinkUrl = null;
                            trackedDraft.ReserveInventory = false;
                            trackedDraft.ReserveInventoryUntilUtc = null;
                            trackedDraft.DateUpdated = DateTime.UtcNow;

                            await db.SaveChangesAsync(ct);
                            createdInvoice = invoice;
                            createdOrders = orders;
                            return true;
                        });

                        if (ok)
                        {
                            scope.Complete();
                            conversionPersisted = true;
                        }

                        break;
                    }
                    catch (DbUpdateException) when (attempt < 4)
                    {
                        logger.LogWarning("Invoice number collision converting draft {DraftId}; retrying attempt {Attempt}", parameters.DraftOrderId, attempt + 1);
                    }
                }
            }
            catch
            {
                if (!conversionPersisted)
                {
                    await ReleaseCompensatingStockAsync(newlyReserved, draft.DraftNumber);
                    if (holdPinned)
                    {
                        await RestoreInventoryHoldExpiryAsync(draft.Id, originalHoldUntilUtc);
                    }
                }

                throw;
            }

            if (!conversionPersisted)
            {
                await ReleaseCompensatingStockAsync(newlyReserved, draft.DraftNumber);
                if (holdPinned)
                {
                    await RestoreInventoryHoldExpiryAsync(draft.Id, originalHoldUntilUtc);
                }

                if (createdInvoice != null)
                {
                    result.ResultObject = createdInvoice;
                }

                return result;
            }

            if (parameters.MarkAsPaid && paymentService != null)
            {
                await paymentService.RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = createdInvoice!.Id,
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

            await notificationPublisher.PublishAsync(new InvoiceSavedNotification(createdInvoice!), ct);
            foreach (var createdOrder in createdOrders)
            {
                await notificationPublisher.PublishAsync(new OrderCreatedNotification(createdOrder), ct);
            }
            await notificationPublisher.PublishAsync(new DraftOrderConvertedNotification(draft, createdInvoice!.Id, createdInvoice.InvoiceNumber), ct);

            result.ResultObject = createdInvoice;
            return result;
        }
        finally
        {
            draftLock.Release();
        }
    }

    public async Task<CrudResult<DraftOrder>> CancelAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<DraftOrder>();
        var draftLock = GetDraftLock(id);
        await draftLock.WaitAsync(ct);
        try
        {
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

            await ReleaseInventoryHoldInternalAsync(existing, ct);

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWithContextAsync(async db =>
                {
                    var tracked = await db.DraftOrders
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .FirstOrDefaultAsync(d => d.Id == id, ct);
                    if (tracked == null)
                    {
                        return false;
                    }

                    tracked.Status = DraftOrderStatus.Cancelled;
                    tracked.PaymentLinkToken = null;
                    tracked.PaymentLinkUrl = null;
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
        finally
        {
            draftLock.Release();
        }
    }

    public async Task<bool> ReleaseInventoryHoldAsync(Guid draftOrderId, CancellationToken ct = default)
    {
        var draftLock = GetDraftLock(draftOrderId);
        await draftLock.WaitAsync(ct);
        try
        {
            var draft = await GetByIdAsync(draftOrderId, ct);
            if (draft == null)
            {
                return false;
            }

            return await ReleaseInventoryHoldInternalAsync(draft, ct);
        }
        finally
        {
            draftLock.Release();
        }
    }

    public async Task<bool> CompleteFromCheckoutAsync(Guid draftOrderId, Guid invoiceId, CancellationToken ct = default)
    {
        var draftLock = GetDraftLock(draftOrderId);
        await draftLock.WaitAsync(ct);
        try
        {
            var draft = await GetByIdAsync(draftOrderId, ct);
            if (draft == null)
            {
                return false;
            }

            await ReleaseInventoryHoldInternalAsync(draft, ct);

            bool transitioned;
            Invoice? invoice = null;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                transitioned = await scope.ExecuteWithContextAsync(async db =>
                {
                    var rows = await db.DraftOrders
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Where(d => d.Id == draftOrderId && d.Status != DraftOrderStatus.Completed)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(d => d.Status, DraftOrderStatus.Completed)
                            .SetProperty(d => d.ConvertedInvoiceId, invoiceId)
                            .SetProperty(d => d.PaymentLinkToken, (string?)null)
                            .SetProperty(d => d.PaymentLinkUrl, (string?)null)
                            .SetProperty(d => d.ReserveInventory, false)
                            .SetProperty(d => d.ReserveInventoryUntilUtc, (DateTime?)null)
                            .SetProperty(d => d.DateUpdated, DateTime.UtcNow), ct);
                    if (rows > 0)
                    {
                        invoice = await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
                    }

                    return rows > 0;
                });
                scope.Complete();
            }

            if (transitioned && invoice != null)
            {
                draft.Status = DraftOrderStatus.Completed;
                draft.ConvertedInvoiceId = invoiceId;
                await notificationPublisher.PublishAsync(
                    new DraftOrderConvertedNotification(draft, invoice.Id, invoice.InvoiceNumber), ct);
            }

            return transitioned;
        }
        finally
        {
            draftLock.Release();
        }
    }

    public async Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var draftLock = GetDraftLock(id);
        await draftLock.WaitAsync(ct);
        try
        {
            var existing = await GetByIdAsync(id, ct);
            if (existing == null)
            {
                result.AddErrorMessage("Draft order not found.");
                return result;
            }

            if (existing.Status == DraftOrderStatus.Completed)
            {
                result.AddErrorMessage("Completed draft orders cannot be deleted.");
                return result;
            }

            await ReleaseInventoryHoldInternalAsync(existing, ct);

            using var scope = efCoreScopeProvider.CreateScope();
            var deleted = await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.DraftOrders
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Include(d => d.LineItems)
                    .FirstOrDefaultAsync(d => d.Id == id, ct);
                if (tracked == null)
                {
                    return false;
                }

                db.DraftOrders.Remove(tracked);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
            result.ResultObject = deleted;
            return result;
        }
        finally
        {
            draftLock.Release();
        }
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
                var baseQuery = db.DraftOrders.AsQueryable().ApplyStoreScope(storeContext, d => d.StoreId);

                var expiredLinks = await baseQuery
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
                    d.PaymentLinkToken = null;
                    d.PaymentLinkUrl = null;
                    d.DateUpdated = now;
                }

                var expiredHolds = await baseQuery
                    .Include(d => d.LineItems)
                    .AsSplitQuery()
                    .Where(d =>
                        d.ReserveInventory &&
                        d.ReserveInventoryUntilUtc.HasValue &&
                        d.ReserveInventoryUntilUtc.Value <= now)
                    .ToListAsync(ct);

                var claimedHolds = new List<DraftOrder>();
                foreach (var d in expiredHolds)
                {
                    var rows = await db.DraftOrders
                        .Where(x => x.Id == d.Id && x.ReserveInventory)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.ReserveInventory, false)
                            .SetProperty(x => x.ReserveInventoryUntilUtc, (DateTime?)null)
                            .SetProperty(x => x.DateUpdated, now), ct);
                    if (rows > 0)
                    {
                        d.ReserveInventory = false;
                        d.ReserveInventoryUntilUtc = null;
                        claimedHolds.Add(d);
                    }
                }

                if (expiredLinks.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                return (expiredLinks, claimedHolds);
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

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var pricesIncludeTax = runtime?.Merchello.PricesIncludeTax ?? false;
        var shippingPricesIncludeTax = runtime?.Merchello.ShippingPricesIncludeTax ?? false;
        var roundingMode = runtime?.Merchello.OrderRoundingMode ?? Core.Settings.Models.OrderRoundingMode.Default;
        var enableCrossBorderDynamicVat = runtime?.Merchello.EnableCrossBorderDynamicVat ?? false;
        var homeCountry = !string.IsNullOrWhiteSpace(runtime?.Merchello.HomeTaxCountryCode)
            ? runtime!.Merchello.HomeTaxCountryCode!
            : defaultCountry;

        var calcItems = new List<LineItem>();
        for (var i = 0; i < incomingItems.Count; i++)
        {
            var dtoItem = incomingItems[i];
            decimal taxRate = 0m;
            if (dtoItem.IsTaxable)
            {
                if (!draft.TaxExempt)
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
                else if (pricesIncludeTax && !dtoItem.TaxGroupId.HasValue && dtoItem.TaxRate.HasValue)
                {
                    // Preserve embedded home VAT rate on custom gross-priced taxable items so
                    // TaxCalculationService (and draft checkout) can strip embedded home VAT while charging 0 tax.
                    taxRate = dtoItem.TaxRate.Value;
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
                entity.IsTaxable,
                entity.TaxRate);
            calcItem.Id = entity.Id;
            calcItem.LineItemType = entity.LineItemType;
            calcItem.TaxGroupId = entity.TaxGroupId;
            calcItems.Add(calcItem);
        }

        if (draft.DiscountAmount > 0m)
        {
            calcItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Draft Discount",
                "DRAFT-DISC",
                -draft.DiscountAmount));
        }

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if ((pricesIncludeTax || shippingPricesIncludeTax) && (draft.TaxExempt || enableCrossBorderDynamicVat))
        {
            homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
            foreach (var gid in calcItems.Where(c => c.TaxGroupId.HasValue).Select(c => c.TaxGroupId!.Value).Distinct())
            {
                homeTaxRatesByGroup[gid] = await taxService.GetApplicableRateAsync(gid, homeCountry, null, ct);
            }

            if (shippingPricesIncludeTax)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, ct);
                if (homeShipConfig is { Mode: Core.Tax.Providers.Models.ShippingTaxMode.FixedRate, Rate: > 0m })
                {
                    homeTaxRate = homeShipConfig.Rate;
                }
                else if (homeShipConfig is { Mode: Core.Tax.Providers.Models.ShippingTaxMode.NotTaxed })
                {
                    homeTaxRate = 0m;
                }
            }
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
            ShippingTaxRate = shippingTaxRate,
            RoundingMode = roundingMode,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            IsTaxExempt = draft.TaxExempt,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxRate = homeTaxRate,
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });

        draft.SubTotal = totals.SubTotal;
        draft.Tax = draft.TaxExempt ? 0m : totals.Tax;
        draft.Total = totals.Total;
    }

    private async Task<bool> ReserveDraftInventoryAsync(DraftOrder draft, CancellationToken ct)
    {
        var reserved = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
        foreach (var item in draft.LineItems.Where(li => li.ProductId.HasValue && li.WarehouseId.HasValue && li.Quantity > 0))
        {
            try
            {
                var res = await inventoryService.ReserveStockAsync(item.ProductId!.Value, item.WarehouseId!.Value, item.Quantity, ct);
                if (!res.Success)
                {
                    logger.LogWarning("Unable to reserve temporary draft stock for product {ProductId} on draft {DraftNumber}: {Error}",
                        item.ProductId, draft.DraftNumber, res.Messages.FirstOrDefault()?.Message);
                    foreach (var r in reserved)
                    {
                        await inventoryService.ReleaseReservationAsync(r.ProductId, r.WarehouseId, r.Quantity, ct);
                    }

                    return false;
                }

                reserved.Add((item.ProductId.Value, item.WarehouseId.Value, item.Quantity));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to reserve temporary draft stock for product {ProductId} on draft {DraftNumber}", item.ProductId, draft.DraftNumber);
                foreach (var r in reserved)
                {
                    await inventoryService.ReleaseReservationAsync(r.ProductId, r.WarehouseId, r.Quantity, ct);
                }

                return false;
            }
        }

        return true;
    }

    private async Task<bool> ReleaseInventoryHoldInternalAsync(DraftOrder draft, CancellationToken ct)
    {
        int claimed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            claimed = await scope.ExecuteWithContextAsync(async db =>
                await db.DraftOrders
                    .Where(d => d.Id == draft.Id && d.ReserveInventory)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.ReserveInventory, false)
                        .SetProperty(d => d.ReserveInventoryUntilUtc, (DateTime?)null)
                        .SetProperty(d => d.DateUpdated, DateTime.UtcNow), ct));
            scope.Complete();
        }

        if (claimed == 0)
        {
            return false;
        }

        await ReleaseDraftInventoryAsync(draft, ct);
        return true;
    }

    private async Task ClearReserveInventoryFlagAsync(Guid draftId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .Where(d => d.Id == draftId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.ReserveInventory, false)
                    .SetProperty(d => d.ReserveInventoryUntilUtc, (DateTime?)null), ct));
        scope.Complete();
    }

    private async Task RestoreInventoryHoldExpiryAsync(Guid draftId, DateTime? originalHoldUntilUtc)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWithContextAsync(async db =>
            {
                await db.DraftOrders
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.Id == draftId && d.ReserveInventory)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.ReserveInventoryUntilUtc, originalHoldUntilUtc), CancellationToken.None);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to restore inventory hold expiry on draft {DraftId} after failed conversion", draftId);
        }
    }

    private async Task ReleaseCompensatingStockAsync(
        IReadOnlyCollection<(Guid ProductId, Guid WarehouseId, int Quantity)> reservedItems,
        string draftNumber)
    {
        foreach (var (productId, warehouseId, quantity) in reservedItems)
        {
            try
            {
                var releaseRes = await inventoryService.ReleaseReservationAsync(productId, warehouseId, quantity, CancellationToken.None);
                if (!releaseRes.Success || !releaseRes.ResultObject)
                {
                    logger.LogWarning(
                        "Compensating stock release failed for product {ProductId} (qty {Quantity}) in warehouse {WarehouseId} on draft {DraftNumber}: {Error}",
                        productId,
                        quantity,
                        warehouseId,
                        draftNumber,
                        releaseRes.Messages.FirstOrDefault()?.Message);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error during compensating stock release for product {ProductId} (qty {Quantity}) in warehouse {WarehouseId} on draft {DraftNumber}",
                    productId,
                    quantity,
                    warehouseId,
                    draftNumber);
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

    private async Task<string> GenerateNextDraftNumberAsync(int offset = 0, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            var q = db.DraftOrders.AsNoTracking().AsQueryable().ApplyStoreScope(storeContext, d => d.StoreId);

            return await q.CountAsync(ct);
        });
        scope.Complete();
        return draftOrderFactory.GenerateDraftNumber(count + 1 + offset);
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
            source.Company,
            source.Phone,
            source.Email);
}
