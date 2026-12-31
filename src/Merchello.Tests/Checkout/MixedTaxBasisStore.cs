using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A store with a trade price list. <see cref="ListProduct"/> (20% VAT) gets its price from the list and
/// <see cref="StoreProduct"/> (5% VAT) from the catalogue, so one basket can hold prices with and without tax.
/// Delivery is taxed at 20%. Restores the store settings when disposed.
/// </summary>
internal sealed class MixedTaxBasisStore : IDisposable
{
    public const string PercentageCode = "TENPERCENT";
    public const string FixedCode = "FIXED";
    public const string BuyXGetYCode = "BUYLISTGETSTORE";

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloSettings _settings;
    private readonly (string, bool, bool, string?, string?) _previous;

    private MixedTaxBasisStore(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _previous = (_settings.StoreCurrencyCode, _settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry);
    }

    public Product ListProduct { get; private set; } = null!;

    public Product StoreProduct { get; private set; } = null!;

    public Customer Buyer { get; private set; } = null!;

    public Customer ExemptBuyer { get; private set; } = null!;

    public Warehouse Warehouse { get; private set; } = null!;

    public ShippingOption Delivery { get; private set; } = null!;

    public Guid PriceListId { get; private set; }

    public string Currency => _settings.StoreCurrencyCode;

    /// <param name="listPricesIncludeTax">The price list's own setting. Null follows the store.</param>
    /// <param name="listCurrency">Currency of the price list. Null is the store currency.</param>
    public static async Task<MixedTaxBasisStore> CreateAsync(
        ServiceTestFixture fixture,
        string currency,
        bool storePricesIncludeTax,
        bool? listPricesIncludeTax,
        decimal listPrice,
        decimal storePrice,
        decimal fixedDiscount = 0m,
        decimal delivery = 0m,
        string? listCurrency = null)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var store = new MixedTaxBasisStore(fixture);
        try
        {
            await store.BuildAsync(currency, storePricesIncludeTax, listPricesIncludeTax, listPrice, storePrice, fixedDiscount, delivery, listCurrency ?? currency);
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public void SetShippingPricesIncludeTax(bool shippingPricesIncludeTax) => _settings.ShippingPricesIncludeTax = shippingPricesIncludeTax;

    public void SetStorePricesIncludeTax(bool pricesIncludeTax) => _settings.PricesIncludeTax = pricesIncludeTax;

    /// <summary>Puts both products in a new basket.</summary>
    public async Task<Basket> FillBasketAsync(Customer buyer, int listQuantity, int storeQuantity, string? discountCode = null, decimal delivery = 0m, string? currency = null)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket(currency ?? Currency);
        basket.CustomerId = buyer.Id;
        basket.BillingAddress = CreateAddress(buyer.Email);
        basket.ShippingAddress = CreateAddress(buyer.Email);
        if (listQuantity > 0)
        {
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(ListProduct, listQuantity), "GB");
        }

