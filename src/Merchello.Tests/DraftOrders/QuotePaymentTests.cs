using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Tests.Checkout;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The other ways to pay a quote: the card form of a gateway, a saved card, and an order that a gift card or a discount
/// pays completely. Each charges what the page showed, for the address of the buyer who pays.
/// </summary>
[Collection("Integration Tests")]
public class QuotePaymentTests : IClassFixture<ServiceTestFixture>
{
    private const string TotalChanged = "checkout.totalChangedPayAgain";

    private readonly ServiceTestFixture _fixture;
    private readonly FakeStripeApi _stripe = new();
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly SavedCardTestDriver _savedCards;
    private SavedPaymentMethod _card = null!;

    public QuotePaymentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
        _savedCards = new SavedCardTestDriver(fixture, _shopper, _stripe.CreateProviderAsync().GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData("card form", true)]
    [InlineData("saved card", true)]
    [InlineData("gift card", true)]
    [InlineData("card form", false)] // The session ended, so nobody knows what the page shows
    [InlineData("saved card", false)]
    public async Task TotalThatThePageDidNotShow_IsRefusedOnce(string way, bool isAnotherKnown)
    {
        var basket = await OpenQuoteAsync(isPageLoaded: isAnotherKnown);
        if (way == "gift card")
        {
            Mock.Get(_fixture.GetService<IStorefrontContextService>())
                .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "GB", null));
            var giftCard = await _shopper.IssueGiftCardAsync(500m);
            await _shopper.Sessions.SaveAppliedGiftCardsAsync(basket.Id,
            [
                new AppliedGiftCardSessionItem
                {
                    GiftCardId = giftCard.Id, Code = giftCard.Code, CurrencyCode = "USD", AppliedAmount = 110m, AvailableBalance = 500m
                }
            ]);
        }

        if (isAnotherKnown)
        {
            await _shopper.Sessions.SaveQuoteTotalShownAsync(basket.Id, 109m);
        }

        var refused = await PayAsync(way);

        refused.MessageKey.ShouldBe(TotalChanged, refused.Message);
        refused.Message!.ShouldContain("110");
        (await CountInvoicesAsync()).ShouldBe(0);
        _stripe.PaymentIntents.ShouldBeEmpty();

        var paid = await PayAsync(way);

        paid.IsSuccess.ShouldBeTrue(paid.Message);
        (await _shopper.LoadAsync(paid.InvoiceId!.Value)).Total.ShouldBe(110m);
    }

    /// <summary>
    /// The page sends the total it shows. Another tab of the same browser saw the new total, or its payment was refused with
    /// it, but that tells this page nothing.
    /// </summary>
    [Theory]
    [InlineData("card form")]
    [InlineData("saved card")]
    public async Task PageThatSendsItsTotal_OnlyPaysThatTotal(string way)
    {
        await OpenQuoteAsync();
        for (var press = 0; press < 2; press++)
        {
            var refused = await PayAsync(way, 109m);
            refused.MessageKey.ShouldBe(TotalChanged, refused.Message);
        }

        (await CountInvoicesAsync()).ShouldBe(0);

        var paid = await PayAsync(way, 110m);

        paid.IsSuccess.ShouldBeTrue(paid.Message);
        (await _shopper.LoadAsync(paid.InvoiceId!.Value)).Total.ShouldBe(110m);
    }

    [Theory]
    [InlineData("card form")]
    [InlineData("saved card")]
    [InlineData("discount")]
    public async Task UnpaidOrderOfAnotherBrowser_IsNotTheOneThatIsPaid(string way)
    {
        var basket = await OpenQuoteAsync(isFree: way == "discount");
        if (way != "discount")
        {
            // Both chose it before, so it does not make the basket newer than the order
            await _shopper.Sessions.SaveSelectedPaymentMethodAsync(basket.Id, SavedCardTestDriver.ProviderAlias, "cards");
        }

        var other = await PlaceOrderOfAnotherBrowserAsync(basket.Id);
        (await _shopper.Invoices.GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull().Id.ShouldBe(other.Id);

        var paid = await PayAsync(way);

        paid.IsSuccess.ShouldBeTrue(paid.Message);
        paid.InvoiceId.ShouldNotBe(other.Id);
        var invoice = await _shopper.LoadAsync(paid.InvoiceId!.Value);
        invoice.ShippingAddress.AddressOne.ShouldBe("1 High Street", "the address this buyer typed");
        invoice.Total.ShouldBe(other.Total);
    }

    /// <summary>The buyer has passed 3D Secure, so the money can be taken already. Refusing would lose the order.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // A page of the shop's own can leave the order out
    public async Task SavedCardAfter3DSecure_IsNotRefused(bool sendsOrder)
    {
        await OpenQuoteAsync();
        _stripe.NextStatus = "requires_action";
        var first = await _savedCards.PayAsync(_card, "pay_1");
        first.Status.ShouldBe("requiresAction", first.ErrorMessage);
        var intent = _stripe.PaymentIntents.ShouldHaveSingleItem();
        intent["status"] = "succeeded";
        intent["amount_received"] = intent["amount"]!.GetValue<long>();
        await _shopper.Sessions.SaveQuoteTotalShownAsync((await GetBasketAsync()).Id, 109m);

        var confirmed = await _savedCards.ConfirmAsync(_card, "pay_1-3ds", sendsOrder ? first.InvoiceId : Guid.Empty, intent["id"]!.GetValue<string>());

        confirmed.Success.ShouldBeTrue(confirmed.ErrorMessage);
        (await _shopper.LoadAsync(first.InvoiceId)).Payments!.ShouldHaveSingleItem().Amount.ShouldBe(110m);
    }

    /// <summary>Opens a quote of 100 and 10 for delivery, or of nothing, and fills in the address.</summary>
    /// <summary>The buyer reads why, so it is no error of the shop.</summary>
    [Theory]
    [InlineData("card form")]
    [InlineData("saved card")]
    public async Task QuoteThatStaffChanged_IsRefused_WithoutAnErrorInTheLog(string way)
    {
        await OpenQuoteAsync();
        await _fixture.DbContext.DraftOrders.ExecuteUpdateAsync(s => s.SetProperty(d => d.ShippingAmount, 12m).SetProperty(d => d.Total, 112m));
        _fixture.DbContext.ChangeTracker.Clear();

        var refused = await PayAsync(way);

        refused.Message.ShouldBe(QuoteAvailability.ChangedMessage);
        _shopper.Warnings.ShouldBeEmpty();
        QuoteAvailability.IsProblem("Failed to create invoice").ShouldBeFalse("anything else is an error");
    }

    private async Task<Basket> OpenQuoteAsync(bool isFree = false, bool isPageLoaded = true)
    {
        _card = await _savedCards.StartAsync();
        var product = await _fixture.DbContext.Products.AsNoTracking().SingleAsync();
        var warehouse = await _fixture.DbContext.Warehouses.AsNoTracking().SingleAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var created = await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = CheckoutPaymentTestDriver.Email,
            CurrencyCode = "USD",
            BillingAddress = new() { CountryCode = "GB", Email = CheckoutPaymentTestDriver.Email },
            ShippingAmount = isFree ? 0m : 10m,
            DiscountAmount = isFree ? 100m : 0m,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id, WarehouseId = warehouse.Id, Sku = product.Sku ?? "JACKET", Name = "Jacket", Quantity = 1, UnitPrice = 100m,
                    TaxGroupId = (await _fixture.DbContext.TaxGroups.AsNoTracking().SingleAsync()).Id
                }
            ]
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));
        var opened = await QuoteStore.OpenLinkAsync(_fixture, (await drafts.GetByIdAsync(created.ResultObject!.Id))!);
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={opened.Id}";
        _fixture.MockHttpContext.HttpContext.Items.Clear();
        await _shopper.SaveAddressAsync();
        var basket = await GetBasketAsync();
        QuotedBasket.GetTerms(basket)!.Payable!.Total.ShouldBe(isFree ? 0m : 110m);
        if (isPageLoaded)
        {
            await _shopper.Sessions.SaveQuoteTotalShownAsync(basket.Id, isFree ? 0m : 110m);
        }

        return basket;
    }

    private async Task<Invoice> PlaceOrderOfAnotherBrowserAsync(Guid basketId)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = (await checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }))!;
        var address = new Address
        {
            Name = "Other Buyer", AddressOne = "2 Low Street", TownCity = "London", PostalCode = "SW1A 1AA", CountryCode = "GB",
            Email = CheckoutPaymentTestDriver.Email, Phone = "+442079460000"
        };
        (basket.BillingAddress, basket.ShippingAddress) = (address, QuoteBuyer.Copy(address));
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var session = await _shopper.Sessions.GetSessionAsync(basketId);
        var made = await _shopper.Invoices.CreateOrderFromBasketAsync(basket, new CheckoutSession
        {
            BasketId = basketId, BillingAddress = address, ShippingAddress = basket.ShippingAddress, SelectedShippingOptions = session.SelectedShippingOptions,
            SelectedPaymentProviderAlias = session.SelectedPaymentProviderAlias, SelectedPaymentMethodAlias = session.SelectedPaymentMethodAlias
        }, suppressNotifications: true);
        made.Success.ShouldBeTrue(string.Join("; ", made.Messages.Select(x => x.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return made.ResultObject!;
    }

    private async Task<Answer> PayAsync(string way, decimal? quoteTotalShown = null)
    {
        _fixture.MockHttpContext.HttpContext!.Items.Clear();
        switch (way)
        {
            case "card form":
                var session = await _shopper.OpenPaymentFormAsync(quoteTotalShown: quoteTotalShown);
                return new Answer(session.Success, session.ErrorMessage, session.ErrorMessageKey, session.InvoiceId);
            case "saved card":
                return Answer.Of(await _savedCards.PayAsync(_card, string.Create(CultureInfo.InvariantCulture, $"pay_{Guid.NewGuid():N}"), quoteTotalShown: quoteTotalShown));
            default:
                var result = await _shopper.Orchestration.CompleteZeroTotalCheckoutAsync(new CompleteZeroTotalCheckoutDto { AcceptedTerms = true });
                _fixture.DbContext.ChangeTracker.Clear();
                return Answer.Of(result.Payload.ShouldBeOfType<ProcessPaymentResultDto>());
        }
    }

    private async Task<Basket> GetBasketAsync()
    {
        _fixture.MockHttpContext.HttpContext!.Items.Clear();
        return (await _fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters())).ShouldNotBeNull();
    }

    private async Task<int> CountInvoicesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.CountAsync();
    }

    private sealed record Answer(bool IsSuccess, string? Message, string? MessageKey, Guid? InvoiceId)
    {
        public static Answer Of(ProcessPaymentResultDto result) => new(result.Success, result.ErrorMessage, result.ErrorMessageKey, result.InvoiceId);
    }
}
