using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Merging customers who have open quotes. A customer has one cart per store, and any number of quotes beside it.
/// </summary>
[Collection("Integration Tests")]
public class MergedQuoteTests
{
    private readonly ServiceTestFixture _fixture;

    public MergedQuoteTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuotesAndCart_GoToTheKeptCustomer(bool hasTargetCart)
    {
        var data = _fixture.CreateDataBuilder();
        var source = data.CreateCustomer("source@example.com");
        var target = data.CreateCustomer("target@example.com");
        await data.SaveChangesAsync();
        var sourceCart = await SaveBasketAsync(source.Id, isQuote: false);
        var quotes = new[] { await SaveBasketAsync(source.Id, isQuote: true), await SaveBasketAsync(source.Id, isQuote: true) };
        var targetQuote = await SaveBasketAsync(target.Id, isQuote: true);
        var keptCart = hasTargetCart ? await SaveBasketAsync(target.Id, isQuote: false) : sourceCart;
        var merge = _fixture.GetService<ICustomerMergeService>();

        var preview = (await merge.PreviewMergeAsync(source.Id, target.Id)).ResultObject;
        var merged = await merge.MergeAsync(
            new MergeCustomersParameters { SourceCustomerId = source.Id, TargetCustomerId = target.Id, ActorUserName = "admin" });

        merged.Success.ShouldBeTrue(string.Join("; ", merged.Messages.Select(m => m.Message)));
        await using var db = _fixture.CreateDbContext();
        var baskets = await db.Baskets.AsNoTracking().ToListAsync();
        baskets.ShouldAllBe(b => b.CustomerId == target.Id);
        baskets.Select(b => b.Id).ShouldBe([.. quotes, targetQuote, keptCart], ignoreOrder: true);

        preview.ShouldNotBeNull();
        preview.BasketsToTransfer.ShouldBe(hasTargetCart ? 2 : 3);
        preview.Warnings.Any(w => w.Contains("1 source basket(s) will be removed")).ShouldBe(hasTargetCart);
        merged.ResultObject!.Warnings.ShouldBe(preview.Warnings);
    }

    private async Task<Guid> SaveBasketAsync(Guid customerId, bool isQuote)
    {
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("USD", "$", customerId);
        if (isQuote)
        {
            var quote = basket.GetProtectedExtendedData();
            quote[Constants.ExtendedDataKeys.DraftOrderId] = Guid.NewGuid().ToString();
            basket.SetProtectedExtendedData(quote);
        }

        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        return basket.Id;
    }
}
