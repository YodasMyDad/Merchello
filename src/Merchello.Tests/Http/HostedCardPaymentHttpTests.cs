using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A card whose fields are on the page: /pay opens the form once, /payment-session/check runs right before the charge, and
/// the first press pays as long as nothing changed. Every request goes to the endpoint that the page uses.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class HostedCardPaymentHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string ForeignCountry = "SE";
    private const string ForeignCurrency = "SEK";
    private static readonly object Method = new { providerAlias = HostedCardPaymentProvider.Alias, methodAlias = HostedCardPaymentProvider.Method };

    private readonly QuoteShop _requests = new(site);
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly List<Guid> _discountIds = [];
    private Product _lamp = null!;
    private Product _mug = null!;
    private ExchangeRateSnapshot? _ratesBefore;
    private Guid _paymentSettingId;
    private string _storeCurrency = null!;

    public async Task InitializeAsync()
    {
        AssemblyManager.AddAssembly(typeof(HostedCardPaymentProvider).Assembly);
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse($"Cards {_id}");
            data.AddServiceRegion(warehouse, "GB");
            data.AddServiceRegion(warehouse, ForeignCountry);
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5.15m);
            data.CreateShippingOption("Courier", warehouse, fixedCost: 12.35m);
            var taxGroup = data.CreateTaxGroup($"VAT {_id}", 20m);
            _lamp = CreateProduct("Lamp", 39.99m);
            _mug = CreateProduct("Mug", 7.45m);

            Product CreateProduct(string name, decimal price)
            {
                var root = data.CreateProductRoot($"{name} {_id}", taxGroup);
                var product = data.CreateProduct($"{name} {_id}", root, price: price);
                product.Sku = $"{name}-{_id}".ToUpperInvariant();
                data.AddWarehouseToProductRoot(root, warehouse);
                data.CreateProductWarehouse(product, warehouse, stock: 500);
                return product;
            }
        });
        await _requests.UseAsync<ICacheService, bool>(async cache =>
        {
            await cache.RemoveByTagAsync(Constants.CacheTags.Locations); // Seeding does not tell the site about new delivery countries
            return true;
        });
        _storeCurrency = await _requests.UseAsync<IMerchelloStoreSettingsService, string>(async settings =>
            (await settings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode);
        _ratesBefore = await _requests.UseAsync<IExchangeRateCache, ExchangeRateSnapshot?>(rates => rates.GetSnapshotAsync());
        _paymentSettingId = await _requests.UseAsync<IPaymentProviderManager, Guid>(async providers =>
        {
            await providers.RefreshCacheAsync();
            var saved = await providers.SaveProviderSettingAsync(
                new PaymentProviderSetting { ProviderAlias = HostedCardPaymentProvider.Alias, DisplayName = "Test card", IsEnabled = true });
            saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(x => x.Message)));
            return saved.ResultObject!.Id;
        });
    }

    /// <summary>Takes away what other tests would notice.</summary>
    public async Task DisposeAsync()
    {
        await SetPricesIncludeTaxAsync(false);
        await _requests.RestoreRatesAsync(_ratesBefore);
        await _requests.UseAsync<IDiscountService, bool>(async discounts =>
        {
            foreach (var id in _discountIds)
            {
                await discounts.DeactivateAsync(id);
            }

            return true;
        });
        await _requests.UseAsync<IPaymentProviderManager, bool>(async providers => (await providers.DeleteProviderSettingAsync(_paymentSettingId)).Success);
    }

    public static TheoryData<string, string> Orders()
    {
        var orders = new TheoryData<string, string>();
        foreach (var shop in new[] { "prices without tax", "prices with tax", "foreign currency", "exempt buyer" })
        {
            foreach (var discount in new[]
                     {
                         "none", "percentage code", "fixed code", "automatic", "item code", "automatic item", "free delivery", "buy 2 get 1", "two discounts", "code and gift card"
                     })
            {
                orders.Add(shop, discount);
            }
        }

        return orders;
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task UnchangedOrder_IsChargedAtTheFirstPress(string shop, string discount)
    {
        using var browser = await OpenShopAsync(shop);
        var codes = await CreateDiscountsAsync(discount, shop == "foreign currency" ? ForeignCurrency : _storeCurrency);
        await FillCheckoutAsync(browser, shop == "foreign currency" ? ForeignCountry : "GB", codes);
        var shown = await GetShownAsync(browser);
        (shown.Discount > 0m).ShouldBe(discount != "none");
        shown.Currency.ShouldBe(shop == "foreign currency" ? ForeignCurrency : _storeCurrency);
        (shown.Tax == 0m).ShouldBe(shop == "exempt buyer");

        var form = await OpenFormAsync(browser, shown);

        (await IsCurrentAsync(browser, form, shown)).ShouldBeTrue("nothing changed after the form was opened");
        await _requests.PostOkAsync(browser, "/api/merchello/checkout/process-payment", new
        {
            invoiceId = form.InvoiceId, providerAlias = HostedCardPaymentProvider.Alias, methodAlias = HostedCardPaymentProvider.Method, paymentMethodToken = "card"
        });
        var charge = HostedCardPaymentProvider.Charges.Where(x => x.InvoiceId == form.InvoiceId).ShouldHaveSingleItem();
        charge.Amount.ShouldBe(shown.Total - (discount == "code and gift card" ? 10m : 0m));
        (await _requests.QueryAsync(db => db.Invoices.AsNoTracking().Where(x => x.Id == form.InvoiceId).Select(x => x.Total).SingleAsync())).ShouldBe(shown.Total);
    }

    /// <summary>The page saves the address and the delivery again when the shopper presses Pay, and loads its state again.</summary>
    [Theory]
    [InlineData("automatic")]
    [InlineData("two discounts")]
    [InlineData("free delivery")]
    public async Task SavingTheSameAgain_IsNoChange(string discount)
    {
        using var browser = await OpenShopAsync("prices without tax");
        await FillCheckoutAsync(browser, "GB", await CreateDiscountsAsync(discount));
        var shown = await GetShownAsync(browser);
        var form = await OpenFormAsync(browser, shown);

        await SaveAddressAsync(browser, "GB");
        await ChooseShippingAsync(browser);
        (await GetShownAsync(browser)).ShouldBe(shown);

        (await IsCurrentAsync(browser, form, shown)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("item")]
    [InlineData("discount removed")]
    [InlineData("another code for the same amount")]
    [InlineData("delivery")]
    [InlineData("postcode")]
    [InlineData("currency")]
    public async Task RealChange_NeedsANewForm(string change)
    {
        using var browser = await OpenShopAsync("prices without tax");
        var codes = await CreateDiscountsAsync("fixed code");
        await FillCheckoutAsync(browser, "GB", codes);
        var form = await OpenFormAsync(browser, await GetShownAsync(browser));
        var lines = (await _requests.GetStateAsync(browser)).GetProperty("basket");

        switch (change)
        {
            case "quantity":
                await PostAsync(browser, "storefront/basket/update", new { lineItemId = FindLine(_lamp), quantity = 4 });
                break;
            case "item":
                await PostAsync(browser, "storefront/basket/add", new { productId = _mug.Id, quantity = 1 });
                break;
            case "discount removed" or "another code for the same amount":
                (await _requests.SendAsync(browser, HttpMethod.Delete, $"/api/merchello/checkout/discount/{_discountIds[0]}")).Status
                    .ShouldBe(System.Net.HttpStatusCode.OK);
                if (change != "discount removed")
                {
                    await ApplyAsync(browser, await CreateDiscountsAsync("fixed code"));
                }

                break;
            case "delivery":
                await ChooseShippingAsync(browser, option: 1);
                break;
            case "postcode":
                await SaveAddressAsync(browser, "GB", "M1 1AE");
                break;
            case "currency":
                await PostAsync(browser, "storefront/currency", new { currencyCode = ForeignCurrency });
                break;
        }

        // Without a total, as a checkout of the shop's own from before can do: the order itself has to tell
        (await IsCurrentAsync(browser, form, shown: null)).ShouldBeFalse();

        string FindLine(Product product) => lines.GetProperty("lineItems").EnumerateArray()
            .Single(x => x.GetProperty("sku").GetString() == product.Sku).GetProperty("id").GetString()!;
    }

    /// <summary>The unpaid order of the card form is the same purchase, so it does not use up the customer's credit.</summary>
    [Fact]
    public async Task OpenedCardForm_LeavesTheCreditForAPurchaseOrder()
    {
        using var browser = await OpenShopAsync("prices without tax");
        var member = await _requests.CreateMemberAsync();
        await _requests.QueryAsync(db => db.Customers.Where(x => x.Id == member.CustomerId)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.HasAccountTerms, true).SetProperty(c => c.CreditLimit, 200m)));
        await _requests.SignInAsync(browser, member);
        await PostAsync(browser, "checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });
        var address = _requests.CreateAddress();
        address.Email = member.Email;
        await PostAsync(browser, "checkout/addresses", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
        await ChooseShippingAsync(browser);
        await PostAsync(browser, "checkout/payment-method", Method);
        var shown = await GetShownAsync(browser);
        shown.Total.ShouldBeInRange(100.01m, 200m, "one order fits in the credit and two do not");
        await OpenFormAsync(browser, shown);

        await ChooseShippingAsync(browser, option: 1);
        await _requests.ChoosePaymentMethodAsync(browser, Constants.PaymentProviders.Aliases.PurchaseOrder);
        var paid = await _requests.TryPayAsync(browser);

        paid.Status.ShouldBe(System.Net.HttpStatusCode.OK, paid.Body);
        (await _requests.GetInvoiceAsync(paid.Json)).CustomerId.ShouldBe(member.CustomerId);
    }

    private async Task<HttpClient> OpenShopAsync(string shop)
    {
        await SetPricesIncludeTaxAsync(shop == "prices with tax");
        await _requests.UseAsync<IExchangeRateCache, bool>(async rates =>
        {
            await rates.SetSnapshotAsync(new ExchangeRateSnapshot("test", _storeCurrency, new Dictionary<string, decimal> { [ForeignCurrency] = 10.4373m }, DateTime.UtcNow));
            return true;
        });
        var browser = site.CreateStorefrontClient();
        await PostAsync(browser, "storefront/shipping/country", new { countryCode = shop == "foreign currency" ? ForeignCountry : "GB" });
        await PostAsync(browser, "storefront/currency", new { currencyCode = shop == "foreign currency" ? ForeignCurrency : _storeCurrency });
        await PostAsync(browser, "storefront/basket/add", new { productId = _lamp.Id, quantity = 3 });
        await PostAsync(browser, "storefront/basket/add", new { productId = _mug.Id, quantity = 1 });
        if (shop == "exempt buyer")
        {
            var member = await _requests.CreateMemberAsync();
            await _requests.QueryAsync(db => db.Customers.Where(x => x.Id == member.CustomerId).ExecuteUpdateAsync(x => x.SetProperty(c => c.TaxExempt, true)));
            await _requests.SignInAsync(browser, member);
        }

        return browser;
    }

    private async Task FillCheckoutAsync(HttpClient browser, string country, IReadOnlyList<string> codes)
    {
        await PostAsync(browser, "checkout/initialize", new { countryCode = country, autoSelectShipping = true });
        await SaveAddressAsync(browser, country);
        await ApplyAsync(browser, codes);
        await ChooseShippingAsync(browser);
        await PostAsync(browser, "checkout/payment-method", Method);
    }

    private async Task ApplyAsync(HttpClient browser, IReadOnlyList<string> codes)
    {
        foreach (var code in codes)
        {
            var applied = await PostAsync(browser, "checkout/promo-code/apply", new { code });
            applied.GetProperty("success").GetBoolean().ShouldBeTrue(applied.ToString());
        }
    }

    private Task<JsonElement> SaveAddressAsync(HttpClient browser, string country, string postalCode = "SW1A 1AA")
    {
        var address = _requests.CreateAddress(postalCode: country == "GB" ? postalCode : "111 20");
        address.CountryCode = country;
        return PostAsync(browser, "checkout/addresses", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
    }

    private async Task ChooseShippingAsync(HttpClient browser, int option = 0)
    {
        var selections = (await _requests.GetStateAsync(browser)).GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[option].GetProperty("selectionKey").GetString()!);
        selections.ShouldNotBeEmpty("the shopper cannot choose a delivery");
        await PostAsync(browser, "checkout/shipping", new { selections });
    }

    private async Task<Shown> GetShownAsync(HttpClient browser)
    {
        var basket = (await _requests.GetStateAsync(browser)).GetProperty("basket");
        return new Shown(
            Read("displayTotal"), basket.GetProperty("displayCurrencyCode").GetString()!, Read("displayDiscount"), Read("tax"));

        decimal Read(string name) => basket.GetProperty(name).GetDecimal();
    }

    private async Task<Form> OpenFormAsync(HttpClient browser, Shown shown)
    {
        var form = await PostAsync(browser, "checkout/pay", new
        {
            providerAlias = HostedCardPaymentProvider.Alias, methodAlias = HostedCardPaymentProvider.Method,
            returnUrl = "https://localhost/checkout/return", cancelUrl = "https://localhost/checkout/cancel", acceptedTerms = true,
            orderTotalShown = shown.Total, orderCurrencyShown = shown.Currency
        });
        form.GetProperty("success").GetBoolean().ShouldBeTrue(form.ToString());
        return new Form(form.GetProperty("invoiceId").GetGuid(), form.GetProperty("sessionId").GetString()!);
    }

    private async Task<bool> IsCurrentAsync(HttpClient browser, Form form, Shown? shown) =>
        (await PostAsync(browser, "checkout/payment-session/check", new CheckPaymentSessionDto
        {
            InvoiceId = form.InvoiceId, SessionId = form.SessionId, ProviderAlias = HostedCardPaymentProvider.Alias, MethodAlias = HostedCardPaymentProvider.Method,
            OrderTotalShown = shown?.Total, OrderCurrencyShown = shown?.Currency
        })).GetProperty("isCurrent").GetBoolean();

    private Task<JsonElement> PostAsync(HttpClient browser, string url, object body) => _requests.PostOkAsync(browser, $"/api/merchello/{url}", body);

    private Task SetPricesIncludeTaxAsync(bool isIncluded) => _requests.UseAsync<IMerchelloStoreSettingsService, bool>(async settings =>
    {
        var configuration = await settings.GetStoreConfigurationAsync();
        (configuration.Store.PricesIncludeTax, configuration.Store.ShippingPricesIncludeTax) = (isIncluded, isIncluded);
        var saved = await settings.SaveStoreConfigurationAsync(configuration);
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(x => x.Message)));
        return true;
    });

    /// <returns>The codes that the shopper has to enter.</returns>
    private async Task<IReadOnlyList<string>> CreateDiscountsAsync(string discount, string? giftCardCurrency = null)
    {
        switch (discount)
        {
            case "none":
                return [];
            case "percentage code":
                return [await CreateAsync(DiscountMethod.Code, DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 7.5m)];
            case "fixed code":
                return [await CreateAsync(DiscountMethod.Code, DiscountCategory.AmountOffOrder, DiscountValueType.FixedAmount, 5m)];
            case "automatic":
                await CreateAsync(DiscountMethod.Automatic, DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 7.5m);
                return [];
            case "item code":
                return [await CreateAsync(DiscountMethod.Code, DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 15m)];
            case "automatic item":
                await CreateAsync(DiscountMethod.Automatic, DiscountCategory.AmountOffProducts, DiscountValueType.FixedAmount, 1.35m);
                return [];
            case "free delivery":
                return [await CreateAsync(DiscountMethod.Code, DiscountCategory.FreeShipping, DiscountValueType.Free, 0m)];
            case "buy 2 get 1":
                await CreateAsync(DiscountMethod.Automatic, DiscountCategory.BuyXGetY, DiscountValueType.Percentage, 100m);
                return [];
            case "two discounts":
                await CreateAsync(DiscountMethod.Automatic, DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 15m);
                return [await CreateAsync(DiscountMethod.Code, DiscountCategory.AmountOffOrder, DiscountValueType.FixedAmount, 5m)];
            case "code and gift card":
                return
                [
                    await CreateAsync(DiscountMethod.Code, DiscountCategory.AmountOffOrder, DiscountValueType.FixedAmount, 5m),
                    await _requests.CreateGiftCardAsync(10m, giftCardCurrency)
                ];
            default:
                throw new ArgumentOutOfRangeException(nameof(discount), discount, null);
        }
    }

    private Task<string> CreateAsync(DiscountMethod method, DiscountCategory category, DiscountValueType type, decimal value) => _requests.UseAsync<IDiscountService, string>(async discounts =>
    {
        var code = $"C{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var created = await discounts.CreateAsync(new CreateDiscountParameters
        {
            Name = $"{method} {category} {_id}",
            Code = method == DiscountMethod.Code ? code : null,
            Category = category,
            Method = method,
            ValueType = type,
            Value = value,
            StartsAt = DateTime.UtcNow.AddDays(-1),
            CanCombineWithOrderDiscounts = true,
            CanCombineWithProductDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            TargetRules = category == DiscountCategory.AmountOffProducts
                ? [new CreateDiscountTargetRuleParameters { TargetType = DiscountTargetType.SpecificProducts, TargetIds = [_lamp.Id] }]
                : null,
            FreeShippingConfig = category == DiscountCategory.FreeShipping ? new CreateFreeShippingParameters() : null,
            BuyXGetYConfig = category == DiscountCategory.BuyXGetY
                ? new CreateBuyXGetYParameters
                {
                    BuyTriggerValue = 2, BuyTargetType = DiscountTargetType.SpecificProducts, BuyTargetIds = [_lamp.Id],
                    GetQuantity = 1, GetTargetType = DiscountTargetType.SpecificProducts, GetTargetIds = [_mug.Id],
                    GetValueType = DiscountValueType.Percentage, GetValue = 100m
                }
                : null
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        _discountIds.Add(created.ResultObject!.Id);
        return code;
    });

    private sealed record Shown(decimal Total, string Currency, decimal Discount, decimal Tax);

    private sealed record Form(Guid InvoiceId, string SessionId);
}
