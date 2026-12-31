using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A store in pounds that makes quotes. Its tax is 20% in Great Britain, 5% in Northern Ireland, 19% in Germany and
/// nothing in Norway.
/// </summary>
internal sealed class QuoteStore : IDisposable
{
    /// <summary>A payment method that can have a fee.</summary>
    public const string PaymentMethod = "cards";

    private readonly ServiceTestFixture _fixture;
    private readonly (bool Prices, bool Shipping, string? Home, string? Country, string Currency) _original;
    private Guid _shippingOptionId;

    public QuoteStore(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetMocks();
        _fixture.MockHttpContext.HttpContext!.Items.Clear();
        Settings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _original = (Settings.PricesIncludeTax, Settings.ShippingPricesIncludeTax, Settings.HomeTaxCountryCode, Settings.DefaultShippingCountry, Settings.StoreCurrencyCode);
        Settings.StoreCurrencyCode = "GBP";
        Settings.HomeTaxCountryCode = "GB";
        Settings.DefaultShippingCountry = "GB";
        SetShippingTax("GB", ShippingTaxConfigurationResult.FixedRate(20m));
        SetShippingTax("DE", ShippingTaxConfigurationResult.FixedRate(19m));
        SetShippingTax("NO", ShippingTaxConfigurationResult.NotTaxed());
        _fixture.SetExchangeRate("EUR", "GBP", 0.8547m);
    }

    public MerchelloSettings Settings { get; }

    public Guid ProductId { get; private set; }

    public Guid WarehouseId { get; private set; }

    /// <summary>A delivery option that costs more than a quote charges, and that no quote has chosen.</summary>
    public Guid ExpressId { get; private set; }

    public Guid TaxGroupId { get; private set; }

    /// <summary>A tax group of 5% everywhere.</summary>
    public Guid ReducedTaxGroupId { get; private set; }

    public void Dispose()
    {
        (Settings.PricesIncludeTax, Settings.ShippingPricesIncludeTax, Settings.HomeTaxCountryCode, Settings.DefaultShippingCountry, Settings.StoreCurrencyCode) =
            _original;
        _fixture.ResetMocks();
    }

