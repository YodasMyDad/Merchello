using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// The days during which a hold blocks a download do not count towards its expiry.
/// </summary>
[Collection("Integration Tests")]
public class DownloadExpiryAfterHoldTests : IClassFixture<ServiceTestFixture>
{
    private const string BlockedSinceKey = "HoldDownloadsBlockedSinceUtc";
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(2);

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;

    public DownloadExpiryAfterHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Theory]
    [InlineData(OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.Completed)]
    public async Task HoldEnds_LinkGetsTheHeldDaysBack(OrderStatus releasedTo)
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 6, expiresInDays: 1);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PretendHeldForAsync(orderId, days: 5);

        await SetStatusAsync(orderId, releasedTo);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(6), Tolerance);
    }

    [Fact]
    public async Task LinkRanOutDuringTheHold_WorksAgainForTheTimeThatWasLeft()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 10, expiresInDays: -3);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PretendHeldForAsync(orderId, days: 5);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(2), Tolerance);
    }

    [Fact]
    public async Task LinkHadExpiredBeforeTheHold_StaysExpired()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 20, expiresInDays: -6);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PretendHeldForAsync(orderId, days: 5);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(-6), Tolerance);
    }

    [Fact]
    public async Task LinkIssuedDuringTheHold_GetsOnlyTheDaysItWasBlocked()
    {
        var orderId = await CreateOrderAsync();
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PretendHeldForAsync(orderId, days: 5);
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 2, expiresInDays: 28);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(30), Tolerance);
    }

    [Fact]
    public async Task OnlyThePostPurchaseWindowHeldTheOrder_ExpiryStays()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 6, expiresInDays: 1);
        await SetStatusAsync(orderId, OrderStatus.OnHold, OrderHoldOwner.PostPurchase);
        (await GetProtectedDataAsync(orderId)).ShouldNotContain(BlockedSinceKey);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill, OrderHoldOwner.PostPurchase);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(1), Tolerance);
    }

    [Fact]
    public async Task StaffHoldAnOrderAgain_CountsFromTheFirstHold()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 6, expiresInDays: 1);
        await SetStatusAsync(orderId, OrderStatus.OnHold, OrderHoldOwner.FulfilmentProvider);
        await PretendHeldForAsync(orderId, days: 5);
        await SetStatusAsync(orderId, OrderStatus.OnHold);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(6), Tolerance);
        (await GetProtectedDataAsync(orderId)).ShouldNotContain(BlockedSinceKey);
    }

    [Fact]
    public async Task HeldTwice_EachHoldIsGivenBackOnce()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 12, expiresInDays: 1);
        for (var i = 0; i < 2; i++)
        {
            await SetStatusAsync(orderId, OrderStatus.OnHold);
            await PretendHeldForAsync(orderId, days: 3);
            await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);
        }

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(7), Tolerance);
    }

    [Fact]
    public async Task LinkWithoutExpiry_AndLinksOfOtherOrders_StayAsTheyAre()
    {
        var orderId = await CreateOrderAsync();
        var endless = await AddLinkAsync(orderId, issuedDaysAgo: 6, expiresInDays: null);
        var otherOrderId = await CreateOrderAsync();
        var other = await AddLinkAsync(otherOrderId, issuedDaysAgo: 6, expiresInDays: 1);
        await SetStatusAsync(orderId, OrderStatus.OnHold);
        await PretendHeldForAsync(orderId, days: 5);

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await _fixture.DbContext.DownloadLinks.AsNoTracking().SingleAsync(l => l.Id == endless)).ExpiresUtc.ShouldBeNull();
        (await GetDaysLeftAsync(other)).ShouldBe(TimeSpan.FromDays(1), Tolerance);
    }

    [Fact]
    public async Task HoldIsFromBeforeItsStartWasKept_ReleaseStillWorks()
    {
        var orderId = await CreateOrderAsync();
        var linkId = await AddLinkAsync(orderId, issuedDaysAgo: 6, expiresInDays: 1);
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.OnHold));

        await SetStatusAsync(orderId, OrderStatus.ReadyToFulfill);

        (await GetDaysLeftAsync(linkId)).ShouldBe(TimeSpan.FromDays(1), Tolerance);
    }

    private async Task<Guid> CreateOrderAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customer: builder.CreateCustomer(email: $"{Guid.NewGuid():N}@example.com"), total: 10m);
        var warehouse = builder.CreateWarehouse("Digital", "GB");
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Digital", warehouse, fixedCost: 0m));
        builder.CreateLineItem(order, quantity: 1, amount: 10m, taxRate: 0m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order.Id;
    }

    private async Task<Guid> AddLinkAsync(Guid orderId, int issuedDaysAgo, int? expiresInDays)
    {
        var order = await _fixture.DbContext.Orders.AsNoTracking()
            .Include(o => o.Invoice)
            .Include(o => o.LineItems)
            .SingleAsync(o => o.Id == orderId);
        var link = new DownloadLink
        {
            Id = Guid.NewGuid(),
            InvoiceId = order.InvoiceId,
            LineItemId = order.LineItems!.Single().Id,
            CustomerId = order.Invoice!.CustomerId,
            MediaId = Guid.NewGuid().ToString(),
            FileName = "book.pdf",
            Token = Guid.NewGuid().ToString("N"),
            DateCreated = DateTime.UtcNow.AddDays(-issuedDaysAgo),
            ExpiresUtc = expiresInDays is { } days ? DateTime.UtcNow.AddDays(days) : null
        };
        _fixture.DbContext.DownloadLinks.Add(link);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return link.Id;
    }

    /// <summary>Moves the recorded start of the hold back.</summary>
    private async Task PretendHeldForAsync(Guid orderId, int days)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(await GetProtectedDataAsync(orderId))!.AsObject();
        data[BlockedSinceKey].ShouldNotBeNull();
        data[BlockedSinceKey] = DateTime.UtcNow.AddDays(-days).ToString("O");
        var json = data.ToJsonString();
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ProtectedExtendedDataJson, json));
    }

    private async Task<string> GetProtectedDataAsync(Guid orderId) =>
        await _fixture.DbContext.Orders.Where(o => o.Id == orderId).Select(o => o.ProtectedExtendedDataJson).SingleAsync() ?? string.Empty;

    private async Task<TimeSpan> GetDaysLeftAsync(Guid linkId)
    {
        var expiresUtc = (await _fixture.DbContext.DownloadLinks.AsNoTracking().SingleAsync(l => l.Id == linkId)).ExpiresUtc;
        return expiresUtc!.Value - DateTime.UtcNow;
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status, OrderHoldOwner requestedBy = OrderHoldOwner.Staff)
    {
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = orderId,
            NewStatus = status,
            RequestedBy = requestedBy
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