        if (storeQuantity > 0)
        {
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(StoreProduct, storeQuantity), "GB");
        }

        basket.Errors.ShouldBeEmpty();
        if (discountCode != null)
        {
            await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            var discounted = await _fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, discountCode, "GB");
            discounted.Success.ShouldBeTrue(string.Join("; ", discounted.Messages.Select(m => m.Message)));
            basket = discounted.ResultObject!;
        }

        await CalculateAsync(basket, delivery);
        return basket;
    }

    public async Task CalculateAsync(Basket basket, decimal delivery = 0m) =>
        await _fixture.GetService<ICheckoutService>().CalculateBasketAsync(
            new CalculateBasketParameters { Basket = basket, CountryCode = "GB", ShippingAmountOverride = delivery });

    public async Task SaveAsync(Basket basket)
    {
        await _fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.DbContext.ChangeTracker.Clear();
    }

    public async Task<Invoice> CheckOutAsync(Basket basket)
    {
        var created = await _fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(
            basket,
            CreateSession(basket),
            suppressNotifications: true);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return created.ResultObject!;
    }

    public CheckoutSession CreateSession(Basket basket) => new()
    {
        BasketId = basket.Id,
        BillingAddress = basket.BillingAddress,
        ShippingAddress = basket.ShippingAddress,
        SelectedShippingOptions = new Dictionary<Guid, string> { [Warehouse.Id] = $"so:{Delivery.Id}" }
    };

    public static Address CreateAddress(string? email) => new()
    {
        Name = "Trade Buyer",
        Email = email,
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        Country = "United Kingdom",
        CountryCode = "GB"
    };

    public void Dispose() =>
        (_settings.StoreCurrencyCode, _settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry) = _previous!;

    private async Task BuildAsync(
        string currency,
        bool storePricesIncludeTax,
        bool? listPricesIncludeTax,
        decimal listPrice,
        decimal storePrice,
        decimal fixedDiscount,
        decimal delivery,
        string listCurrency)
    {
        (_settings.StoreCurrencyCode, _settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry) =
            (currency, storePricesIncludeTax, false, "GB", "GB");
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        var builder = _fixture.CreateDataBuilder();
        Warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(Warehouse, "GB");
        Delivery = builder.CreateShippingOption("Standard", Warehouse, fixedCost: delivery);
        ListProduct = CreateProduct("List product", 20m, listPrice * 1.5m);
        StoreProduct = CreateProduct("Store product", 5m, storePrice);
        Buyer = builder.CreateCustomer("trade@example.com");
        ExemptBuyer = builder.CreateCustomer("exempt@example.com");
        ExemptBuyer.TaxExempt = true;
        ExemptBuyer.MemberKey = Guid.NewGuid();
        var trade = builder.CreateCustomerSegment("Trade");
        builder.AddCustomerToSegment(trade, Buyer);
        builder.AddCustomerToSegment(trade, ExemptBuyer);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var priceLists = _fixture.GetService<IPriceListService>();
        var priceList = await priceLists.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "Trade",
            Alias = "trade",
            CurrencyCode = listCurrency,
            PricesIncludeTax = listPricesIncludeTax,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = trade.Id }]
        });
        priceList.Success.ShouldBeTrue();
        PriceListId = priceList.ResultObject!.Id;
        (await priceLists.UpsertEntriesAsync(PriceListId, [new UpsertPriceListEntryDto { ProductId = ListProduct.Id, CurrencyCode = listCurrency, Price = listPrice }]))
            .Success.ShouldBeTrue();

        await CreateDiscountAsync(PercentageCode, DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10m);
        if (fixedDiscount > 0m)
        {
            await CreateDiscountAsync(FixedCode, DiscountCategory.AmountOffOrder, DiscountValueType.FixedAmount, fixedDiscount);
        }

        await CreateDiscountAsync(BuyXGetYCode, DiscountCategory.BuyXGetY, DiscountValueType.Percentage, 100m, new CreateBuyXGetYParameters
        {
            BuyTriggerType = BuyXTriggerType.MinimumQuantity,
            BuyTriggerValue = 2,
            BuyTargetType = DiscountTargetType.SpecificProducts,
            BuyTargetIds = [ListProduct.Id],
            GetQuantity = 1,
            GetTargetType = DiscountTargetType.SpecificProducts,
            GetTargetIds = [StoreProduct.Id],
            GetValueType = DiscountValueType.Percentage,
            GetValue = 100m
        });
        _fixture.DbContext.ChangeTracker.Clear();

        Product CreateProduct(string name, decimal taxRate, decimal price)
        {
            var root = builder.CreateProductRoot(name, builder.CreateTaxGroup($"VAT {taxRate}", taxRate));
            builder.AddWarehouseToProductRoot(root, Warehouse);
            var product = builder.CreateProduct(name, root, price);
            product.Sku = name.Replace(' ', '-').ToUpperInvariant();
            builder.CreateProductWarehouse(product, Warehouse, stock: 100000);
            return product;
        }
    }

    private async Task CreateDiscountAsync(string code, DiscountCategory category, DiscountValueType valueType, decimal value, CreateBuyXGetYParameters? buyXGetY = null)
    {
        var created = await _fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = code,
            Code = code,
            Category = category,
            Method = DiscountMethod.Code,
            ValueType = valueType,
            Value = value,
            BuyXGetYConfig = buyXGetY,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
    }
}
