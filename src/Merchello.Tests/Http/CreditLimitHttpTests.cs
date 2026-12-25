using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Checkout.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A trade customer orders for 55 by purchase order. A press on Pay that is refused leaves an unpaid order of the same basket,
/// which must not use up their credit. What they owe for anything else does.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class CreditLimitHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const decimal ShownTotal = 550m; // 55 in kronor
    private readonly YenMarketShop _shop = new(site);
    private readonly QuoteShop _requests = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(0)] // Control: nothing was refused before
    [InlineData(1)]
    [InlineData(3)]
    public async Task RefusedPress_LeavesTheCreditForTheNextOne(int refusedPresses)
    {
        var member = await CreateTradeCustomerAsync(creditLimit: 80m);
        using var browser = await OpenCheckoutAsync(member);
        for (var press = 1; press <= refusedPresses; press++)
        {
            (await PayAsync(browser, ShownTotal - press)).ShouldBeFalse();
        }

        (await PayAsync(browser, ShownTotal)).ShouldBeTrue();

        (await GetOpenOrdersAsync(member)).ShouldHaveSingleItem().ShouldBe(55m);
    }

    [Theory]
    [InlineData(80, false)]
    [InlineData(110, true)]
    public async Task OrderOfAnotherBasket_UsesTheCredit(int creditLimit, bool isAccepted)
    {
        var member = await CreateTradeCustomerAsync(creditLimit);
        using (var earlier = await OpenCheckoutAsync(member))
        {
            (await PayAsync(earlier, ShownTotal)).ShouldBeTrue();
        }

        using var browser = await OpenCheckoutAsync(member);

        (await PayAsync(browser, ShownTotal)).ShouldBe(isAccepted);
    }

    [Fact]
    public async Task Basket_ThatCostsMoreThanTheLimit_IsRefusedAtEveryPress()
    {
        var member = await CreateTradeCustomerAsync(creditLimit: 54.99m);
        using var browser = await OpenCheckoutAsync(member);

        (await PayAsync(browser, ShownTotal)).ShouldBeFalse();
        (await PayAsync(browser, ShownTotal)).ShouldBeFalse();
    }

    /// <summary>The warning at the purchase order is about what they owe, not about the order they are placing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warning_IsOnlyForOtherOrders(bool isOfAnotherBasket)
    {
        var member = await CreateTradeCustomerAsync(creditLimit: 80m);
        using var browser = await OpenCheckoutAsync(member);
        (await PayAsync(browser, ShownTotal - 1m)).ShouldBeFalse();
        (await GetOpenOrdersAsync(member)).ShouldHaveSingleItem().ShouldBe(55m);
        await SetLimitAsync(member, 40m);
        using var other = isOfAnotherBasket ? await OpenCheckoutAsync(member) : null;

        var warning = await _shop.PostAsync(other ?? browser, "checkout/credit-check", new { email = member.Email });

        warning.GetProperty("hasCreditLimit").GetBoolean().ShouldBeTrue();
        warning.GetProperty("creditLimitExceeded").GetBoolean().ShouldBe(isOfAnotherBasket);
    }

    /// <summary>
    /// The first sign-in at the checkout puts the member in the group for customers. That must not make the new session look
    /// like one from before a password reset.
    /// </summary>
    [Fact]
    public async Task FirstSignIn_ThatAddsTheMemberToTheirGroup_KeepsItsProof()
    {
        const string group = "MerchelloCustomer";
        await _requests.UseAsync<ICheckoutMemberService, Guid?>(members => members.GetOrEnsureMemberGroupAsync());
        var member = await CreateTradeCustomerAsync(creditLimit: 80m);
        (await GetGroupsAsync()).ShouldNotContain(group);

        using var browser = await OpenCheckoutAsync(member);

        (await GetGroupsAsync()).ShouldContain(group);
        (await _shop.PostAsync(browser, "checkout/credit-check", new { email = member.Email }))
            .GetProperty("hasCreditLimit").GetBoolean().ShouldBeTrue();

        Task<IList<string>> GetGroupsAsync() => _requests.UseAsync<IMemberManager, IList<string>>(async members =>
            await members.GetRolesAsync((await members.FindByEmailAsync(member.Email)).ShouldNotBeNull()));
    }

    private async Task<QuoteShop.Member> CreateTradeCustomerAsync(decimal creditLimit)
    {
        var member = await _requests.CreateMemberAsync();
        await _requests.UseAsync<IMemberManager, bool>(async members =>
        {
            var identity = (await members.FindByEmailAsync(member.Email)).ShouldNotBeNull();
            identity.EmailConfirmed = true; // Only then may the page tell them about their credit
            return (await members.UpdateAsync(identity)).Succeeded;
        });
        await SetLimitAsync(member, creditLimit);
        return member;
    }

    private Task SetLimitAsync(QuoteShop.Member member, decimal creditLimit) => _requests.QueryAsync(async db =>
    {
        var customer = await db.Customers.SingleAsync(x => x.Id == member.CustomerId);
        (customer.HasAccountTerms, customer.PaymentTermsDays, customer.CreditLimit) = (true, 30, creditLimit);
        return await db.SaveChangesAsync();
    });

    private async Task<HttpClient> OpenCheckoutAsync(QuoteShop.Member member)
    {
        var browser = await _shop.StartShoppingAsync(YenMarketShop.CountryWithoutMarket);
        await _shop.SignInAsync(browser, member);
        if ((await _shop.GetBasketAsync(browser)).LineItems.Count == 0)
        {
            await _shop.FillBasketAsync(browser, YenMarketShop.CountryWithoutMarket);
        }

        await _shop.LoadPageAsync(browser);
        var address = _shop.CreateAddress(YenMarketShop.CountryWithoutMarket);
        address.Email = member.Email;
        await _shop.PostAsync(browser, "checkout/addresses", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
        await _shop.ChooseShippingAsync(browser);
        await _shop.ChoosePaymentMethodAsync(browser);
        (await _shop.GetShownAsync(browser)).Total.ShouldBe(ShownTotal);
        return browser;
    }

    /// <summary>Presses Pay on a page that shows a total. The address is saved first, which makes the unpaid order out of date.</summary>
    private async Task<bool> PayAsync(HttpClient browser, decimal shownTotal)
    {
        await _shop.ChoosePaymentMethodAsync(browser);
        await _shop.ChooseShippingAsync(browser);
        var body = JsonSerializer.SerializeToNode(QuoteShop.PurchaseOrder)!;
        body["orderTotalShown"] = shownTotal;
        body["orderCurrencyShown"] = "SEK";
        body["idempotencyKey"] = Guid.NewGuid().ToString();
        var answer = await _requests.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", body);
        if (answer.Status == HttpStatusCode.OK && answer.Json.GetProperty("success").GetBoolean())
        {
            return true;
        }

        answer.Body.ShouldContain(shownTotal == ShownTotal ? "credit limit" : "totalChangedPayAgain");
        return false;
    }

    private Task<List<decimal>> GetOpenOrdersAsync(QuoteShop.Member member) => _requests.QueryAsync(db => db.Invoices.AsNoTracking()
        .Where(x => x.CustomerId == member.CustomerId && !x.IsCancelled && !x.IsDeleted)
        .Select(x => x.TotalInStoreCurrency ?? x.Total)
        .ToListAsync());
}
