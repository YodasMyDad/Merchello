using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Staff change a quote that a buyer has open. The link makes a new basket for the new quote, with everything the buyer
/// chose before.
/// </summary>
[Collection("Integration Tests")]
public class QuoteReopeningTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;
    private readonly ICheckoutSessionService _sessions;

    public QuoteReopeningTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _store = new QuoteStore(fixture);
        _sessions = fixture.GetService<ICheckoutSessionService>();
    }

    public void Dispose()
    {
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Remove("Cookie");
        _fixture.MockHttpContext.HttpContext.Items.Clear();
        _fixture.MockHttpContext.ClearSession();
        _store.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaffChangeThePrice_TheBuyersChoicesStay(bool isDeliveryAddressChangedToo)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var before = await _store.OpenLinkAsync(draft);
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={before.Id}";
        var (groupId, giftCardId) = (Guid.NewGuid(), Guid.NewGuid());
        before.ShippingAddress.Phone = "+442079460000";
        await _sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = before.Id, Billing = before.BillingAddress, Shipping = before.ShippingAddress, SameAsBilling = false,
            AcceptsMarketing = true, MarketingConsentSource = "checkout"
        });
        await _sessions.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = before.Id, Selections = new Dictionary<Guid, string> { [groupId] = "so:courier" }
        });
        await _sessions.SaveSelectedPaymentMethodAsync(before.Id, "manual", "purchaseorder");
        await _sessions.SaveOrderNotesAsync(before.Id, "Ring twice", "Back door", true, "Good luck");
        await _sessions.SaveAppliedGiftCardsAsync(before.Id, [new AppliedGiftCardSessionItem { GiftCardId = giftCardId, Code = "GC-1", CurrencyCode = "GBP" }]);
        var checkout = _fixture.GetService<ICheckoutService>();
        (before.CustomerNote, before.DeliveryInstructions, before.IsGift, before.GiftMessage) = ("Ring twice", "Back door", true, "Good luck");
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = before });
        await ChangeQuoteAsync(draft.Id, isDeliveryAddressChangedToo ? QuoteStore.Address("GB", street: "9 New Street") : QuoteStore.Address("GB"));

        var after = await _store.OpenLinkAsync(draft);

        after.Id.ShouldNotBe(before.Id);
        after.Total.ShouldBeGreaterThan(before.Total);
        after.ShippingAddress.AddressOne.ShouldBe(isDeliveryAddressChangedToo ? "9 New Street" : "1 High Street");
        after.ShippingAddress.Phone.ShouldBe("+442079460000", "the draft has no phone number");
        (after.CustomerNote, after.DeliveryInstructions, after.IsGift, after.GiftMessage).ShouldBe(("Ring twice", "Back door", true, "Good luck"));
        var session = await _sessions.GetSessionAsync(after.Id);
        (session.CustomerNote, session.DeliveryInstructions, session.IsGift, session.GiftMessage).ShouldBe(("Ring twice", "Back door", true, "Good luck"));
        (session.SelectedPaymentProviderAlias, session.SelectedPaymentMethodAlias).ShouldBe(("manual", "purchaseorder"));
        (session.AcceptsMarketing, session.HasExplicitMarketingPreference).ShouldBe((true, true));
        session.AppliedGiftCards.ShouldHaveSingleItem().GiftCardId.ShouldBe(giftCardId);
        if (isDeliveryAddressChangedToo)
        {
            session.SelectedShippingOptions.ShouldBeEmpty("the options can be others for the new address");
        }
        else
        {
            session.SelectedShippingOptions.ShouldContainKeyAndValue(groupId, "so:courier");
        }
    }

    private async Task ChangeQuoteAsync(Guid draftId, AddressDto delivery)
    {
        var drafts = _fixture.GetService<IDraftOrderService>();
        var draft = (await drafts.GetByIdAsync(draftId))!;
        var changed = await drafts.UpdateAsync(draftId, new CreateDraftOrderDto
        {
            CustomerEmail = draft.CustomerEmail!, CurrencyCode = draft.CurrencyCode, BillingAddress = QuoteStore.Address("GB"),
            ShippingAddress = delivery, ShippingSameAsBilling = false, SelectedShippingOptionId = draft.SelectedShippingOptionId,
            ShippingAmount = draft.ShippingAmount, DiscountAmount = draft.DiscountAmount,
            LineItems = draft.LineItems.OrderBy(x => x.SortOrder).Select(x => new CreateDraftOrderLineItemDto
            {
                ProductId = x.ProductId, WarehouseId = x.WarehouseId, Sku = x.Sku!, Name = x.Name!, Quantity = x.Quantity,
                UnitPrice = x.UnitPrice + 10m, IsTaxable = true, TaxGroupId = x.TaxGroupId, LineItemType = x.LineItemType
            }).ToList()
        });
        changed.Success.ShouldBeTrue(string.Join("; ", changed.Messages.Select(x => x.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
