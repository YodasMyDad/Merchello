using System.Collections.Concurrent;
using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// The store charges what the shipping provider asked for a delivery date, also when the provider fails later on.
/// </summary>
[Collection("Integration Tests")]
public class ProviderDeliveryDateTests : IClassFixture<ServiceTestFixture>
{
    private const string UnknownDateMessage = "We could not check the delivery date just now";
    private static readonly DateTime Date = DateTime.UtcNow.Date.AddDays(10);

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly ICheckoutSessionService _sessions;
    private readonly IInvoiceService _invoices;
    private readonly Mock<IShippingProvider> _provider = new();
    private readonly List<string> _currencies = [];

    public ProviderDeliveryDateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _checkout = fixture.GetService<ICheckoutService>();
        _sessions = fixture.GetService<ICheckoutSessionService>();
        _invoices = fixture.GetService<IInvoiceService>();

        _provider.Setup(p => p.Metadata).Returns(new ShippingProviderMetadata { Key = "courier", DisplayName = "Courier" });
        ProviderAnswers(15m);
        var registered = new RegisteredShippingProvider(
            _provider.Object, new ShippingProviderConfiguration { ProviderKey = "courier", IsEnabled = true });
        var providers = Mock.Get(fixture.GetService<IShippingProviderManager>());
        providers.Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([registered]);
        providers
            .Setup(m => m.GetProviderAsync("courier", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderFailsWhenTheOrderIsPlaced_ChargesTheSurchargeTheShopperSaw(bool alreadyFailsOnAvailability)
    {
        var (basket, session, groupId) = await StartCheckoutAsync();
        var saved = await SelectAsync(basket, session, groupId);
        saved.Messages.ShouldBeEmpty();
        saved.ResultObject!.Shipping.ShouldBe(20m);

        ProviderFails(alreadyFailsOnAvailability);
        var order = await PlaceOrderAsync(basket.Id);

        order.Success.ShouldBeTrue(string.Join("; ", order.Messages.Select(m => m.Message)));
        var stored = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync();
        stored.ShippingCost.ShouldBe(20m);
        stored.DeliveryDateSurcharge.ShouldBe(15m);
        stored.RequestedDeliveryDate.ShouldBe(Date);
    }

    [Fact]
    public async Task ProviderFailsWhenTheOrderIsPlaced_NothingWasAcceptedBefore_CreatesNoOrder()
    {
        var (basket, session, groupId) = await StartCheckoutAsync();
        await SelectAsync(basket, session, groupId);
        var current = await _sessions.GetSessionAsync(basket.Id);
        foreach (var (id, quoted) in current.QuotedShippingCosts.ToList())
        {
            current.QuotedShippingCosts[id] = quoted with { DeliveryDate = Date.AddDays(1) };
        }

        ProviderFails();
        var order = await _invoices.CreateOrderFromBasketAsync(await GetBasketAsync(basket.Id), current);

        order.Success.ShouldBeFalse();
        order.Messages.ShouldContain(m => m.Message!.StartsWith(UnknownDateMessage));
        (await _fixture.DbContext.Invoices.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ProviderFailsWhenTheShopperChooses_DateIsNotAccepted()
    {
        var (basket, session, groupId) = await StartCheckoutAsync();
        ProviderFails();

        var saved = await SelectAsync(basket, session, groupId);

        saved.Messages.ShouldContain(m =>
            m.ResultMessageType == ResultMessageType.Error && m.Message!.StartsWith(UnknownDateMessage));
        (await _sessions.GetSessionAsync(basket.Id)).SelectedDeliveryDates.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProviderSaysTheDateIsGone_TheEarlierYesDoesNotCount()
    {
        var (basket, session, groupId) = await StartCheckoutAsync();
        await SelectAsync(basket, session, groupId);
        _provider
            .Setup(p => p.ValidateDeliveryDateAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var order = await PlaceOrderAsync(basket.Id);

        order.Success.ShouldBeFalse();
        order.Messages.ShouldContain(m => m.Message!.Contains("no longer available"));
    }

    [Fact]
    public async Task ProviderChangesItsPrice_TheNewPriceIsCharged()
    {
        var (basket, session, groupId) = await StartCheckoutAsync();
        await SelectAsync(basket, session, groupId);
        ProviderAnswers(12m);

        (await PlaceOrderAsync(basket.Id)).Success.ShouldBeTrue();

        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).ShippingCost.ShouldBe(17m);
    }

    [Fact]
    public async Task ShopperPaysInAnotherCurrency_ProviderIsAskedInTheStoreCurrency()
    {
        var (basket, session, groupId) = await StartCheckoutAsync("EUR");
        _currencies.Clear();

        (await SelectAsync(basket, session, groupId)).Messages.ShouldBeEmpty();

        _currencies.ShouldNotBeEmpty();
        _currencies.ShouldAllBe(c => c == "USD");
    }

    [Fact]
    public async Task ShopperLeavesDuringTheCheck_IsNotTakenForAFailingProvider()
    {
        using var shopper = new CancellationTokenSource();
        ProviderWaits(() => shopper.Cancel());
        var log = new ConcurrentQueue<string>();

        await Should.ThrowAsync<OperationCanceledException>(() => AskAsync(new MerchelloSettings(), log, shopper.Token));

        log.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProviderDoesNotAnswerInTime_TheLogNamesTheSetting()
    {
        ProviderWaits(() => { });
        var log = new ConcurrentQueue<string>();

        var answer = await AskAsync(new MerchelloSettings { CarrierQuoteTimeoutSeconds = 1 }, log, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        answer.ShouldBe(ProviderDeliveryDateAnswer.Unknown);
        log.ShouldHaveSingleItem().ShouldContain("Merchello:CarrierQuoteTimeoutSeconds (1 seconds)");
    }

    [Fact]
    public void QuotedShippingCost_KeepsTheDeliveryDateInTheSession()
    {
        var quoted = new QuotedShippingCost(5m, DateTime.UtcNow, "so:1", "basket") { DeliveryDate = Date, DeliveryDateSurcharge = 15m };

        JsonSerializer.Deserialize<QuotedShippingCost>(JsonSerializer.Serialize(quoted)).ShouldBe(quoted);
    }

    private void ProviderWaits(Action onAsked) =>
        _provider
            .Setup(p => p.ValidateDeliveryDateAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(async (ShippingQuoteRequest _, ShippingServiceLevel _, DateTime _, CancellationToken ct) =>
            {
                onAsked();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return true;
            });

    private Task<ProviderDeliveryDateAnswer> AskAsync(
        MerchelloSettings settings, ConcurrentQueue<string> log, CancellationToken cancellationToken) =>
        ProviderDeliveryDateCheck.AskAsync(
            _fixture.GetService<IShippingProviderManager>(),
            new ProviderDeliveryDateQuestion
            {
                Basket = new Basket(),
                Session = new CheckoutSession(),
                GroupId = Guid.NewGuid(),
                Option = new ShippingOptionInfo { ProviderKey = "courier" },
                Date = Date,
                StoreCurrencyCode = "USD",
                BasketFingerprint = "basket"
            },
            settings,
            new RecordingWarningLogger<ProviderDeliveryDateTests>(log),
            cancellationToken);

    private void ProviderAnswers(decimal surcharge)
    {
        _provider
            .Setup(p => p.ValidateDeliveryDateAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ShippingQuoteRequest request, ShippingServiceLevel level, DateTime _, CancellationToken _) =>
            {
                _currencies.Add(request.CurrencyCode!);
                _currencies.Add(level.CurrencyCode);
                return true;
            });
        _provider
            .Setup(p => p.CalculateDeliveryDateSurchargeAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(surcharge);
    }

    private void ProviderFails(bool alreadyOnAvailability = true)
    {
        if (alreadyOnAvailability)
        {
            _provider
                .Setup(p => p.ValidateDeliveryDateAsync(
                    It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("down"));
        }

        _provider
            .Setup(p => p.CalculateDeliveryDateSurchargeAsync(
                It.IsAny<ShippingQuoteRequest>(), It.IsAny<ShippingServiceLevel>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
    }

    private async Task<(Basket Basket, CheckoutSession Session, Guid GroupId)> StartCheckoutAsync(string currency = "GBP")
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var option = builder.CreateShippingOption("Courier", warehouse, fixedCost: 5m);
        option.SetShippingCosts([new ShippingCost { ShippingOptionId = option.Id, CountryCode = "GB", Cost = 5m }]);
        option.ProviderKey = "courier";
        option.AllowsDeliveryDateSelection = true;
        var root = builder.CreateProductRoot("Cake", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Cake", root, price: 30m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        await builder.SaveChangesAsync();

        var basket = builder.CreateBasket(currencyCode: currency);
        var line = builder.CreateBasketLineItem(product);
        line.Id = Guid.NewGuid();
        basket.LineItems.Add(line);
        basket.SubTotal = 30m;
        var address = builder.CreateTestAddress(email: "date@example.com", countryCode: "GB");
        basket.BillingAddress = address;
        basket.ShippingAddress = address;
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        _sessions.CacheBasket(basket);
        await _sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = address,
            Shipping = address,
            SameAsBilling = true
        });
        var groups = await _fixture.GetService<IShippingService>().GetShippingOptionsForBasket(
            new GetShippingOptionsParameters { Basket = basket, ShippingAddress = address });
        return (basket, await _sessions.GetSessionAsync(basket.Id), groups.WarehouseGroups.Single().GroupId);
    }

    private async Task<CrudResult<Basket>> SelectAsync(Basket basket, CheckoutSession session, Guid groupId)
    {
        var option = await _fixture.DbContext.ShippingOptions.AsNoTracking().SingleAsync();
        return await _checkout.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = basket,
            Session = session,
            Selections = new Dictionary<Guid, string> { [groupId] = SelectionKeyExtensions.ForShippingOption(option.Id) },
            DeliveryDates = new Dictionary<Guid, DateTime> { [groupId] = Date }
        });
    }

    private async Task<CrudResult<Merchello.Core.Accounting.Models.Invoice>> PlaceOrderAsync(Guid basketId)
    {
        var result = await _invoices.CreateOrderFromBasketAsync(
            await GetBasketAsync(basketId), await _sessions.GetSessionAsync(basketId));
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<Basket> GetBasketAsync(Guid basketId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Baskets.AsNoTracking().SingleAsync(b => b.Id == basketId);
    }
}
