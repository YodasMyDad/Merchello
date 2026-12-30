using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

public class CustomerAccountService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICustomerService customerService,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IGiftCardService? giftCardService = null,
    IProductService? productService = null,
    ICheckoutService? checkoutService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ISellingPlanService? sellingPlanService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null,
    IStorefrontContextService? storefrontContext = null) : ICustomerAccountService
{
    public async Task<CustomerProfileDto?> GetProfileAsync(Guid customerId, CancellationToken ct = default)
    {
        var customer = await customerService.GetByIdAsync(customerId, ct);
        if (customer == null || customer.IsAnonymized)
        {
            return null;
        }

        var (storeCurrency, storeSymbol) = await ResolveStoreCurrencyAsync(ct);
        var hiddenInvoiceIds = await GetHiddenInvoiceIdsAsync(customerId, ct);

        List<(decimal Spent, string? StoreCurrencyCode)> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoices = await scope.ExecuteWithContextAsync(async db =>
            {
                var rows = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => i.CustomerId == customerId && !i.IsDeleted && !i.IsCancelled && !hiddenInvoiceIds.Contains(i.Id))
                    .Select(i => new { i.Id, i.Total, i.TotalInStoreCurrency, i.StoreCurrencyCode, i.CurrencyCode })
                    .ToListAsync(ct);

                // The same amount as staff see: refunds and lost disputes are not spent
                var refunds = await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(db, rows.Select(r => r.Id).ToList(), ct);
                return rows
                    .Select(r => (
                        CustomerSpendMathHelper.ComputeNetInvoiceSpend(r.Total, r.TotalInStoreCurrency, r.StoreCurrencyCode, r.CurrencyCode, refunds.GetValueOrDefault(r.Id)),
                        (string?)r.StoreCurrencyCode))
                    .ToList();
            });
            scope.Complete();
        }

        // Only sum totals matching the active store currency so multi-currency stores never add EUR + USD
        var totalSpent = currencyService.Round(
            invoices
                .Where(i => string.IsNullOrWhiteSpace(i.StoreCurrencyCode) ||
                            string.Equals(i.StoreCurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
                .Sum(i => i.Spent),
            storeCurrency);

        var storeDecimals = currencyService.GetDecimalPlaces(storeCurrency);

        return new CustomerProfileDto
        {
            Id = customer.Id,
            Email = customer.Email,
            IsEmailConfirmed = orderVisibilityService != null && await orderVisibilityService.IsEmailConfirmedAsync(customerId, ct),
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            AcceptsMarketing = customer.AcceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = customer.AcceptsMarketingUpdatedAtUtc,
            MarketingConsentSource = customer.MarketingConsentSource,
            MarketingOptInLevel = customer.MarketingOptInLevel,
            DateCreated = customer.DateCreated,
            OrderCount = invoices.Count,
            TotalSpent = totalSpent,
            FormattedTotalSpent = currencyService.FormatWithSymbol(totalSpent, storeSymbol, storeDecimals)
        };
    }

    public async Task<CrudResult<CustomerProfileDto>> UpdateProfileAsync(
        Guid customerId,
        UpdateCustomerProfileDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CustomerProfileDto>();
        var existing = await customerService.GetByIdAsync(customerId, ct);
        if (existing == null || existing.IsAnonymized)
        {
            result.AddErrorMessage("Customer not found.");
            return result;
        }

        var hasMarketingChange = dto.AcceptsMarketing.HasValue || dto.CancelPendingMarketingConfirmation == true;
        var updateResult = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customerId,
            FirstName = dto.FirstName ?? existing.FirstName,
            LastName = dto.LastName ?? existing.LastName,
            AcceptsMarketing = dto.AcceptsMarketing,
            CancelPendingMarketingConfirmation = dto.CancelPendingMarketingConfirmation ?? false,
            MarketingConsentSource = hasMarketingChange
                ? Constants.MarketingConsentSources.AccountPortal
                : null,
            HonorDoubleOptIn = dto.AcceptsMarketing == true
        }, ct);

        if (!updateResult.Success)
        {
            foreach (var msg in updateResult.Messages)
            {
                result.Messages.Add(msg);
            }

            return result;
        }

        result.ResultObject = await GetProfileAsync(customerId, ct);
        return result;
    }

    public async Task<CustomerOrderHistoryDto> GetOrderHistoryAsync(
        Guid customerId,
        int page = 1,
        int pageSize = 20,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 100);
        var hiddenInvoiceIds = await GetHiddenInvoiceIdsAsync(customerId, ct);

        int totalOrders;
        List<Invoice> invoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var queryResult = await scope.ExecuteWithContextAsync(async db =>
            {
                var baseQuery = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => i.CustomerId == customerId && !i.IsDeleted && !hiddenInvoiceIds.Contains(i.Id));

                var count = await baseQuery.CountAsync(ct);
                var pageItems = await baseQuery
                    .Include(i => i.Payments)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .AsSplitQuery()
                    .OrderByDescending(i => i.DateCreated)
                    .Skip(PagingHelper.GetSkip(safePage, safePageSize))
                    .Take(safePageSize)
                    .ToListAsync(ct);

                return (count, pageItems);
            });
            scope.Complete();

            totalOrders = queryResult.count;
            invoices = queryResult.pageItems;
        }

        var orders = invoices.Select(inv =>
        {
            var payStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments ?? [],
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode,
                StoreCurrencyCode = inv.StoreCurrencyCode
            });

            var orderList = inv.Orders ?? [];
            var itemCount = orderList
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard)
                .Sum(li => Math.Max(0, li.Quantity));

            var decimals = currencyService.GetDecimalPlaces(inv.CurrencyCode);

            return new CustomerOrderListItemDto
            {
                Id = inv.Id,
                InvoiceNumber = inv.InvoiceNumber,
                DateCreated = inv.DateCreated,
                Total = inv.Total,
                FormattedTotal = currencyService.FormatWithSymbol(inv.Total, inv.CurrencySymbol, decimals),
                CurrencyCode = inv.CurrencyCode,
                CurrencySymbol = inv.CurrencySymbol,
                PaymentStatus = payStatus.StatusDisplay,
                FulfillmentStatus = ResolveFulfillmentSummary(orderList),
                IsCancelled = inv.IsCancelled,
                ItemCount = itemCount
            };
        }).ToList();

        return new CustomerOrderHistoryDto
        {
            Orders = orders,
            TotalOrders = totalOrders,
            Page = safePage,
            PageSize = safePageSize
        };
    }

    public async Task<CustomerOrderDetailDto?> GetOrderDetailAsync(
        Guid customerId,
        Guid invoiceId,
        CancellationToken ct = default)
    {
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Payments)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.Shipments)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && i.CustomerId == customerId && !i.IsDeleted, ct));
            scope.Complete();
        }

        if (invoice == null || (orderVisibilityService != null && await orderVisibilityService.IsHiddenAsync(invoice, ct)))
        {
            return null;
        }

        var payStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        var orders = invoice.Orders ?? [];
        var decimals = currencyService.GetDecimalPlaces(invoice.CurrencyCode);
        var prices = ShownLinePrices.For(invoice, currencyService);
        var charges = ShownInvoiceCharges.For(invoice, prices, currencyService);
        var shippingTotal = charges.Shipping;
        var lineItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .Select(li =>
            {
                var unitPrice = prices.UnitPrice(li);
                var lineTotal = currencyService.Round(prices.LineTotal(li), invoice.CurrencyCode);
                string? imageUrl = null;
                if (li.ExtendedData != null && li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ImageUrl, out var rawImg))
                {
                    imageUrl = rawImg.UnwrapJsonElement()?.ToString();
                }

                return new CustomerOrderLineItemDto
                {
                    Id = li.Id,
                    ProductId = li.ProductId,
                    Name = li.Name ?? li.Sku ?? "Item",
                    Sku = li.Sku,
                    Quantity = li.Quantity,
                    UnitPrice = unitPrice,
                    Total = lineTotal,
                    FormattedUnitPrice = currencyService.FormatWithSymbol(unitPrice, invoice.CurrencySymbol, decimals),
                    FormattedTotal = currencyService.FormatWithSymbol(lineTotal, invoice.CurrencySymbol, decimals),
                    ImageUrl = imageUrl
                };
            })
            .ToList();

        var shipments = orders
            .SelectMany(o => o.Shipments ?? [])
            .OrderByDescending(s => s.ShippedDate ?? s.DateCreated)
            .Select(s => new CustomerShipmentDto
            {
                Id = s.Id,
                TrackingNumber = s.TrackingNumber,
                Carrier = s.Carrier,
                TrackingUrl = s.TrackingUrl,
                Status = s.Status.ToString(),
                DateShipped = s.ShippedDate,
                Items = (s.LineItems ?? [])
                    .Select(li => $"{li.Name ?? li.Sku} x {li.Quantity}")
                    .ToList()
            })
            .ToList();

        var paymentFee = charges.PaymentFee;
        var selfServiceReturnsEnabled = true;
        if (storeSettingsService != null)
        {
            var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            selfServiceReturnsEnabled = runtimeSettings.Returns?.EnableCustomerSelfServiceReturns ?? true;
        }

        var canRequestReturn =
            selfServiceReturnsEnabled &&
            !invoice.IsCancelled &&
            payStatus.TotalPaid > 0m &&
            payStatus.Status != InvoicePaymentStatus.ChargedBack &&
            payStatus.Status != InvoicePaymentStatus.Refunded;

        return new CustomerOrderDetailDto
        {
            Id = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            DateCreated = invoice.DateCreated,
            BillingAddress = MapAddressDto(invoice.BillingAddress),
            ShippingAddress = MapAddressDto(invoice.ShippingAddress),
            LineItems = lineItems,
            SubTotal = prices.SubTotal,
            Discount = prices.Discount,
            Shipping = shippingTotal,
            PaymentFee = paymentFee,
            Tax = invoice.Tax,
            PricesIncludeTax = invoice.PricesIncludeTax,
            AdjustmentsAfterTax = charges.AdjustmentsAfterTax,
            Total = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            FormattedSubTotal = currencyService.FormatWithSymbol(prices.SubTotal, invoice.CurrencySymbol, decimals),
            FormattedDiscount = currencyService.FormatWithSymbol(prices.Discount, invoice.CurrencySymbol, decimals),
            FormattedShipping = currencyService.FormatWithSymbol(shippingTotal, invoice.CurrencySymbol, decimals),
            FormattedPaymentFee = currencyService.FormatWithSymbol(paymentFee, invoice.CurrencySymbol, decimals),
            FormattedTax = currencyService.FormatWithSymbol(invoice.Tax, invoice.CurrencySymbol, decimals),
            FormattedAdjustmentsAfterTax = currencyService.FormatWithSymbol(charges.AdjustmentsAfterTax, invoice.CurrencySymbol, decimals),
            FormattedTotal = currencyService.FormatWithSymbol(invoice.Total, invoice.CurrencySymbol, decimals),
            PaymentStatus = payStatus.StatusDisplay,
            FulfillmentStatus = ResolveFulfillmentSummary(orders),
            IsCancelled = invoice.IsCancelled,
            SelfServiceReturnsEnabled = selfServiceReturnsEnabled,
            CanRequestReturn = canRequestReturn,
            Shipments = shipments
        };
    }

    public async Task<CustomerReorderResultDto> ReorderAsync(
        Guid customerId,
        Guid invoiceId,
        CancellationToken ct = default)
    {
        try
        {
            return await ReorderOnceAsync(customerId, invoiceId, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The basket was changed or paid meanwhile: use what is there now, or a new one
            return await ReorderOnceAsync(customerId, invoiceId, ct);
        }
    }

    private async Task<CustomerReorderResultDto> ReorderOnceAsync(Guid customerId, Guid invoiceId, CancellationToken ct)
    {
        if (checkoutService == null || productService == null)
        {
            return new CustomerReorderResultDto
            {
                Success = false,
                Message = "Reorder is currently unavailable."
            };
        }

        var detail = await GetOrderDetailAsync(customerId, invoiceId, ct);
        if (detail == null)
        {
            return new CustomerReorderResultDto
            {
                Success = false,
                Message = "Order not found."
            };
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = customerId }, ct);
        if (QuotedBasket.IsQuote(basket))
        {
            return new CustomerReorderResultDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Clear the basket before reordering."
            };
        }

        var shopperLocation = storefrontContext == null ? null : await storefrontContext.GetShippingLocationAsync(ct);
        if (basket == null)
        {
            var (currencyCode, currencySymbol) = await ResolveShopperCurrencyAsync(ct);
            basket = checkoutService.CreateBasket(currencyCode, currencySymbol, customerId);
            basket.ShippingAddress.CountryCode = shopperLocation?.CountryCode;
            basket.ShippingAddress.CountyState.RegionCode = shopperLocation?.RegionCode;
        }

        var countryCode = basket.ShippingAddress?.CountryCode is { Length: > 0 } basketCountry
            ? basketCountry
            : shopperLocation?.CountryCode ?? Constants.FallbackCountryCode;

        var added = 0;
        var unavailable = new List<string>();
        var productItems = detail.LineItems.Where(li => li.ProductId.HasValue && li.Quantity > 0).ToList();
        var productIds = productItems.Select(li => li.ProductId!.Value).Distinct().ToList();
        var products = productIds.Count > 0
            ? (await productService.GetVariantsByIds(productIds, ct)).ToDictionary(p => p.Id)
            : [];

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

        foreach (var item in productItems)
        {
            if (!products.TryGetValue(item.ProductId!.Value, out var product) ||
                !product.AvailableForPurchase ||
                !product.CanPurchase ||
                (product.ProductRoot != null && !product.ProductRoot.IsCurrentlyPublished()))
            {
                unavailable.Add(item.Name);
                continue;
            }

            if (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId))
            {
                unavailable.Add(item.Name);
                continue;
            }

            // Skip products requiring ANY mandatory non-variant option (including paid Select add-ons)
            // that cannot be reconstructed and validated during a blind reorder.
            var hasRequiredAddons = product.ProductRoot?.ProductOptions?
                .Any(o => !o.IsVariant && o.IsRequired) == true;
            if (hasRequiredAddons)
            {
                unavailable.Add(item.Name);
                continue;
            }

            if (sellingPlanService != null)
            {
                var spResolution = await sellingPlanService.ResolveSellingPlanForProductAsync(
                    product.ProductRootId,
                    sellingPlanId: null,
                    preloadedProductRoot: product.ProductRoot,
                    ct);
                if (!spResolution.IsValid)
                {
                    unavailable.Add(item.Name);
                    continue;
                }
            }

            var errorsBefore = basket.Errors.Count;
            var qtyBefore = basket.LineItems
                .Where(li => li.ProductId == product.Id)
                .Sum(li => li.Quantity);

            var lineItem = checkoutService.CreateLineItem(product, item.Quantity);
            await checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);

            var qtyAfter = basket.LineItems
                .Where(li => li.ProductId == product.Id)
                .Sum(li => li.Quantity);

            if (basket.Errors.Count > errorsBefore || qtyAfter <= qtyBefore)
            {
                if (basket.Errors.Count > errorsBefore)
                {
                    basket.Errors.RemoveRange(errorsBefore, basket.Errors.Count - errorsBefore);
                }

                unavailable.Add(item.Name);
                continue;
            }

            added++;
        }

        if (added > 0)
        {
            await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        }

        return new CustomerReorderResultDto
        {
            Success = added > 0,
            BasketId = added > 0 ? basket.Id : null,
            AddedItemCount = added,
            UnavailableItems = unavailable,
            Message = added > 0
                ? unavailable.Count > 0
                    ? $"Added {added} item(s) to your basket. {unavailable.Count} item(s) are no longer available."
                    : $"Added {added} item(s) to your basket."
                : "None of the items from this order are currently available to reorder."
        };
    }

    public async Task<List<CustomerGiftCardSummaryDto>> GetGiftCardsAsync(
        Guid customerId,
        string customerEmail,
        CancellationToken ct = default)
    {
        if (giftCardService == null)
        {
            return [];
        }

        var cards = await giftCardService.GetGiftCardsForCustomerAsync(customerId, customerEmail, ct);
        return cards.Select(c =>
        {
            var currencyInfo = currencyService.GetCurrency(c.CurrencyCode);
            return new CustomerGiftCardSummaryDto
            {
                Id = c.Id,
                MaskedCode = giftCardService.MaskCode(c.Code),
                InitialBalance = c.InitialBalance,
                CurrentBalance = c.CurrentBalance,
                CurrencyCode = c.CurrencyCode,
                FormattedBalance = currencyService.FormatWithSymbol(c.CurrentBalance, currencyInfo.Symbol, currencyInfo.DecimalPlaces),
                Status = c.Status.GetStatusLabel(),
                ExpirationDate = c.ExpirationDate,
                CardType = c.CardType,
                CardTypeLabel = c.CardType switch
                {
                    GiftCards.Models.GiftCardType.StoreCredit => "Store Credit",
                    GiftCards.Models.GiftCardType.Physical => "Physical",
                    _ => "Digital"
                },
                IsReloadable = c.IsReloadable,
                HasPin = !string.IsNullOrWhiteSpace(c.PinHash),
                EligibleForOneClickCheckout = c.CardType == GiftCards.Models.GiftCardType.StoreCredit &&
                    c.Status == GiftCards.Models.GiftCardStatus.Active &&
                    c.CurrentBalance > 0m &&
                    string.IsNullOrWhiteSpace(c.PinHash) &&
                    (!c.ExpirationDate.HasValue || c.ExpirationDate.Value > DateTime.UtcNow)
            };
        }).ToList();
    }

    /// <summary>The currency the shopper sees in the storefront.</summary>
    private async Task<(string Code, string Symbol)> ResolveShopperCurrencyAsync(CancellationToken ct)
    {
        var shown = storefrontContext == null ? null : await storefrontContext.GetCurrencyAsync(ct);
        return shown == null ? await ResolveStoreCurrencyAsync(ct) : (shown.CurrencyCode, shown.CurrencySymbol);
    }

    private async Task<List<Guid>> GetHiddenInvoiceIdsAsync(Guid customerId, CancellationToken ct) =>
        orderVisibilityService == null ? [] : [.. await orderVisibilityService.GetHiddenInvoiceIdsAsync(customerId, ct)];

    private async Task<(string Code, string Symbol)> ResolveStoreCurrencyAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return (runtime.Merchello.StoreCurrencyCode, runtime.Merchello.CurrencySymbol);
            }
        }

        return (settings.Value.StoreCurrencyCode, settings.Value.CurrencySymbol);
    }

    private static string ResolveFulfillmentSummary(ICollection<Order> orders)
    {
        if (orders.Count == 0)
        {
            return "Unfulfilled";
        }

        if (orders.All(o => o.Status == OrderStatus.Completed))
        {
            return "Completed";
        }

        if (orders.All(o => o.Status == OrderStatus.Cancelled))
        {
            return "Cancelled";
        }

        if (orders.All(o => o.Status is OrderStatus.Shipped or OrderStatus.Completed))
        {
            return "Shipped";
        }

        if (orders.Any(o => o.Status is OrderStatus.PartiallyShipped or OrderStatus.Shipped or OrderStatus.Completed))
        {
            return "Partially Shipped";
        }

        if (orders.Any(o => o.Status == OrderStatus.Processing))
        {
            return "Processing";
        }

        return "Pending";
    }

    private static AddressDto? MapAddressDto(Address? address)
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
}