    /// <param name="pricesIncludeTax">Whether the store's prices include tax.</param>
    /// <param name="shippingIncludesTax">Whether its delivery charges include tax.</param>
    /// <param name="currency">The currency of the quote.</param>
    /// <param name="tax">"shop rate", "typed rate" (7.5%) or "exempt".</param>
    /// <param name="delivery">Where the quote is for, or Great Britain.</param>
    /// <param name="billing">The billing address, or the delivery address.</param>
    /// <param name="change">Changes the quote before it is saved.</param>
    public async Task<DraftOrder> CreateQuoteAsync(
        bool pricesIncludeTax,
        bool shippingIncludesTax,
        string currency,
        string tax,
        AddressDto? delivery = null,
        AddressDto? billing = null,
        Action<CreateDraftOrderDto>? change = null)
    {
        Settings.PricesIncludeTax = pricesIncludeTax;
        Settings.ShippingPricesIncludeTax = shippingIncludesTax;
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Quotes", "GB");
        foreach (var country in new[] { "GB", "DE", "NO", "US" })
        {
            data.AddServiceRegion(warehouse, country);
        }

        var shippingOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        ExpressId = data.CreateShippingOption("Express", warehouse, fixedCost: 25m).Id;
        var taxGroup = data.CreateTaxGroup("VAT", 20m);
        ReducedTaxGroupId = data.CreateTaxGroup("Reduced", 5m).Id;
        var root = data.CreateProductRoot("Machine", taxGroup);
        var product = data.CreateProduct("Machine", root, price: 1500m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 5000);
        await data.SaveChangesAsync();
        (ProductId, WarehouseId, TaxGroupId, _shippingOptionId) = (product.Id, warehouse.Id, taxGroup.Id, shippingOption.Id);
        await using (var db = _fixture.CreateDbContext())
        {
            db.Set<TaxGroupRate>().AddRange(
                new TaxGroupRate { TaxGroupId = TaxGroupId, CountryCode = "DE", TaxPercentage = 19m },
                new TaxGroupRate { TaxGroupId = TaxGroupId, CountryCode = "NO", TaxPercentage = 0m },
                new TaxGroupRate { TaxGroupId = TaxGroupId, CountryCode = "GB", RegionCode = "NIR", TaxPercentage = 5m });
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var dto = new CreateDraftOrderDto
        {
            CustomerEmail = "buyer@example.com",
            CurrencyCode = currency,
            TaxExempt = tax == "exempt",
            BillingAddress = billing ?? delivery ?? Address("GB"),
            ShippingAddress = delivery ?? Address("GB"),
            ShippingSameAsBilling = false,
            SelectedShippingOptionId = _shippingOptionId,
            ShippingAmount = 13.37m,
            DiscountAmount = 33.33m,
            LineItems =
            [
                Line("Machine", 3, 333.33m, LineItemType.Product),
                Line("Stand", 7, 19.99m, LineItemType.Custom)
            ]
        };
        change?.Invoke(dto);
        var created = await drafts.CreateAsync(dto);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return (await drafts.GetByIdAsync(created.ResultObject!.Id))!;

        CreateDraftOrderLineItemDto Line(string name, int quantity, decimal price, LineItemType type) => new()
        {
            ProductId = type == LineItemType.Product ? ProductId : null,
            WarehouseId = WarehouseId,
            Sku = name.ToUpperInvariant(),
            Name = name,
            Quantity = quantity,
            UnitPrice = price,
            IsTaxable = true,
            TaxGroupId = TaxGroupId,
            TaxRate = tax == "typed rate" ? 7.5m : null,
            IsManualTaxRateOverride = tax == "typed rate",
            LineItemType = type
        };
    }

    /// <summary>Opens the payment link, and returns the basket it made.</summary>
    public Task<Basket> OpenLinkAsync(DraftOrder draft) => OpenLinkAsync(_fixture, draft);

    /// <summary>Opens the payment link of a quote in any store, and returns the basket it made.</summary>
    public static async Task<Basket> OpenLinkAsync(ServiceTestFixture fixture, DraftOrder draft)
    {
        fixture.MockHttpContext.HttpContext!.Items.Clear();
        var drafts = fixture.GetService<IDraftOrderService>();
        var checkout = fixture.GetService<ICheckoutService>();
        var link = await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters { DraftOrderId = draft.Id, BaseOriginUrl = "https://shop.test" });
        link.Success.ShouldBeTrue();
        var controller = new DraftOrderCheckoutController(
            drafts,
            checkout,
            fixture.GetService<ICheckoutSessionService>(),
            fixture.GetService<LineItemFactory>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>(),
            storeSettingsService: fixture.GetService<IMerchelloStoreSettingsService>(),
            exchangeRateCache: fixture.GetService<IExchangeRateCache>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var opened = (await controller.StartDraftCheckout(link.ResultObject!.Token)).ShouldBeOfType<OkObjectResult>();
        var basketId = (Guid)opened.Value!.GetType().GetProperty("basketId")!.GetValue(opened.Value)!;
        fixture.DbContext.ChangeTracker.Clear();
        return (await checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }))!;
    }

    /// <summary>Sends the order somewhere else, and works out what that costs.</summary>
    public Task MoveAsync(Basket basket, AddressDto address, string? paymentMethod = null, IServiceProvider? services = null)
    {
        basket.ShippingAddress = Model(address);
        basket.BillingAddress = Model(address);
        return Get<ICheckoutService>(services).CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket, CountryCode = address.CountryCode, RegionCode = address.RegionCode,
            SelectedPaymentProviderAlias = paymentMethod, SelectedPaymentMethodAlias = paymentMethod
        });
    }

    public async Task<Invoice> PlaceOrderAsync(Basket basket, string? paymentMethod = null, string? purchaseOrder = null)
    {
        var created = await TryPlaceOrderAsync(basket, paymentMethod, purchaseOrder: purchaseOrder);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        return created.ResultObject!;
    }

    public async Task<CrudResult<Invoice>> TryPlaceOrderAsync(
        Basket basket, string? paymentMethod = null, IServiceProvider? services = null, IInvoiceService? invoices = null,
        Guid? shippingOptionId = null, string? purchaseOrder = null)
    {
        var session = new CheckoutSession
        {
            BasketId = basket.Id, BillingAddress = basket.BillingAddress, ShippingAddress = basket.ShippingAddress,
            SelectedPaymentProviderAlias = paymentMethod, SelectedPaymentMethodAlias = paymentMethod
        };
        var groups = await Get<ICheckoutService>(services).GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket, Session = session });
        session.SelectedShippingOptions = groups.Groups.ToDictionary(x => x.GroupId, _ => SelectionKeyExtensions.ForShippingOption(shippingOptionId ?? _shippingOptionId));
        return await (invoices ?? Get<IInvoiceService>(services)).CreateOrderFromBasketAsync(basket, session, suppressNotifications: true, purchaseOrder: purchaseOrder);
    }

    public void SetPaymentFee(PaymentFeeType type, decimal amount)
    {
        var setting = new PaymentProviderSetting { ProviderAlias = PaymentMethod, DisplayName = "Cards", IsEnabled = true };
        setting.SetMethodSettings(
        [
            new PaymentMethodSetting { MethodAlias = PaymentMethod, IsEnabled = true, FeeType = type, FeeAmount = amount, FeeTaxGroupId = TaxGroupId }
        ]);
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(PaymentMethod, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting));
    }

    /// <summary>Changes every tax rate of the shop.</summary>
    public async Task ChangeShopTaxAsync(decimal rate, ShippingTaxConfigurationResult shippingTax)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.TaxGroups.SingleAsync(x => x.Id == TaxGroupId)).TaxPercentage = rate;
        foreach (var regional in await db.Set<TaxGroupRate>().Where(x => x.TaxGroupId == TaxGroupId).ToListAsync())
        {
            regional.TaxPercentage = rate;
        }

        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        SetShippingTax("GB", shippingTax);
    }

    public static AddressDto Address(string country, string region = "", string street = "1 High Street") => new()
    {
        Name = "Test Buyer", AddressOne = street, TownCity = "Town", PostalCode = "AB1 2CD", Email = "buyer@example.com",
        CountryCode = country, RegionCode = region.Length > 0 ? region : null
    };

    private void SetShippingTax(string country, ShippingTaxConfigurationResult configuration) =>
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(country, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(configuration);

    private T Get<T>(IServiceProvider? services) where T : notnull =>
        services == null ? _fixture.GetService<T>() : services.GetRequiredService<T>();

    private static Address Model(AddressDto address) => new()
    {
        Name = address.Name, AddressOne = address.AddressOne, TownCity = address.TownCity, PostalCode = address.PostalCode,
        Email = address.Email, CountryCode = address.CountryCode, CountyState = new CountyState { RegionCode = address.RegionCode }
    };
}
