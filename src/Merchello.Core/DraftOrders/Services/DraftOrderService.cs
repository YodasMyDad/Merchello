using System.Globalization;
using System.Linq.Expressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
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
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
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
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMediaContentResolver? mediaContentResolver = null) : IDraftOrderService
{
    private readonly IInvoiceNumberGenerator _invoiceNumberGenerator = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();
    private static readonly SemaphoreSlim DraftNumberLock = new(1, 1);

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

        var targetStoreId = storeContext?.GetStampStoreId();
        var draftNumber = await GenerateNextDraftNumberAsync(targetStoreId, offset: 0, ct: ct);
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

        draft.StoreId = targetStoreId;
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

        var digitalProductIds = await PopulateAndCalculateLineItemsAsync(draft, dto.LineItems, defaultCountry, ct);

        var reservedDraftStock = false;
        if (draft.ReserveInventory)
        {
            var (reservedAll, reserveError) = await ReserveDraftInventoryAsync(draft, digitalProductIds, ct);
            if (!reservedAll)
            {
                result.AddErrorMessage(reserveError ?? "Unable to hold inventory for this draft order.");
                return result;
            }

            reservedDraftStock = true;
        }

        var persisted = false;
        await DraftNumberLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                draft.DraftNumber = await GenerateNextDraftNumberAsync(draft.StoreId, attempt, ct);
                try
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        db.DraftOrders.Add(draft);
                        await db.SaveChangesAsync(ct);
                        return true;
                    });
                    scope.Complete();
                    persisted = true;
                    break;
                }
                catch (DbUpdateException) when (attempt < 4)
                {
                    logger.LogWarning("Draft number collision for {DraftNumber}; retrying attempt {Attempt}", draft.DraftNumber, attempt + 1);
                }
            }
        }
        catch
        {
            if (reservedDraftStock)
            {
                await ReleaseDraftInventoryAsync(draft, CancellationToken.None);
            }

            throw;
        }
        finally
        {
            DraftNumberLock.Release();
        }

        if (!persisted)
        {
            if (reservedDraftStock)
            {
                await ReleaseDraftInventoryAsync(draft, CancellationToken.None);
            }

            result.AddErrorMessage("Unable to generate a unique draft order number.");
            return result;
        }

        await notificationPublisher.PublishAsync(new DraftOrderCreatedNotification(draft), CancellationToken.None);
        result.ResultObject = draft;
        return result;
    }

    public Task<CrudResult<DraftOrder>> UpdateAsync(
        Guid id,
        CreateDraftOrderDto dto,
        CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(id, async () =>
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

            // Tell staff before anything is worked out. The write asks again, because the buyer can order in between.
            if (await GetCheckoutProblemAsync(existing, ct) is { } earlyProblem)
            {
                result.AddErrorMessage(earlyProblem);
                return result;
            }

            var (storeCurrency, _, defaultCountry) = await ResolveStoreDefaultsAsync(ct);
            var currencyCode = string.IsNullOrWhiteSpace(dto.CurrencyCode)
                ? existing.CurrencyCode
                : dto.CurrencyCode.Trim().ToUpperInvariant();
            var currencyInfo = currencyService.GetCurrency(currencyCode);

            // Compute line items, tax rates, and totals OUTSIDE the write EFCoreScope so tax/settings queries
            // and external tax providers never run nested scopes or HTTP I/O under a SQLite write lock.
            var billingAddress = MapAddress(dto.BillingAddress);
            var shippingAddress = dto.ShippingSameAsBilling || dto.ShippingAddress == null
                ? MapAddress(dto.BillingAddress)
                : MapAddress(dto.ShippingAddress);
            var computedWorking = draftOrderFactory.Create(
                draftNumber: existing.DraftNumber,
                currencyCode: currencyCode,
                currencySymbol: currencyInfo.Symbol,
                storeCurrencyCode: storeCurrency,
                customerId: existing.CustomerId,
                customerEmail: existing.CustomerEmail,
                billingAddress: billingAddress,
                shippingAddress: shippingAddress,
                shippingSameAsBilling: dto.ShippingSameAsBilling,
                taxExempt: dto.TaxExempt,
                createdBy: existing.CreatedBy);
            computedWorking.Id = existing.Id;
            computedWorking.StoreId = existing.StoreId;
            computedWorking.SelectedShippingOptionId = dto.SelectedShippingOptionId;
            computedWorking.ShippingName = dto.ShippingName?.Trim();
            computedWorking.ShippingAmount = Math.Max(0m, currencyService.Round(dto.ShippingAmount, currencyCode));
            computedWorking.DiscountAmount = Math.Max(0m, currencyService.Round(dto.DiscountAmount, currencyCode));
            computedWorking.DiscountDescription = dto.DiscountDescription?.Trim();
            computedWorking.LineItems = [];
            var digitalProductIds = await PopulateAndCalculateLineItemsAsync(computedWorking, dto.LineItems, defaultCountry, ct);

            var hadExistingHold = await ReleaseInventoryHoldInternalAsync(existing, ct);
            var reservedNewHold = false;
            if (dto.ReserveInventory)
            {
                var (reservedAll, reserveError) = await ReserveDraftInventoryAsync(computedWorking, digitalProductIds, ct);
                if (!reservedAll)
                {
                    if (hadExistingHold)
                    {
                        await RestoreInventoryHoldAsync(existing);
                    }

                    result.AddErrorMessage(reserveError ?? "Unable to hold inventory for the updated draft order.");
                    return result;
                }

                reservedNewHold = true;
            }

            DraftOrder? updated = null;
            string? problem = null;
            List<StockHold> staleReservations = [];
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    updated = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var (tracked, checkoutInvoice, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                            db,
                            db.DraftOrders.ApplyStoreScope(storeContext, d => d.StoreId).Include(d => d.LineItems).AsSplitQuery(),
                            existing,
                            GetConvertedInvoicePaymentState,
                            cancelsInvoice: true,
                            ct);
                        if (tracked == null)
                        {
                            return null;
                        }

                        var isStillOpen = tracked.Status is not (DraftOrderStatus.Completed or DraftOrderStatus.Cancelled);
                        problem = checkoutProblem ?? (isStillOpen ? null : $"Cannot edit a draft order in {tracked.Status} status.");
                        if (problem != null)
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

                        if (checkoutInvoice != null)
                        {
                            staleReservations = await CancelCheckoutInvoiceAsync(db, checkoutInvoice, "Draft order quote updated", ct);
                            tracked.ConvertedInvoiceId = null;
                        }

                        await db.SaveChangesAsync(ct);
                        return tracked;
                    });
                    scope.Complete();
                }
            }
            catch
            {
                if (reservedNewHold)
                {
                    await ReleaseDraftInventoryAsync(computedWorking, CancellationToken.None);
                }

                throw;
            }

            await ReleaseReservationsAsync(existing, staleReservations);
            if (updated == null)
            {
                if (reservedNewHold)
                {
                    await ReleaseDraftInventoryAsync(computedWorking, CancellationToken.None);
                }

                if (hadExistingHold)
                {
                    await RestoreInventoryHoldAsync(existing);
                }

                result.AddErrorMessage(problem ?? "Draft order not found.");
                return result;
            }

            result.ResultObject = updated;
            return result;
        }, ct);

    private async Task RestoreInventoryHoldAsync(DraftOrder draft)
    {
        var (reserved, _) = await ReserveDraftInventoryAsync(draft, [], CancellationToken.None);
        if (reserved && !await TryRestoreReserveInventoryFlagAsync(draft))
        {
            await ReleaseDraftInventoryAsync(draft, CancellationToken.None);
        }
    }

    /// <summary>
    /// Why the draft order cannot be changed because its buyer ordered it or is paying for it, or null.
    /// </summary>
    private async Task<string?> GetCheckoutProblemAsync(DraftOrder draft, CancellationToken ct)
    {
        if (draft.ConvertedInvoiceId is not { } invoiceId)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .Include(i => i.Payments)
                .Include(i => i.Orders)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, ct));
        scope.Complete();
        return DraftOrderCheckoutGuard.GetProblem(invoice, GetConvertedInvoicePaymentState(invoice), cancelsInvoice: true, DateTime.UtcNow);
    }

    /// <summary>
    /// Cancels the unpaid order that the buyer's checkout made, so that it cannot be paid any more.
    /// </summary>
    /// <returns>The stock it held, to give back once the write is saved.</returns>
    private static async Task<List<StockHold>> CancelCheckoutInvoiceAsync(
        MerchelloDbContext db, Invoice invoice, string reason, CancellationToken ct)
    {
        invoice.IsCancelled = true;
        invoice.CancellationReason = reason;
        invoice.DateCancelled = DateTime.UtcNow;
        invoice.DateUpdated = DateTime.UtcNow;
        List<StockHold> reservations = [];
        foreach (var order in (invoice.Orders ?? []).Where(x => x.WarehouseId != Guid.Empty && x.Status != OrderStatus.Cancelled))
        {
            // Checkout reserves nothing for an order without a product to deliver, also when the API put a product in a custom line
            var unreservedLineIds = order.ShippingProviderKey is "custom" or "digital" or "giftcard"
                ? (order.LineItems ?? []).Where(x => x.LineItemType != LineItemType.Product).Select(x => x.Id).ToHashSet()
                : [];
            var items = await InvoiceService.CollectOrderStockReleasesAsync(db, order, ct);
            reservations.AddRange(items
                .Where(x => !unreservedLineIds.Contains(x.LineItemId))
                .Select(x => new StockHold(x.ProductId, x.WarehouseId, x.Quantity)));
        }

        return reservations;
    }

    private async Task ReleaseReservationsAsync(DraftOrder draft, List<StockHold> reservations)
    {
        foreach (var (productId, warehouseId, quantity) in reservations)
        {
            try
            {
                await inventoryService.ReleaseReservationAsync(productId, warehouseId, quantity, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to release the reservation of cancelled invoice {InvoiceId} of draft order {DraftNumber} for product {ProductId}",
                    draft.ConvertedInvoiceId,
                    draft.DraftNumber,
                    productId);
            }
        }
    }

    public Task<DraftOrder?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        ReadAsync(d => d.Id == id, ct);

    public async Task<DraftOrder?> GetByTokenAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var trimmed = token.Trim();
        return await ReadAsync(d => d.PaymentLinkToken == trimmed, ct);
    }

    /// <summary>
    /// Reads a draft order with its lines. On SQL Server that can lose a deadlock to staff who save or delete the lines at
    /// the same moment, and the buyer must not get an error for it.
    /// </summary>
    private async Task<DraftOrder?> ReadAsync(Expression<Func<DraftOrder, bool>> isWanted, CancellationToken ct)
    {
        DraftOrder? draft = null;
        await TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                draft = await scope.ExecuteWithContextAsync(async db =>
                    await db.DraftOrders
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Include(d => d.LineItems.OrderBy(li => li.SortOrder))
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(isWanted, ct));
                scope.Complete();
            },
            logger,
            "Reading a draft order",
            ct,
            retriesSqliteLocks: false);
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
                if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(d =>
                        d.DraftNumber.ToLower().Contains(term) ||
                        (d.CustomerEmail != null && d.CustomerEmail.ToLower().Contains(term)) ||
                        (d.PurchaseOrder != null && d.PurchaseOrder.ToLower().Contains(term)) ||
                        (d.BillingAddress.Name != null && d.BillingAddress.Name.ToLower().Contains(term)));
                }
                else
                {
                    query = query.Where(d =>
                        d.DraftNumber.ToLower().Contains(term) ||
                        (d.PurchaseOrder != null && d.PurchaseOrder.ToLower().Contains(term)));
                }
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

    public Task<CrudResult<DraftPaymentLinkResultDto>> GeneratePaymentLinkAsync(
        GenerateDraftPaymentLinkParameters parameters,
        CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(parameters.DraftOrderId, () => GeneratePaymentLinkLockedAsync(parameters, ct), ct);

    private async Task<CrudResult<DraftPaymentLinkResultDto>> GeneratePaymentLinkLockedAsync(
        GenerateDraftPaymentLinkParameters parameters,
        CancellationToken ct)
    {
        var result = new CrudResult<DraftPaymentLinkResultDto>();
        var expiryMinutes = Math.Clamp(parameters.ExpiryMinutes <= 0 ? 1440 : parameters.ExpiryMinutes, 5, 43200);
        var expiresAtUtc = DateTime.UtcNow.AddMinutes(expiryMinutes);
        var token = draftOrderFactory.GeneratePaymentLinkToken();
        var relativePath = $"/checkout/draft/{token}";

        // Read the draft first, to resolve the WebsiteUrl of its store (with a path prefix like /uk) outside any open
        // EFCoreScope.
        var existing = await GetByIdAsync(parameters.DraftOrderId, ct);
        if (existing == null)
        {
            result.AddErrorMessage("Draft order not found.");
            return result;
        }

        var draftStoreId = existing.StoreId;
        var storeWebsiteUrl = await ResolveDraftStoreWebsiteUrlAsync(draftStoreId, ct);
        var hasStorePathPrefix = !string.IsNullOrEmpty(StoreUrlHelper.ExtractPathPrefix(storeWebsiteUrl));
        var isSecondaryStoreDraft = draftStoreId.HasValue && storeContext is { IsDefaultStore: false };
        var effectiveBaseUrl = !string.IsNullOrWhiteSpace(storeWebsiteUrl) &&
                               (string.IsNullOrWhiteSpace(parameters.BaseOriginUrl) || hasStorePathPrefix || isSecondaryStoreDraft)
            ? storeWebsiteUrl
            : parameters.BaseOriginUrl;
        var fullUrl = StoreUrlHelper.BuildStorefrontUrl(effectiveBaseUrl, relativePath);

        DraftOrder? updated = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var (tracked, _, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                    db,
                    db.DraftOrders.ApplyStoreScope(storeContext, d => d.StoreId).Include(d => d.LineItems).AsSplitQuery(),
                    existing,
                    GetConvertedInvoicePaymentState,
                    cancelsInvoice: false,
                    ct);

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

                if (checkoutProblem != null)
                {
                    result.AddErrorMessage(checkoutProblem);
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

    private async Task<string?> ResolveDraftStoreWebsiteUrlAsync(Guid? draftStoreId, CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            if (storeContext != null)
            {
                if (draftStoreId.HasValue && draftStoreId.Value != Guid.Empty)
                {
                    using var scope = storeContext.BeginScope(draftStoreId.Value, isDefaultStore: false);
                    var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                    if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
                    {
                        return runtime.Merchello.Store.WebsiteUrl;
                    }
                }
                else if (storeContext.IsAllStoresScope || !storeContext.IsDefaultStore)
                {
                    using var scope = storeContext.BeginScope(Guid.Empty, isDefaultStore: true);
                    var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                    if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
                    {
                        return runtime.Merchello.Store.WebsiteUrl;
                    }
                }
                else
                {
                    var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                    if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
                    {
                        return runtime.Merchello.Store.WebsiteUrl;
                    }
                }
            }
            else
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
                {
                    return runtime.Merchello.Store.WebsiteUrl;
                }
            }
        }

        return settings.Value.Store?.WebsiteUrl;
    }

    public Task<CrudResult<Invoice>> ConvertToInvoiceAsync(
        ConvertDraftOrderParameters parameters,
        CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(parameters.DraftOrderId, async () =>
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
                Invoice? existingInv;
                using (var existingScope = efCoreScopeProvider.CreateScope())
                {
                    existingInv = await existingScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .FirstOrDefaultAsync(i => i.Id == draft.ConvertedInvoiceId.Value, ct));
                    existingScope.Complete();
                }

                if (existingInv != null)
                {
                    // A retried "mark as paid" conversion whose payment failed after the conversion committed:
                    // record it now (idempotent per draft) unless the invoice already has payment activity.
                    if (parameters.MarkAsPaid &&
                        paymentService != null &&
                        CalculateInvoicePaymentStatus(paymentService, existingInv).Status == InvoicePaymentStatus.Unpaid)
                    {
                        await RecordMarkAsPaidPaymentAsync(draft, existingInv, parameters.PaymentProviderAlias, result);
                    }

                    result.ResultObject = existingInv;
                    return result;
                }
            }

            if (draft.ConvertedInvoiceId.HasValue)
            {
                Invoice? activeCheckoutInv;
                using (var priorCheckScope = efCoreScopeProvider.CreateScope())
                {
                    activeCheckoutInv = await priorCheckScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .FirstOrDefaultAsync(i => i.Id == draft.ConvertedInvoiceId.Value && !i.IsDeleted && !i.IsCancelled, ct));
                    priorCheckScope.Complete();
                }

                if (GetConvertedInvoicePaymentState(activeCheckoutInv) != DraftOrderCheckoutPaymentState.None)
                {
                    result.AddErrorMessage("This draft order already has an active or paid checkout invoice.");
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

            // Enter the draft's owning store scope synchronously so runtime settings, FX, warehouse allow-lists,
            // and sequential invoice numbering all execute against the draft's store (even in All Stores mode).
            (Guid StoreId, string? StoreKey, bool IsDefault)? draftStoreTarget = null;
            if (storeContext != null)
            {
                if (draft.StoreId.HasValue && draft.StoreId.Value != Guid.Empty)
                {
                    if (storeContext.IsAllStoresScope || storeContext.CurrentStoreId != draft.StoreId.Value)
                    {
                        using (var storeLookupScope = efCoreScopeProvider.CreateScope())
                        {
                            draftStoreTarget = await storeLookupScope.ExecuteWithContextAsync(async db =>
                            {
                                var st = await db.MerchelloStores
                                    .AsNoTracking()
                                    .Where(s => s.Id == draft.StoreId.Value)
                                    .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                                    .FirstOrDefaultAsync(ct);
                                return st != null
                                    ? (st.Id, st.StoreKey, st.IsDefault)
                                    : (draft.StoreId.Value, (string?)null, false);
                            });
                            storeLookupScope.Complete();
                        }
                    }
                }
                else if (storeContext.IsAllStoresScope)
                {
                    using (var storeLookupScope = efCoreScopeProvider.CreateScope())
                    {
                        draftStoreTarget = await storeLookupScope.ExecuteWithContextAsync(async db =>
                        {
                            var defaultSt = await db.MerchelloStores
                                .AsNoTracking()
                                .Where(s => s.IsDefault)
                                .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                                .FirstOrDefaultAsync(ct);
                            return defaultSt != null
                                ? (defaultSt.Id, defaultSt.StoreKey, defaultSt.IsDefault)
                                : (Guid.Empty, Constants.MultiStore.DefaultStoreKey, true);
                        });
                        storeLookupScope.Complete();
                    }
                }
            }

            using var draftStoreScope = draftStoreTarget.HasValue
                ? storeContext?.BeginResolvedStoreScope(draftStoreTarget)
                : null;

            var effectiveStoreId = draft.StoreId
                ?? (storeContext?.CurrentStoreId is { } activeStoreId && activeStoreId != Guid.Empty ? activeStoreId : null);
            var effectiveStoreKey = draftStoreTarget?.StoreKey
                ?? storeContext?.CurrentStoreKey
                ?? Constants.MultiStore.DefaultStoreKey;

            var runtimeSettings = storeSettingsService != null
                ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
                : null;
            var prefix = runtimeSettings?.Merchello.InvoiceNumberPrefix ?? settings.Value.InvoiceNumberPrefix;
            var template = runtimeSettings?.Merchello.InvoiceNumberTemplate ?? settings.Value.InvoiceNumberTemplate;
            var storeCurrencyCode = !string.IsNullOrWhiteSpace(draft.StoreCurrencyCode)
                ? draft.StoreCurrencyCode
                : runtimeSettings?.Merchello.StoreCurrencyCode ?? settings.Value.StoreCurrencyCode;
            // The quote keeps the tax basis it was priced in, even when the store setting changed since.
            var calculationLines = BuildCalculationLines(draft);
            var pricesIncludeTax = calculationLines.AlignPricesIncludeTax(runtimeSettings?.Merchello.PricesIncludeTax ?? false);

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

            // The amounts the quote does not store: the subtotal after discount and VAT stripping, and the shipping charged.
            var quotedTotals = await CalculateTotalsAsync(
                draft,
                calculationLines,
                (await ResolveStoreDefaultsAsync(ct)).DefaultCountry,
                pricesIncludeTax,
                ct);

            // Resolve store-scoped default warehouse for lines that do not specify one (short read scope)
            var defaultWarehouseId = draft.LineItems.FirstOrDefault(li => li.WarehouseId.HasValue)?.WarehouseId
                ?? Guid.Empty;
            if (defaultWarehouseId == Guid.Empty)
            {
                using (var warehouseScope = efCoreScopeProvider.CreateScope())
                {
                    await warehouseScope.ExecuteWithContextAsync(async db =>
                    {
                        defaultWarehouseId = await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseIdAsync(
                            db,
                            effectiveStoreId,
                            runtimeSettings?.DefaultWarehouseId,
                            requireShippingOptions: false,
                            ct);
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
                    holdPinned = await pinScope.ExecuteWriteWithContextAsync(async db =>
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
            var backorderedStockKeys = new HashSet<(Guid ProductId, Guid WarehouseId)>();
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
                    if (IsLineItemMarkedBackordered(item.ExtendedData))
                    {
                        backorderedStockKeys.Add((item.ProductId!.Value, targetWarehouseId));
                    }

                    continue;
                }

                CrudResult<StockReservationResult> reserveRes;
                try
                {
                    reserveRes = await inventoryService.ReserveStockDetailedAsync(
                        item.ProductId!.Value,
                        targetWarehouseId,
                        item.Quantity,
                        cancellationToken: ct);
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

                if (!reserveRes.Success || reserveRes.ResultObject?.Reserved != true)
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
                if (reserveRes.ResultObject.IsBackordered)
                {
                    backorderedStockKeys.Add((item.ProductId.Value, targetWarehouseId));
                }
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
                string? matchedByEmail = null;
                var email = draft.CustomerEmail ?? draft.BillingAddress.Email;
                if (!customerId.HasValue)
                {
                    var resolvedEmail = string.IsNullOrWhiteSpace(email)
                        ? $"draft-{draft.Id:N}@merchello.local"
                        : email.Trim();
                    var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
                    {
                        Email = resolvedEmail,
                        BillingAddress = draft.BillingAddress,
                        IsFromAccountHolder = false
                    }, ct);
                    customerId = customer.Id;
                    matchedByEmail = resolvedEmail;
                }

                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        using var scope = efCoreScopeProvider.CreateScope();
                        var ok = await scope.ExecuteWriteWithContextAsync(async db =>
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
                                  ?? await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseIdAsync(
                                      db,
                                      effectiveStoreId,
                                      runtimeSettings?.DefaultWarehouseId,
                                      requireShippingOptions: false,
                                      ct);

                            // Group line items by resolved warehouse so each Order.WarehouseId matches
                            // the exact warehouse where its physical lines were reserved
                            var warehouseGroups = trackedItems
                                .GroupBy(li => li.WarehouseId ?? effectiveDefaultWarehouseId)
                                .ToList();

                            var fallbackShippingOptionId = await StoreWarehouseFallbackHelper.ResolveFallbackShippingOptionIdAsync(
                                db,
                                effectiveStoreId,
                                effectiveDefaultWarehouseId,
                                ct);

                            var invoiceNumber = await _invoiceNumberGenerator.GenerateNextAsync(db, new InvoiceNumberGenerationContext
                            {
                                Prefix = prefix,
                                Template = template,
                                StoreKey = effectiveStoreKey,
                                StoreId = effectiveStoreId,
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
                            // Settings or rates may have changed since the quote. The quote always wins, so use the
                            // recalculated parts only when they add up to it.
                            var totalsMatchQuote = quotedTotals.Total == trackedDraft.Total && quotedTotals.SubTotal == trackedDraft.SubTotal;
                            invoice.AdjustedSubTotal = totalsMatchQuote
                                ? quotedTotals.AdjustedSubTotal
                                : Math.Max(0m, currencyService.Round(trackedDraft.SubTotal - trackedDraft.DiscountAmount, trackedDraft.CurrencyCode));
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
                            OrderPlacedWithoutAccount.MarkIfNeeded(
                                invoice,
                                await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == invoice.CustomerId, ct),
                                placedByAccountHolder: false,
                                matchedByEmail,
                                isAssignedByStaff: true);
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
                                    var warehouseShippingOptionId = await StoreWarehouseFallbackHelper.ResolveFallbackShippingOptionIdAsync(
                                        db,
                                        effectiveStoreId,
                                        groupWarehouseId,
                                        ct);

                                    orderShippingOptionId = warehouseShippingOptionId != Guid.Empty
                                        ? warehouseShippingOptionId
                                        : trackedDraft.SelectedShippingOptionId ?? fallbackShippingOptionId;
                                }

                                var orderShippingCost = isPrimaryOrder ? trackedDraft.ShippingAmount : 0m;
                                var orderShippingCostInStore = isPrimaryOrder
                                    ? ConvertToStoreCurrency(trackedDraft.ShippingAmount)
                                    : 0m;

                                var anyBackordered = group.Any(item =>
                                    item.ProductId.HasValue &&
                                    item.Quantity > 0 &&
                                    backorderedStockKeys.Contains((item.ProductId.Value, groupWarehouseId)));

                                var order = orderFactory.Create(
                                    invoice,
                                    groupWarehouseId,
                                    orderShippingOptionId,
                                    orderShippingCost,
                                    orderShippingCostInStore,
                                    anyBackordered ? OrderStatus.AwaitingStock : OrderStatus.Pending);
                                order.StoreId = invoice.StoreId;

                                // Under gross pricing an exempt line stays taxable at its home rate, so a later edit
                                // can still strip the VAT inside its price.
                                var keepTaxOnLines = !trackedDraft.TaxExempt || pricesIncludeTax;
                                foreach (var item in group)
                                {
                                    var li = LineItemFactory.CreateCustomLineItem(
                                        order.Id,
                                        item.Name,
                                        item.Sku ?? $"DRAFT-{item.SortOrder + 1}",
                                        item.UnitPrice,
                                        item.Cost,
                                        item.Quantity,
                                        item.IsTaxable && keepTaxOnLines,
                                        keepTaxOnLines ? item.TaxRate : 0m);
                                    li.ProductId = item.ProductId;
                                    li.LineItemType = item.LineItemType;
                                    li.TaxGroupId = item.TaxGroupId;
                                    li.CopyPricesIncludeTaxFrom(item);
                                    li.AmountInStoreCurrency = ConvertToStoreCurrency(item.UnitPrice);
                                    if (item.TaxGroupId.HasValue)
                                    {
                                        li.ExtendedData[Constants.ExtendedDataKeys.TaxGroupId] = item.TaxGroupId.Value.ToString();
                                    }

                                    if (item.ProductId.HasValue &&
                                        backorderedStockKeys.Contains((item.ProductId.Value, groupWarehouseId)))
                                    {
                                        li.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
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

                            if (totalsMatchQuote)
                            {
                                InvoiceTaxShippingHelper.ReconcileOrderShippingCosts(
                                    orders,
                                    orders.Select(o => o.ShippingCost).ToList(),
                                    quotedTotals.Shipping,
                                    trackedDraft.CurrencyCode,
                                    currencyService);
                                foreach (var order in orders)
                                {
                                    order.ShippingCostInStoreCurrency = ConvertToStoreCurrency(order.ShippingCost);
                                }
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

            // The conversion has committed: the payment and the notifications below must run to completion even if
            // the request is cancelled, and a payment failure must not skip the notifications.
            if (parameters.MarkAsPaid && paymentService != null)
            {
                await RecordMarkAsPaidPaymentAsync(draft, createdInvoice!, parameters.PaymentProviderAlias, result);
            }

            await notificationPublisher.PublishAsync(new InvoiceSavedNotification(createdInvoice!), CancellationToken.None);
            foreach (var createdOrder in createdOrders)
            {
                await notificationPublisher.PublishAsync(new OrderCreatedNotification(createdOrder), CancellationToken.None);
            }
            await notificationPublisher.PublishAsync(new DraftOrderConvertedNotification(draft, createdInvoice!.Id, createdInvoice.InvoiceNumber), CancellationToken.None);

            result.ResultObject = createdInvoice;
            return result;
        }, ct);

    /// <inheritdoc />
    public DraftOrderCheckoutPaymentState GetConvertedInvoicePaymentState(Invoice? convertedInvoice)
    {
        if (convertedInvoice == null || convertedInvoice.IsDeleted || convertedInvoice.IsCancelled)
        {
            return DraftOrderCheckoutPaymentState.None;
        }

        if (paymentService == null)
        {
            // The payment status cannot be calculated: never let the payment link start a second payment.
            return DraftOrderCheckoutPaymentState.PaymentInProgress;
        }

        // Any captured or authorized money on the converted invoice means the link must never take another payment.
        var paymentStatus = CalculateInvoicePaymentStatus(paymentService, convertedInvoice);
        if (paymentStatus.TotalPaid > 0m || paymentStatus.TotalAuthorized > 0m)
        {
            return DraftOrderCheckoutPaymentState.Paid;
        }

        // Same time-bounded rule as the unpaid invoice expiration job: a stale pending marker no longer blocks the link.
        return UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(convertedInvoice, DateTime.UtcNow)
            ? DraftOrderCheckoutPaymentState.PaymentInProgress
            : DraftOrderCheckoutPaymentState.None;
    }

    private static PaymentStatusDetails CalculateInvoicePaymentStatus(IPaymentService payments, Invoice invoice) =>
        payments.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

    /// <summary>
    /// Records the manual "mark as paid" payment of a converted draft order. It runs after the conversion has committed,
    /// so it is never cancelled by the request and never throws: a failure is logged and surfaced as a warning on
    /// <paramref name="result"/>. The draft-scoped idempotency key makes a retried conversion record it at most once.
    /// </summary>
    private async Task RecordMarkAsPaidPaymentAsync(
        DraftOrder draft,
        Invoice invoice,
        string? paymentProviderAlias,
        CrudResult<Invoice> result)
    {
        if (paymentService == null)
        {
            return;
        }

        string? failureReason = null;
        try
        {
            await storeSettingsService.EnsureReadableAsync(CancellationToken.None);
            var paymentResult = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = string.IsNullOrWhiteSpace(paymentProviderAlias)
                    ? Constants.PaymentProviders.Aliases.Manual
                    : paymentProviderAlias.Trim(),
                MethodAlias = Constants.PaymentProviders.Aliases.Manual,
                MethodDisplayName = "Draft Order Payment",
                TransactionId = $"draft-{draft.Id:N}",
                IdempotencyKey = $"draft-pay-{draft.Id:N}",
                Amount = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                CaptureStatus = PaymentCaptureStatus.Captured
            }, CancellationToken.None);

            if (paymentResult.Success)
            {
                return;
            }

            failureReason = string.Join("; ", paymentResult.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Error && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message));
            logger.LogWarning(
                "Draft order {DraftOrderId} was converted to invoice {InvoiceId}, but recording its payment failed: {Reason}",
                draft.Id,
                invoice.Id,
                failureReason);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Draft order {DraftOrderId} was converted to invoice {InvoiceId}, but recording its payment threw.",
                draft.Id,
                invoice.Id);
        }

        result.AddWarningMessage(string.IsNullOrWhiteSpace(failureReason)
            ? $"The draft order was converted to invoice {invoice.InvoiceNumber}, but the payment could not be recorded. Retry the conversion or record the payment on the invoice."
            : $"The draft order was converted to invoice {invoice.InvoiceNumber}, but the payment could not be recorded ({failureReason}). Retry the conversion or record the payment on the invoice.");
    }

    public Task<CrudResult<DraftOrder>> CancelAsync(Guid id, CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(id, async () =>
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

            var hadHold = false;
            List<StockHold> staleReservations = [];
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var (tracked, checkoutInvoice, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                        db, db.DraftOrders.ApplyStoreScope(storeContext, d => d.StoreId), existing, GetConvertedInvoicePaymentState, cancelsInvoice: true, ct);
                    if (tracked == null)
                    {
                        return false;
                    }

                    if (checkoutProblem != null || tracked.Status == DraftOrderStatus.Completed)
                    {
                        result.AddErrorMessage(checkoutProblem ?? "Completed draft orders cannot be cancelled.");
                        return false;
                    }

                    if (checkoutInvoice != null)
                    {
                        staleReservations = await CancelCheckoutInvoiceAsync(db, checkoutInvoice, "Draft order cancelled", ct);
                    }

                    hadHold = tracked.ReserveInventory;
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

            if (hadHold)
            {
                await ReleaseDraftInventoryAsync(existing, CancellationToken.None);
            }

            await ReleaseReservationsAsync(existing, staleReservations);
            return result;
        }, ct);

    public Task<bool> ReleaseInventoryHoldAsync(Guid draftOrderId, CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(draftOrderId, async () =>
        {
            var draft = await GetByIdAsync(draftOrderId, ct);
            if (draft == null)
            {
                return false;
            }

            return await ReleaseInventoryHoldInternalAsync(draft, ct);
        }, ct);

    public Task<bool> CompleteFromCheckoutAsync(Guid draftOrderId, Guid invoiceId, CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(draftOrderId, async () =>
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
                transitioned = await scope.ExecuteWriteWithContextAsync(async db =>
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
        }, ct);

    public Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default) =>
        DraftOrderLocks.ExecuteLockedAsync(id, async () =>
        {
            var result = new CrudResult<bool>();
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

            var hadHold = false;
            List<StockHold> staleReservations = [];
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                result.ResultObject = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var (tracked, checkoutInvoice, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                        db,
                        db.DraftOrders.ApplyStoreScope(storeContext, d => d.StoreId).Include(d => d.LineItems).AsSplitQuery(),
                        existing,
                        GetConvertedInvoicePaymentState,
                        cancelsInvoice: true,
                        ct);
                    if (tracked == null)
                    {
                        return false;
                    }

                    if (checkoutProblem != null || tracked.Status == DraftOrderStatus.Completed)
                    {
                        result.AddErrorMessage(checkoutProblem ?? "Completed draft orders cannot be deleted.");
                        return false;
                    }

                    if (checkoutInvoice != null)
                    {
                        staleReservations = await CancelCheckoutInvoiceAsync(db, checkoutInvoice, "Draft order deleted", ct);
                    }

                    hadHold = tracked.ReserveInventory;
                    db.DraftOrders.Remove(tracked);
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();
            }

            if (hadHold)
            {
                await ReleaseDraftInventoryAsync(existing, CancellationToken.None);
            }

            await ReleaseReservationsAsync(existing, staleReservations);
            return result;
        }, ct);

    public async Task<int> ProcessExpirationsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        List<Guid> candidateLinkIds;
        List<Guid> candidateHoldIds;

        // Phase 1 (short read scope): Identify candidate expired links and expired inventory holds
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (candidateLinkIds, candidateHoldIds) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var baseQuery = db.DraftOrders.AsNoTracking().ApplyStoreScope(storeContext, d => d.StoreId);

                var linkIds = await baseQuery
                    .Where(d =>
                        d.Status == DraftOrderStatus.LinkSent &&
                        d.PaymentLinkExpiresAtUtc.HasValue &&
                        d.PaymentLinkExpiresAtUtc.Value <= now)
                    .Select(d => d.Id)
                    .ToListAsync(ct);

                var holdIds = await baseQuery
                    .Where(d =>
                        d.ReserveInventory &&
                        d.ReserveInventoryUntilUtc.HasValue &&
                        d.ReserveInventoryUntilUtc.Value <= now &&
                        (d.Status == DraftOrderStatus.Open ||
                         d.Status == DraftOrderStatus.LinkSent ||
                         d.Status == DraftOrderStatus.Expired))
                    .Select(d => d.Id)
                    .ToListAsync(ct);

                return (linkIds, holdIds);
            });
            readScope.Complete();
        }

        var linkSet = candidateLinkIds.ToHashSet();
        var holdSet = candidateHoldIds.ToHashSet();
        var allCandidateIds = linkSet.Union(holdSet).ToList();

        var expiredDrafts = new List<DraftOrder>();
        var affectedDraftIds = new HashSet<Guid>();

        // Phase 2: Acquire per-draft lock and atomically verify & claim each expiration so
        // concurrent ConvertToInvoiceAsync pinning ReserveInventoryUntilUtc can never be raced.
        foreach (var draftId in allCandidateIds)
        {
            var expiredDraft = await DraftOrderLocks.ExecuteLockedAsync(draftId, async () =>
            {
                DraftOrder? expiredLinkDraft = null;
                DraftOrder? holdToRelease = null;
                var read = await GetByIdAsync(draftId, ct);
                if (read == null)
                {
                    return null;
                }

                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    var outcome = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var checkNow = DateTime.UtcNow;
                        DraftOrder? linkSnapshot = null;
                        DraftOrder? holdSnapshot = null;

                        // A buyer who is paying when the link expires finishes the order
                        var (_, _, checkoutProblem) = await DraftOrderCheckoutGuard.LockAsync(
                            db, db.DraftOrders.AsNoTracking().ApplyStoreScope(storeContext, d => d.StoreId), read, GetConvertedInvoicePaymentState, cancelsInvoice: false, ct);
                        if (linkSet.Contains(draftId) && checkoutProblem == null)
                        {
                            var linkRows = await db.DraftOrders
                                .ApplyStoreScope(storeContext, d => d.StoreId)
                                .Where(x => x.Id == draftId &&
                                            x.Status == DraftOrderStatus.LinkSent &&
                                            x.PaymentLinkExpiresAtUtc != null &&
                                            x.PaymentLinkExpiresAtUtc <= checkNow)
                                .ExecuteUpdateAsync(s => s
                                    .SetProperty(x => x.Status, DraftOrderStatus.Expired)
                                    .SetProperty(x => x.PaymentLinkToken, (string?)null)
                                    .SetProperty(x => x.PaymentLinkUrl, (string?)null)
                                    .SetProperty(x => x.DateUpdated, checkNow), ct);
                            if (linkRows > 0)
                            {
                                linkSnapshot = await db.DraftOrders
                                    .AsNoTracking()
                                    .Include(d => d.LineItems)
                                    .AsSplitQuery()
                                    .FirstOrDefaultAsync(d => d.Id == draftId, ct);
                            }
                        }

                        if (holdSet.Contains(draftId))
                        {
                            var holdRows = await db.DraftOrders
                                .ApplyStoreScope(storeContext, d => d.StoreId)
                                .Where(x => x.Id == draftId &&
                                            x.ReserveInventory &&
                                            x.ReserveInventoryUntilUtc != null &&
                                            x.ReserveInventoryUntilUtc <= checkNow &&
                                            (x.Status == DraftOrderStatus.Open ||
                                             x.Status == DraftOrderStatus.LinkSent ||
                                             x.Status == DraftOrderStatus.Expired))
                                .ExecuteUpdateAsync(s => s
                                    .SetProperty(x => x.ReserveInventory, false)
                                    .SetProperty(x => x.ReserveInventoryUntilUtc, (DateTime?)null)
                                    .SetProperty(x => x.DateUpdated, checkNow), ct);
                            if (holdRows > 0)
                            {
                                holdSnapshot = linkSnapshot ?? await db.DraftOrders
                                    .AsNoTracking()
                                    .Include(d => d.LineItems)
                                    .AsSplitQuery()
                                    .FirstOrDefaultAsync(d => d.Id == draftId, ct);
                            }
                        }

                        return (linkSnapshot, holdSnapshot);
                    });
                    scope.Complete();
                    (expiredLinkDraft, holdToRelease) = outcome;
                }

                if (holdToRelease != null)
                {
                    await ReleaseDraftInventoryAsync(holdToRelease, ct);
                    affectedDraftIds.Add(draftId);
                }

                if (expiredLinkDraft != null)
                {
                    affectedDraftIds.Add(draftId);
                }

                return expiredLinkDraft;
            }, ct);

            if (expiredDraft != null)
            {
                expiredDrafts.Add(expiredDraft);
            }
        }

        foreach (var d in expiredDrafts)
        {
            await notificationPublisher.PublishAsync(new DraftOrderExpiredNotification(d), ct);
        }

        return affectedDraftIds.Count;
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

        // Brand the quote with the draft's own store: in All Stores mode the ambient context is anchored on another
        // store. The scope is entered synchronously here and released before the PDF is drawn.
        MerchelloStoreRuntimeSettings? runtime = null;
        if (storeSettingsService != null)
        {
            var draftStoreTarget = await storeContext.ResolveStoreScopeTargetAsync(draft.StoreId, multiStoreService, ct);
            using (storeContext.BeginResolvedStoreScope(draftStoreTarget))
            {
                runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            }
        }

        var storeName = !string.IsNullOrWhiteSpace(runtime?.Merchello.Store.Name)
            ? runtime!.Merchello.Store.Name
            : settings.Value.Store.Name;
        var storeAddress = runtime?.Merchello.Store.Address ?? settings.Value.Store.Address;
        var logoMediaKey = runtime?.Merchello.Store.LogoMediaKey ?? settings.Value.Store.LogoMediaKey;
        var taxRegNumber = runtime?.Merchello.Store.TaxRegistrationNumber ?? settings.Value.Store.TaxRegistrationNumber;
        var footerNotes = runtime?.Merchello.Store.DocumentFooterNotes ?? settings.Value.Store.DocumentFooterNotes;
        var logoBytes = mediaContentResolver != null && logoMediaKey.HasValue
            ? await mediaContentResolver.ReadMediaBytesAsync(logoMediaKey, ct)
            : null;

        using var document = pdfService.CreateDocument($"Quote {draft.DraftNumber}");
        var (page, gfx) = pdfService.AddPage(document);
        var renderedPages = new List<PdfPage> { page };
        var effectiveStoreName = string.IsNullOrWhiteSpace(storeName) ? "Merchello Store" : storeName;

        try
        {
            var headerBranding = new PdfHeaderBranding(
                LogoBytes: logoBytes,
                TaxRegistrationNumber: taxRegNumber);
            var y = pdfService.DrawHeader(gfx, page, $"QUOTE / PROFORMA — {draft.DraftNumber}", effectiveStoreName, storeAddress, headerBranding);

            var leftX = pdfService.Margins.Left;
            var printableWidth = Math.Max(120.0, page.Width.Point - pdfService.Margins.Left - pdfService.Margins.Right);
            var rightMetaX = page.Width.Point - pdfService.Margins.Right - 185;
            var footerReservedHeight = pdfService.MeasureFooterHeight(gfx, page, footerNotes);

            double DrawQuoteContinuationHeader(PdfPage contPage, XGraphics contGfx)
            {
                var topY = pdfService.Margins.Top;
                var rightWidth = contGfx.MeasureString(effectiveStoreName, pdfService.Fonts.Small).Width;
                pdfService.DrawText(contGfx, effectiveStoreName, contPage.Width.Point - pdfService.Margins.Right - rightWidth, topY, pdfService.Fonts.Small, XBrushes.DimGray);
                pdfService.DrawText(contGfx, $"QUOTE / PROFORMA — {draft.DraftNumber} (continued)", leftX, topY, pdfService.Fonts.BodyBold);
                var lineY = topY + 12;
                pdfService.DrawLine(contGfx, lineY, pdfService.Margins.Left, pdfService.Margins.Right, contPage);
                return lineY + 14;
            }

            void EnsureSpace(double neededHeight)
            {
                if (y + neededHeight > page.Height.Point - footerReservedHeight)
                {
                    gfx.Dispose();
                    (page, gfx) = pdfService.AddPage(document);
                    renderedPages.Add(page);
                    y = DrawQuoteContinuationHeader(page, gfx);
                }
            }

            y += 8;
            pdfService.DrawText(gfx, $"Quote Number: {draft.DraftNumber}", leftX, y, pdfService.Fonts.BodyBold);
            pdfService.DrawText(gfx, $"Date: {draft.DateCreated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", rightMetaX, y, pdfService.Fonts.Body);
            y += 16;

            var customerDisplay = !string.IsNullOrWhiteSpace(draft.BillingAddress.Name)
                ? draft.BillingAddress.Name.Trim()
                : !string.IsNullOrWhiteSpace(draft.CustomerEmail)
                    ? draft.CustomerEmail.Trim()
                    : "Guest";
            pdfService.DrawText(gfx, $"Customer: {customerDisplay}", leftX, y, pdfService.Fonts.Body);
            if (draft.PaymentLinkExpiresAtUtc.HasValue)
            {
                pdfService.DrawText(gfx, $"Valid Until: {draft.PaymentLinkExpiresAtUtc.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC", rightMetaX, y, pdfService.Fonts.Body);
            }

            y += 16;

            if (!string.IsNullOrWhiteSpace(draft.CustomerEmail) &&
                !string.Equals(draft.CustomerEmail.Trim(), customerDisplay, StringComparison.OrdinalIgnoreCase))
            {
                pdfService.DrawText(gfx, $"Email: {draft.CustomerEmail.Trim()}", leftX, y, pdfService.Fonts.Small, XBrushes.DimGray);
                y += 14;
            }

            if (!string.IsNullOrWhiteSpace(draft.PurchaseOrder) || draft.TaxExempt)
            {
                if (!string.IsNullOrWhiteSpace(draft.PurchaseOrder))
                {
                    pdfService.DrawText(gfx, $"PO #: {draft.PurchaseOrder.Trim()}", leftX, y, pdfService.Fonts.Body);
                }

                if (draft.TaxExempt)
                {
                    pdfService.DrawText(gfx, "Tax Status: Tax Exempt (B2B)", rightMetaX, y, pdfService.Fonts.BodyBold, XBrushes.DimGray);
                }

                y += 16;
            }

            var billingLines = FormatQuoteAddressLines(draft.BillingAddress);
            var shippingLines = draft.ShippingSameAsBilling
                ? billingLines
                : FormatQuoteAddressLines(draft.ShippingAddress);
            if (billingLines.Count > 0 || shippingLines.Count > 0)
            {
                y += 6;
                var colWidth = (printableWidth / 2.0) - 10.0;
                var shipX = leftX + (printableWidth / 2.0) + 4.0;
                var billY = DrawQuoteAddressColumn(pdfService, gfx, "Bill To:", billingLines, leftX, y, colWidth);
                var shipY = DrawQuoteAddressColumn(pdfService, gfx, "Ship To:", shippingLines, shipX, y, colWidth);
                y = Math.Max(billY, shipY) + 12;
            }
            else
            {
                y += 10;
            }

            var columns = new List<PdfTableColumn>
            {
                new("Item", Math.Round(printableWidth * 0.43, 2), PdfTextAlignment.Left),
                new("SKU", Math.Round(printableWidth * 0.18, 2), PdfTextAlignment.Left),
                new("Qty", Math.Round(printableWidth * 0.10, 2), PdfTextAlignment.Right),
                new("Unit Price", Math.Round(printableWidth * 0.14, 2), PdfTextAlignment.Right),
                new("Total", Math.Round(printableWidth * 0.15, 2), PdfTextAlignment.Right)
            };

            var rows = draft.LineItems.OrderBy(li => li.SortOrder).Select(li =>
            {
                var lineTotal = currencyService.Round(li.UnitPrice * li.Quantity, draft.CurrencyCode);
                return new[]
                {
                    li.Name,
                    li.Sku ?? "-",
                    li.Quantity.ToString(CultureInfo.InvariantCulture),
                    currencyService.FormatWithSymbol(li.UnitPrice, draft.CurrencySymbol),
                    currencyService.FormatWithSymbol(lineTotal, draft.CurrencySymbol)
                };
            }).ToList();

            (page, gfx, y) = pdfService.DrawPaginatedTable(
                document,
                page,
                gfx,
                y,
                columns,
                rows,
                leftX,
                accentColorHex: null,
                footerReservedHeight,
                DrawQuoteContinuationHeader,
                contPage => renderedPages.Add(contPage));
            y += 14;

            var summaryRowCount = 3 + (draft.DiscountAmount > 0m ? 1 : 0) + (draft.ShippingAmount > 0m ? 1 : 0);
            var summaryHeight = (summaryRowCount * 16.0) + 12.0;
            var notesHeight = !string.IsNullOrWhiteSpace(draft.Notes)
                ? 24.0 + pdfService.MeasureWrappedTextHeight(gfx, draft.Notes.Trim(), printableWidth, pdfService.Fonts.Small, lineHeight: 12.0)
                : 0.0;

            EnsureSpace(summaryHeight);

            var totalsLabelX = page.Width.Point - pdfService.Margins.Right - 180;
            var totalsValueX = totalsLabelX + 95;

            void DrawSummaryRow(string label, decimal amount, bool bold = false)
            {
                var font = bold ? pdfService.Fonts.BodyBold : pdfService.Fonts.Body;
                pdfService.DrawText(gfx, label, totalsLabelX, y, font);
                pdfService.DrawText(gfx, currencyService.FormatWithSymbol(amount, draft.CurrencySymbol), totalsValueX, y, font);
                y += 16;
            }

            DrawSummaryRow("Subtotal:", draft.SubTotal);
            if (draft.DiscountAmount > 0m) DrawSummaryRow("Discount:", -draft.DiscountAmount);
            if (draft.ShippingAmount > 0m) DrawSummaryRow("Shipping:", draft.ShippingAmount);
            DrawSummaryRow(draft.TaxExempt ? "Tax (Exempt):" : "Tax:", draft.Tax);
            pdfService.DrawLine(gfx, y - 4, totalsLabelX, pdfService.Margins.Right, page);
            y += 6;
            DrawSummaryRow("Total:", draft.Total, bold: true);

            if (!string.IsNullOrWhiteSpace(draft.Notes))
            {
                y += 8;
                EnsureSpace(notesHeight);
                pdfService.DrawText(gfx, "Notes / Terms:", leftX, y, pdfService.Fonts.BodyBold);
                y += 14;
                y = pdfService.DrawWrappedText(gfx, draft.Notes.Trim(), leftX, y, printableWidth, pdfService.Fonts.Small, XBrushes.DimGray, lineHeight: 12.0);
            }

            if (!string.IsNullOrWhiteSpace(draft.PaymentLinkUrl))
            {
                y += 10;
                var linkText = $"Pay online: {draft.PaymentLinkUrl}";
                var linkHeight = pdfService.MeasureWrappedTextHeight(gfx, linkText, printableWidth, pdfService.Fonts.Small, lineHeight: 12.0);
                EnsureSpace(linkHeight + 8);
                pdfService.DrawWrappedText(gfx, linkText, leftX, y, printableWidth, pdfService.Fonts.Small, XBrushes.DimGray, lineHeight: 12.0);
            }
        }
        finally
        {
            gfx.Dispose();
        }

        var generatedUtc = DateTime.UtcNow;
        var totalPages = Math.Max(1, renderedPages.Count);
        for (var i = 0; i < renderedPages.Count; i++)
        {
            using var footerGfx = XGraphics.FromPdfPage(renderedPages[i], XGraphicsPdfPageOptions.Append);
            pdfService.DrawFooter(footerGfx, renderedPages[i], i + 1, totalPages, generatedUtc, footerNotes);
        }

        return new RenderedDocumentResult
        {
            Content = pdfService.SaveToBytes(document),
            ContentType = "application/pdf",
            FileName = $"Quote-{draft.DraftNumber}.pdf"
        };
    }

    private static List<string> FormatQuoteAddressLines(Address? address)
    {
        if (address == null)
        {
            return [];
        }

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(address.Name)) lines.Add(address.Name.Trim());
        if (!string.IsNullOrWhiteSpace(address.Company)) lines.Add(address.Company.Trim());
        if (!string.IsNullOrWhiteSpace(address.AddressOne)) lines.Add(address.AddressOne.Trim());
        if (!string.IsNullOrWhiteSpace(address.AddressTwo)) lines.Add(address.AddressTwo.Trim());
        var cityStatePostal = string.Join(", ",
            new[] { address.TownCity, address.CountyState?.Name ?? address.CountyState?.RegionCode, address.PostalCode }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim()));
        if (!string.IsNullOrWhiteSpace(cityStatePostal)) lines.Add(cityStatePostal);
        var country = !string.IsNullOrWhiteSpace(address.Country) ? address.Country.Trim() : address.CountryCode?.Trim();
        if (!string.IsNullOrWhiteSpace(country)) lines.Add(country);
        if (!string.IsNullOrWhiteSpace(address.Phone)) lines.Add(address.Phone.Trim());
        return lines;
    }

    private static double DrawQuoteAddressColumn(
        IPdfService pdf,
        XGraphics graphics,
        string heading,
        List<string> lines,
        double x,
        double startY,
        double maxWidth)
    {
        var y = startY;
        pdf.DrawText(graphics, heading, x, y, pdf.Fonts.BodyBold);
        y += 14;

        foreach (var line in lines)
        {
            y = pdf.DrawWrappedText(graphics, line, x, y, maxWidth, pdf.Fonts.Small, XBrushes.Black, lineHeight: 12.0);
        }

        return y;
    }

    private async Task<HashSet<Guid>> PopulateAndCalculateLineItemsAsync(
        DraftOrder draft,
        List<CreateDraftOrderLineItemDto> incomingItems,
        string defaultCountry,
        CancellationToken ct)
    {
        var (countryCode, regionCode) = ResolveTaxDestination(draft, defaultCountry);

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var pricesIncludeTax = runtime?.Merchello.PricesIncludeTax ?? false;

        // Hydrate product tax groups, costs, SKUs, and fulfilling warehouses in a single read scope for any catalog-backed line items.
        var catalogProductIds = incomingItems
            .Where(i => i.ProductId.HasValue && i.ProductId.Value != Guid.Empty)
            .Select(i => i.ProductId!.Value)
            .Distinct()
            .ToList();

        var allowedWarehouseIds = catalogProductIds.Count > 0
            ? await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct)
            : null;

        Dictionary<Guid, (Guid ProductRootId, Guid? TaxGroupId, bool IsDigitalProduct, decimal CostOfGoods, string? Sku)> productLookup = [];
        Dictionary<Guid, List<Guid>> rootWarehousePriorityLookup = [];
        Dictionary<Guid, List<(Guid WarehouseId, bool TrackStock, int Stock, int ReservedStock, bool AllowBackorder, int? BackorderLimit)>> productWarehousesLookup = [];
        var fallbackWarehouseId = Guid.Empty;
        var digitalProductIds = new HashSet<Guid>();

        if (catalogProductIds.Count > 0)
        {
            using var productScope = efCoreScopeProvider.CreateScope();
            var loaded = await productScope.ExecuteWithContextAsync(async db =>
            {
                var rows = await db.Products
                    .AsNoTracking()
                    .Where(p => catalogProductIds.Contains(p.Id))
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        TaxGroupId = (Guid?)p.ProductRoot.TaxGroupId,
                        p.ProductRoot.IsDigitalProduct,
                        p.CostOfGoods,
                        p.Sku
                    })
                    .ToListAsync(ct);

                var rootIds = rows.Select(r => r.ProductRootId).Distinct().ToList();
                var rootWarehouses = rootIds.Count > 0
                    ? await db.ProductRootWarehouses
                        .AsNoTracking()
                        .Where(prw => rootIds.Contains(prw.ProductRootId))
                        .OrderBy(prw => prw.PriorityOrder)
                        .ThenBy(prw => prw.WarehouseId)
                        .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
                        .ToListAsync(ct)
                    : [];

                var prodWarehouses = await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => catalogProductIds.Contains(pw.ProductId))
                    .OrderBy(pw => pw.WarehouseId)
                    .Select(pw => new
                    {
                        pw.ProductId,
                        pw.WarehouseId,
                        pw.TrackStock,
                        pw.Stock,
                        pw.ReservedStock,
                        pw.AllowBackorder,
                        pw.BackorderLimit
                    })
                    .ToListAsync(ct);

                var needsFallback = incomingItems.Any(i => i.ProductId.HasValue && (!i.WarehouseId.HasValue || i.WarehouseId.Value == Guid.Empty));
                var fallbackWh = needsFallback
                    ? await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseIdAsync(
                        db,
                        draft.StoreId,
                        runtime?.DefaultWarehouseId,
                        requireShippingOptions: false,
                        ct)
                    : Guid.Empty;

                return (rows, rootWarehouses, prodWarehouses, fallbackWh);
            });
            productScope.Complete();

            fallbackWarehouseId = loaded.fallbackWh;
            productLookup = loaded.rows.ToDictionary(
                r => r.Id,
                r => (r.ProductRootId, r.TaxGroupId == Guid.Empty ? null : r.TaxGroupId, r.IsDigitalProduct, r.CostOfGoods, r.Sku));

            foreach (var r in loaded.rows.Where(r => r.IsDigitalProduct))
            {
                digitalProductIds.Add(r.Id);
            }

            rootWarehousePriorityLookup = loaded.rootWarehouses
                .GroupBy(rw => rw.ProductRootId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.WarehouseId).ToList());

            productWarehousesLookup = loaded.prodWarehouses
                .GroupBy(pw => pw.ProductId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => (x.WarehouseId, x.TrackStock, x.Stock, x.ReservedStock, x.AllowBackorder, x.BackorderLimit)).ToList());
        }

        Guid? ResolveWarehouseId(CreateDraftOrderLineItemDto dtoItem, bool hasProductMeta, (Guid ProductRootId, Guid? TaxGroupId, bool IsDigitalProduct, decimal CostOfGoods, string? Sku) productMeta)
        {
            if (dtoItem.WarehouseId is { } explicitWh && explicitWh != Guid.Empty)
            {
                return explicitWh;
            }

            if (!dtoItem.ProductId.HasValue || !hasProductMeta || productMeta.IsDigitalProduct)
            {
                return null;
            }

            bool IsAllowed(Guid warehouseId) =>
                allowedWarehouseIds == null || allowedWarehouseIds.Contains(warehouseId);

            bool HasReservableStock((Guid WarehouseId, bool TrackStock, int Stock, int ReservedStock, bool AllowBackorder, int? BackorderLimit) pw, int qty)
            {
                if (!pw.TrackStock) return true;
                if (!pw.AllowBackorder) return ((long)pw.Stock - pw.ReservedStock) >= qty;
                if (!pw.BackorderLimit.HasValue) return true;
                return ((long)pw.Stock + pw.BackorderLimit.Value - pw.ReservedStock) >= qty;
            }

            var priorityWarehouseIds = rootWarehousePriorityLookup.TryGetValue(productMeta.ProductRootId, out var rws)
                ? rws.Where(IsAllowed).ToList()
                : [];
            var variantWarehouses = productWarehousesLookup.TryGetValue(dtoItem.ProductId.Value, out var pws)
                ? pws.Where(pw => IsAllowed(pw.WarehouseId)).ToList()
                : [];
            var variantByWh = variantWarehouses.ToDictionary(pw => pw.WarehouseId);

            // 1. Highest-priority root warehouse with enough stock
            foreach (var whId in priorityWarehouseIds)
            {
                if (variantByWh.TryGetValue(whId, out var pw) && HasReservableStock(pw, dtoItem.Quantity))
                {
                    return whId;
                }
            }

            // 2. Any variant warehouse with enough stock
            var stockedVariantWh = variantWarehouses.FirstOrDefault(pw => HasReservableStock(pw, dtoItem.Quantity));
            if (stockedVariantWh.WarehouseId != Guid.Empty)
            {
                return stockedVariantWh.WarehouseId;
            }

            // 3. Highest-priority root warehouse (even if insufficient stock, so reservation checks report real stock shortage)
            if (priorityWarehouseIds.Count > 0)
            {
                return priorityWarehouseIds[0];
            }

            // 4. Any variant warehouse row
            if (variantWarehouses.Count > 0)
            {
                return variantWarehouses[0].WarehouseId;
            }

            // 5. Store-scoped fallback warehouse (if configured)
            return fallbackWarehouseId != Guid.Empty && IsAllowed(fallbackWarehouseId)
                ? fallbackWarehouseId
                : null;
        }

        for (var i = 0; i < incomingItems.Count; i++)
        {
            var dtoItem = incomingItems[i];
            (Guid ProductRootId, Guid? TaxGroupId, bool IsDigitalProduct, decimal CostOfGoods, string? Sku) productMeta = default;
            var hasProductMeta = dtoItem.ProductId.HasValue &&
                productLookup.TryGetValue(dtoItem.ProductId.Value, out productMeta);
            var effectiveTaxGroupId = dtoItem.IsTaxable
                ? dtoItem.TaxGroupId ?? (hasProductMeta ? productMeta.TaxGroupId : null)
                : null;
            var effectiveCost = dtoItem.Cost != 0m ? dtoItem.Cost : (hasProductMeta ? productMeta.CostOfGoods : 0m);
            var effectiveSku = !string.IsNullOrWhiteSpace(dtoItem.Sku) ? dtoItem.Sku : (hasProductMeta ? productMeta.Sku : null);
            var effectiveWarehouseId = ResolveWarehouseId(dtoItem, hasProductMeta, productMeta);

            decimal taxRate = 0m;
            if (dtoItem.IsTaxable)
            {
                if (!draft.TaxExempt)
                {
                    if (dtoItem.IsManualTaxRateOverride && dtoItem.TaxRate.HasValue)
                    {
                        taxRate = dtoItem.TaxRate.Value;
                    }
                    else if (effectiveTaxGroupId.HasValue)
                    {
                        taxRate = await taxService.GetApplicableRateAsync(effectiveTaxGroupId.Value, countryCode, regionCode, ct);
                    }
                    else if (dtoItem.TaxRate.HasValue)
                    {
                        taxRate = dtoItem.TaxRate.Value;
                    }
                }
                else if (pricesIncludeTax && !effectiveTaxGroupId.HasValue && dtoItem.TaxRate.HasValue)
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
                currencyService.Round(effectiveCost, draft.CurrencyCode),
                dtoItem.IsTaxable,
                effectiveTaxGroupId,
                taxRate,
                dtoItem.ProductId,
                effectiveWarehouseId,
                effectiveSku,
                dtoItem.LineItemType,
                i);
            entity.ExtendedData[Constants.ExtendedDataKeys.LinePricesIncludeTax] = pricesIncludeTax;
            draft.LineItems.Add(entity);
        }

        var totals = await CalculateTotalsAsync(draft, BuildCalculationLines(draft), defaultCountry, pricesIncludeTax, ct);
        draft.SubTotal = totals.SubTotal;
        draft.Tax = draft.TaxExempt ? 0m : totals.Tax;
        draft.Total = totals.Total;

        draft.ExtendedData = new Dictionary<string, object>(draft.ExtendedData ?? [])
        {
            [Constants.ExtendedDataKeys.ReplacesHomeTax] = runtime?.Merchello.ReplacesHomeTax(countryCode) ?? false
        };

        return digitalProductIds;
    }

    private static (string CountryCode, string? RegionCode) ResolveTaxDestination(DraftOrder draft, string defaultCountry)
    {
        var countryCode = !string.IsNullOrWhiteSpace(draft.ShippingAddress.CountryCode)
            ? draft.ShippingAddress.CountryCode!
            : !string.IsNullOrWhiteSpace(draft.BillingAddress.CountryCode)
                ? draft.BillingAddress.CountryCode!
                : defaultCountry;
        return (countryCode, draft.ShippingAddress.CountyState?.RegionCode ?? draft.BillingAddress.CountyState?.RegionCode);
    }

    private List<LineItem> BuildCalculationLines(DraftOrder draft)
    {
        var calcItems = new List<LineItem>(draft.LineItems.Count + 1);
        foreach (var entity in draft.LineItems.OrderBy(li => li.SortOrder))
        {
            var calcItem = LineItemFactory.CreateCustomLineItem(
                Guid.Empty,
                entity.Name,
                entity.Sku ?? $"DRAFT-{entity.SortOrder + 1}",
                entity.UnitPrice,
                entity.Cost,
                entity.Quantity,
                entity.IsTaxable,
                entity.TaxRate);
            calcItem.Id = entity.Id;
            calcItem.LineItemType = entity.LineItemType;
            calcItem.TaxGroupId = entity.TaxGroupId;
            calcItem.CopyPricesIncludeTaxFrom(entity);
            calcItems.Add(calcItem);
        }

        if (draft.DiscountAmount > 0m)
        {
            calcItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Draft Discount",
                "DRAFT-DISC",
                -draft.DiscountAmount));
        }

        return calcItems;
    }

    private async Task<CalculateLineItemsResult> CalculateTotalsAsync(
        DraftOrder draft,
        List<LineItem> calcItems,
        string defaultCountry,
        bool pricesIncludeTax,
        CancellationToken ct)
    {
        var (countryCode, regionCode) = ResolveTaxDestination(draft, defaultCountry);
        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var shippingPricesIncludeTax = runtime?.Merchello.ShippingPricesIncludeTax ?? false;
        var roundingMode = runtime?.Merchello.OrderRoundingMode ?? Core.Settings.Models.OrderRoundingMode.Default;
        var enableCrossBorderDynamicVat = runtime?.Merchello.ReplacesHomeTax(countryCode) ?? false;
        var homeCountry = !string.IsNullOrWhiteSpace(runtime?.Merchello.HomeTaxCountryCode)
            ? runtime!.Merchello.HomeTaxCountryCode!
            : defaultCountry;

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
                homeTaxRate = Core.Accounting.Helpers.HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
            }
        }

        var shippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, ct);
        var isShippingTaxable = !draft.TaxExempt && shippingTaxConfig.Mode != Core.Tax.Providers.Models.ShippingTaxMode.NotTaxed;
        decimal? shippingTaxRate = shippingTaxConfig.Mode == Core.Tax.Providers.Models.ShippingTaxMode.FixedRate
            ? shippingTaxConfig.Rate
            : null;

        return lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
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
    }

    private async Task<(bool Success, string? FailureReason)> ReserveDraftInventoryAsync(
        DraftOrder draft,
        HashSet<Guid> digitalProductIds,
        CancellationToken ct)
    {
        var physicalCatalogLines = draft.LineItems
            .Where(li => li.ProductId.HasValue && li.Quantity > 0 && !digitalProductIds.Contains(li.ProductId.Value))
            .ToList();

        if (physicalCatalogLines.Count == 0)
        {
            return (false, "No physical catalog products are available to hold inventory.");
        }

        var unresolvedLine = physicalCatalogLines.FirstOrDefault(li => !li.WarehouseId.HasValue);
        if (unresolvedLine != null)
        {
            return (false, $"Unable to hold inventory for '{unresolvedLine.Name}': no fulfilling warehouse is assigned.");
        }

        var reserved = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
        foreach (var item in physicalCatalogLines)
        {
            try
            {
                var res = await inventoryService.ReserveStockDetailedAsync(
                    item.ProductId!.Value,
                    item.WarehouseId!.Value,
                    item.Quantity,
                    cancellationToken: ct);
                if (!res.Success || res.ResultObject?.Reserved != true)
                {
                    var reason = res.Messages.FirstOrDefault()?.Message ?? $"Insufficient stock to hold '{item.Name}'.";
                    logger.LogWarning("Unable to reserve temporary draft stock for product {ProductId} on draft {DraftNumber}: {Error}",
                        item.ProductId, draft.DraftNumber, reason);
                    foreach (var r in reserved)
                    {
                        await inventoryService.ReleaseReservationAsync(r.ProductId, r.WarehouseId, r.Quantity, CancellationToken.None);
                    }

                    return (false, reason);
                }

                if (res.ResultObject.IsBackordered)
                {
                    item.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
                }
                else
                {
                    item.ExtendedData.Remove(Constants.ExtendedDataKeys.IsBackorder);
                }

                reserved.Add((item.ProductId.Value, item.WarehouseId.Value, item.Quantity));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to reserve temporary draft stock for product {ProductId} on draft {DraftNumber}", item.ProductId, draft.DraftNumber);
                foreach (var r in reserved)
                {
                    await inventoryService.ReleaseReservationAsync(r.ProductId, r.WarehouseId, r.Quantity, CancellationToken.None);
                }

                return (false, $"Unable to hold inventory for '{item.Name}': {ex.Message}");
            }
        }

        return (true, null);
    }

    /// <summary>
    /// Marks the stock as held by the draft again, unless its buyer went to pay since it was read: on another server that
    /// can happen at any moment, and the order has reserved the stock for itself then.
    /// </summary>
    private async Task<bool> TryRestoreReserveInventoryFlagAsync(DraftOrder draft)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var restored = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.DraftOrders
                    .Where(d => d.Id == draft.Id &&
                                d.ConvertedInvoiceId == draft.ConvertedInvoiceId &&
                                !d.ReserveInventory &&
                                d.Status != DraftOrderStatus.Completed &&
                                d.Status != DraftOrderStatus.Cancelled)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.ReserveInventory, true)
                        .SetProperty(d => d.ReserveInventoryUntilUtc, draft.ReserveInventoryUntilUtc), CancellationToken.None));
            scope.Complete();
            return restored > 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to restore inventory hold flag on draft {DraftId}", draft.Id);
            return false;
        }
    }

    private async Task<bool> ReleaseInventoryHoldInternalAsync(DraftOrder draft, CancellationToken ct)
    {
        int claimed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            claimed = await scope.ExecuteWriteWithContextAsync(async db =>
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

    private async Task RestoreInventoryHoldExpiryAsync(Guid draftId, DateTime? originalHoldUntilUtc)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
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

    private async Task<string> GenerateNextDraftNumberAsync(Guid? storeId, int offset = 0, CancellationToken ct = default)
    {
        List<string> existingNumbers;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingNumbers = await scope.ExecuteWithContextAsync(async db =>
                await db.DraftOrders
                    .AsNoTracking()
                    .Where(d => d.StoreId == storeId)
                    .Select(d => d.DraftNumber)
                    .ToListAsync(ct));
            scope.Complete();
        }

        var maxSequence = existingNumbers.Count;
        foreach (var number in existingNumbers)
        {
            if (string.IsNullOrWhiteSpace(number))
            {
                continue;
            }

            var dashIndex = number.LastIndexOf('-');
            var numericPart = dashIndex >= 0 ? number[(dashIndex + 1)..] : number;
            if (int.TryParse(numericPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > maxSequence)
            {
                maxSequence = parsed;
            }
        }

        return draftOrderFactory.GenerateDraftNumber(maxSequence + 1 + offset);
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

        var address = addressFactory.CreateAddress(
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
        address.Country = dto.Country;
        return address;
    }

    private static bool IsLineItemMarkedBackordered(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null || !extendedData.TryGetValue(Constants.ExtendedDataKeys.IsBackorder, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }

    private Address CloneAddress(Address source)
    {
        var address = addressFactory.CreateAddress(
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
        address.Country = source.Country;
        return address;
    }

    private sealed record StockHold(Guid ProductId, Guid WarehouseId, int Quantity);
}
