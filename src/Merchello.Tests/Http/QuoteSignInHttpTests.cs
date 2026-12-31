using System.Net;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The buyer of a quote has an account. Their purchase order needs a sign-in, and after it they can pay.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteSignInHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignedInBuyer_PaysByPurchaseOrder_AlsoWhenStaffTypedOnlyTheEmailAddress(bool hasCustomer)
    {
        var member = await _shop.CreateMemberAsync();
        var quote = await _shop.CreateQuoteAsync(hasCustomer ? member.CustomerId : null, dto =>
        {
            dto.CustomerEmail = member.Email;
            dto.BillingAddress!.Email = member.Email;
        });
        using var browser = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChooseShippingAsync(browser);
        var asGuest = await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", QuoteShop.PurchaseOrder);
        asGuest.Status.ShouldBe(HttpStatusCode.Forbidden, "the link does not prove who opens it");

        await _shop.SignInAsync(browser, member);

        var invoice = await _shop.PayAsync(browser);
        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        invoice.CustomerId.ShouldBe(member.CustomerId);
    }

    [Fact]
    public async Task OtherMember_CannotUseThePurchaseOrderOfTheBuyer()
    {
        var buyer = await _shop.CreateMemberAsync();
        var other = await _shop.CreateMemberAsync();
        var quote = await _shop.CreateQuoteAsync(change: dto =>
        {
            dto.CustomerEmail = buyer.Email;
            dto.BillingAddress!.Email = buyer.Email;
        });
        using var browser = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.SignInAsync(browser, other);
        await _shop.ChooseShippingAsync(browser);

        var paid = await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", QuoteShop.PurchaseOrder);

        paid.Status.ShouldBe(HttpStatusCode.Forbidden, paid.Body);
    }

    [Fact]
    public async Task BuyerWithTheirOwnPriceList_StillPaysTheQuote()
    {
        var member = await _shop.CreateMemberAsync();
        var priceListId = await CreatePriceListAsync(member, machinePrice: 1111m);
        try
        {
            using var phone = site.CreateStorefrontClient();
            await _shop.SignInAsync(phone, member);
            await _shop.PostOkAsync(phone, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });
            var ownCart = await _shop.QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(x => x.CustomerId == member.CustomerId));
            ownCart.LineItems.Single(x => x.ProductId == _shop.Machine.Id).Amount.ShouldBe(1111m, "the price list works");

            var quote = await _shop.CreateQuoteAsync();
            using var browser = site.CreateStorefrontClient();
            var basketId = await _shop.OpenLinkAsync(browser, quote);
            await _shop.SignInAsync(browser, member);
            await _shop.PostOkAsync(browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", postalCode = "M1 1AE" });

            QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
            QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
        }
        finally
        {
            await _shop.UseAsync<IPriceListService, bool>(async lists => (await lists.DeletePriceListAsync(priceListId)).Success);
        }
    }

    private async Task<Guid> CreatePriceListAsync(QuoteShop.Member member, decimal machinePrice)
    {
        var storeCurrency = await _shop.UseAsync<IMerchelloStoreSettingsService, string>(async settings =>
            (await settings.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode);
        var segmentId = await _shop.UseAsync<ICustomerSegmentService, Guid>(async segments =>
        {
            var segment = (await segments.CreateAsync(new CreateSegmentParameters
            {
                Name = $"Trade {member.CustomerId:N}", SegmentType = CustomerSegmentType.Manual
            })).ResultObject!;
            (await segments.AddMembersAsync(new AddSegmentMembersParameters
            {
                SegmentId = segment.Id, CustomerIds = [member.CustomerId]
            })).Success.ShouldBeTrue();
            return segment.Id;
        });
        return await _shop.UseAsync<IPriceListService, Guid>(async lists =>
        {
            var list = (await lists.CreatePriceListAsync(new CreatePriceListDto
            {
                Name = $"Trade {member.CustomerId:N}",
                Alias = $"trade-{member.CustomerId:N}",
                CurrencyCode = storeCurrency,
                IsActive = true,
                Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.CustomerSegment, CustomerSegmentId = segmentId }]
            })).ResultObject!;
            (await lists.UpsertEntriesAsync(
                list.Id,
                [new UpsertPriceListEntryDto { ProductId = _shop.Machine.Id, CurrencyCode = storeCurrency, Price = machinePrice, MinQuantity = 1 }])).Success.ShouldBeTrue();
            return list.Id;
        });
    }
}
