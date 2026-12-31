using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A draft order holds stock, and its buyer orders it. The order takes the stock over, also when staff save the same quote
/// again on another server in the same moment.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderHoldTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<int, bool> Moments()
    {
        var moments = new TheoryData<int, bool>();
        for (var scope = 1; scope <= 30; scope++)
        {
            moments.Add(scope, false);
            moments.Add(scope, true);
        }

        return moments;
    }

    /// <summary>
    /// Staff save just before the order opens the database for the n-th time. That is inside the locks of the order, so the
    /// save does not wait for them, just like another server.
    /// </summary>
    [Theory]
    [MemberData(nameof(Moments))]
    public async Task StaffSaveTheSameQuote_WhileTheOrderIsMade_TheStockIsHeldOnce(int moment, bool orderedBefore)
    {
        CreateDraftOrderDto same = null!;
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.ReserveInventory = true;
            same = dto;
        });
        var basket = await _store.OpenLinkAsync(draft);
        if (orderedBefore)
        {
            await _store.PlaceOrderAsync(basket);
        }

        using var services = _fixture.CreateScope();
        var scopes = DraftOrderStaffChangeTests.BeforeScope.Create(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), moment, () => Task.Run(SaveAsync).GetAwaiter().GetResult());

        var made = await _store.TryPlaceOrderAsync(
            basket, services: services.ServiceProvider, invoices: ActivatorUtilities.CreateInstance<InvoiceService>(services.ServiceProvider, scopes));

        var after = await GetDraftAsync();
        // Staff can cancel the earlier order in between. The new one is refused then, and the draft order holds its stock again.
        after.ReserveInventory.ShouldBe(!made.Success || after.ConvertedInvoiceId != made.ResultObject!.Id, made.Messages.FirstOrDefault()?.Message);
        (await GetReservedAsync()).ShouldBe(3, made.Messages.FirstOrDefault()?.Message);
        (made.Success || orderedBefore).ShouldBeTrue();
        if (made.Success && after.ConvertedInvoiceId == made.ResultObject!.Id)
        {
            (after.ReserveInventory, after.ReserveInventoryUntilUtc).ShouldBe((false, null));
            (await services.ServiceProvider.GetRequiredService<IDraftOrderService>().CompleteFromCheckoutAsync(draft.Id, made.ResultObject.Id)).ShouldBeTrue();
            (await GetReservedAsync()).ShouldBe(3, "once it is paid");
        }

        async Task SaveAsync()
        {
            using var other = _fixture.CreateScope();
            await other.ServiceProvider.GetRequiredService<IDraftOrderService>().UpdateAsync(draft.Id, same);
        }
    }

    /// <summary>The draft order lets go of its stock for the order. When something then goes wrong, it holds the stock as before.</summary>
    [Theory]
    [InlineData("nothing else", true)]
    [InlineData("staff removed the hold", false)]
    [InlineData("the stock was sold", false)]
    public async Task OrderIsNotMade_TheDraftOrderHoldsItsStockAgain(string alsoHappened, bool isHeld)
    {
        CreateDraftOrderDto same = null!;
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.ReserveInventory = true;
            same = dto;
        });
        var until = (await GetDraftAsync()).ReserveInventoryUntilUtc;
        var drafts = _fixture.GetService<IDraftOrderService>();
        var held = await drafts.EndInventoryHoldAsync(draft.Id);
        held.ShouldNotBeNull();
        (await GetReservedAsync()).ShouldBe(0);
        _fixture.DbContext.ChangeTracker.Clear();
        if (alsoHappened == "staff removed the hold")
        {
            same.ReserveInventory = false;
            (await drafts.UpdateAsync(draft.Id, same)).Success.ShouldBeTrue();
        }
        else if (alsoHappened == "the stock was sold")
        {
            await using var db = _fixture.CreateDbContext();
            (await db.ProductWarehouses.SingleAsync()).Stock = 2;
            await db.SaveChangesAsync();
        }

        (await drafts.RestoreInventoryHoldAsync(held)).ShouldBe(isHeld);

        var after = await GetDraftAsync();
        (after.ReserveInventory, after.ReserveInventoryUntilUtc).ShouldBe((isHeld, isHeld ? until : null));
        (await GetReservedAsync()).ShouldBe(isHeld ? 3 : 0);
        (await drafts.EndInventoryHoldAsync(draft.Id) != null).ShouldBe(isHeld);
    }

    /// <summary>Saving something else does not end the hold sooner. A new hold, or a number of minutes, starts now.</summary>
    [Theory]
    [InlineData("a note", null, 7 * 1440)]
    [InlineData("a note", 60, 60)]
    [InlineData("more pieces", null, 7 * 1440)]
    [InlineData("the hold ended", null, 1440)]
    [InlineData("no hold for a while", null, 1440)]
    public async Task StaffSaveTheDraftOrder_TheHoldEndsWhenItWould(string change, int? minutes, int expectedMinutes)
    {
        CreateDraftOrderDto same = null!;
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            (dto.ReserveInventory, dto.ReserveInventoryMinutes) = (true, 7 * 1440);
            same = dto;
        });
        var end = (await GetDraftAsync()).ReserveInventoryUntilUtc;
        var drafts = _fixture.GetService<IDraftOrderService>();
        same.ReserveInventoryMinutes = minutes;
        switch (change)
        {
            case "a note": same.Notes = "Call before delivery"; break;
            case "more pieces": same.LineItems[0].Quantity = 5; break;
            case "the hold ended": (await drafts.EndInventoryHoldAsync(draft.Id)).ShouldNotBeNull(); break;
            case "no hold for a while":
                same.ReserveInventory = false;
                (await drafts.UpdateAsync(draft.Id, same)).Success.ShouldBeTrue();
                same.ReserveInventory = true;
                break;
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await drafts.UpdateAsync(draft.Id, same)).Success.ShouldBeTrue();

        var after = await GetDraftAsync();
        after.ReserveInventory.ShouldBeTrue();
        if (expectedMinutes == 7 * 1440)
        {
            after.ReserveInventoryUntilUtc.ShouldBe(end);
        }
        else
        {
            after.ReserveInventoryUntilUtc!.Value.ShouldBe(DateTime.UtcNow.AddMinutes(expectedMinutes), TimeSpan.FromMinutes(5));
        }

        (await GetReservedAsync()).ShouldBe(change == "more pieces" ? 5 : 3);
    }

    /// <summary>
    /// An order reserves nothing for a custom line, also when the API put a product in it. What the conversion reserved for
    /// one would stay reserved for good.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomLineNamesAProduct_ItsStockIsNotReserved(bool isHeld)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.ReserveInventory = isHeld;
            dto.LineItems[1].ProductId = _store.ProductId;
            dto.LineItems[1].WarehouseId = _store.WarehouseId;
        });

        var converted = await _fixture.GetService<IDraftOrderService>()
            .ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });

        converted.Success.ShouldBeTrue(converted.Messages.FirstOrDefault()?.Message);
        (await GetReservedAsync()).ShouldBe(3);
        _fixture.DbContext.ChangeTracker.Clear();
        await _fixture.GetService<IInvoiceService>().CancelInvoiceAsync(
            new CancelInvoiceParameters { InvoiceId = converted.ResultObject!.Id, Reason = "Not needed" });
        (await GetReservedAsync()).ShouldBe(0);
    }

    private async Task<DraftOrder> GetDraftAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DraftOrders.AsNoTracking().SingleAsync();
    }

    private async Task<int> GetReservedAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking().Where(x => x.ProductId == _store.ProductId).SumAsync(x => x.ReservedStock);
    }
}
