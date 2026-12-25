using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A tax rate that staff typed wins over the store and its tax provider. A rate that came from those does not become a
/// typed one because it is saved again.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderTaxRateSourceTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly TaxProviderQuoteStore _store;

    public DraftOrderTaxRateSourceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _store = new TaxProviderQuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<string, bool, bool, bool> Changes()
    {
        var data = new TheoryData<string, bool, bool, bool>();
        foreach (var change in new[] { "nothing", "name", "sku", "price", "order of the lines", "extra line" })
        foreach (var isSavedBefore in new[] { false, true })
        foreach (var (sendsIds, sendsRates) in new[] { (true, false), (true, true), (false, true) })
            data.Add(change, isSavedBefore, sendsIds, sendsRates);
        return data;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task LineWithoutTaxGroup_GetsTheProvidersRateOfTheNewAddress(string change, bool isSavedBefore, bool sendsIds, bool sendsRates)
    {
        var draft = await CreateAsync();
        draft.LineItems.ShouldAllBe(x => x.TaxRate == 8.25m);
        if (isSavedBefore)
        {
            (draft, _) = await SaveAsync(Change);
            draft.LineItems.ShouldAllBe(x => x.TaxRate == 8.25m);
        }

        _store.Provider.Rates = [5m];
        var (moved, _) = await SaveAsync(dto =>
        {
            if (!isSavedBefore)
            {
                Change(dto);
            }

            dto.ShippingAddress = QuoteStore.Address("DE");
        });

        moved.LineItems.ShouldAllBe(x => x.TaxRate == 5m);
        moved.LineItems.Count.ShouldBe(change == "extra line" ? 3 : 2);

        Task<(DraftOrder, List<string>)> SaveAsync(Action<CreateDraftOrderDto> edit) => _store.SaveAsync(draft, dto =>
        {
            foreach (var line in dto.LineItems)
            {
                line.TaxRate = sendsRates && line.TaxGroupId == null ? draft.LineItems.Single(x => x.Id == line.Id).TaxRate : null;
                line.Id = sendsIds ? line.Id : null;
            }

            edit(dto);
        });

        void Change(CreateDraftOrderDto dto)
        {
            var stand = dto.LineItems[1];
            switch (change)
            {
                case "name": stand.Name = "Steel stand"; break;
                case "sku": stand.Sku = "STAND-2"; break;
                case "price": stand.UnitPrice = 25m; break;
                case "order of the lines": dto.LineItems.Reverse(); break;
                case "extra line":
                    dto.LineItems.Add(new CreateDraftOrderLineItemDto { Name = stand.Name, Sku = stand.Sku, UnitPrice = 1m, LineItemType = stand.LineItemType });
                    break;
            }
        }
    }

    /// <summary>What staff typed stays, through every save, another address, a renamed line and a buyer who is exempt for a while.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TypedRate_Stays_UntilStaffTypeAnother(bool hasTaxGroup)
    {
        var draft = await CreateAsync(dto =>
        {
            dto.LineItems[1].TaxGroupId = hasTaxGroup ? dto.LineItems[0].TaxGroupId : null;
            (dto.LineItems[1].TaxRate, dto.LineItems[1].IsManualTaxRateOverride) = (3m, true);
        });

        (draft, _) = await _store.SaveAsync(draft, dto =>
        {
            dto.LineItems[1].Name = "Steel stand";
            dto.ShippingAddress = QuoteStore.Address("DE");
        });
        Rates(draft).ShouldBe([8.25m, 3m]);
        (draft, _) = await _store.SaveAsync(draft, dto => dto.TaxExempt = true);
        draft.Tax.ShouldBe(0m);
        (draft, _) = await _store.SaveAsync(draft, dto => dto.TaxExempt = false);
        Rates(draft).ShouldBe([8.25m, 3m]);
        (draft, _) = await _store.SaveAsync(draft, dto => (dto.LineItems[1].TaxRate, dto.LineItems[1].IsManualTaxRateOverride) = (0m, true));
        Rates(draft).ShouldBe([8.25m, 0m]);
        (draft, _) = await _store.SaveAsync(draft);
        Rates(draft).ShouldBe([8.25m, 0m]);
    }

    /// <summary>A store that stops using its tax provider keeps the rates of its quotes, but not for another destination.</summary>
    [Fact]
    public async Task ProviderIsSwitchedOff_TheRateIsKept_OnlyForTheSamePlace()
    {
        var draft = await CreateAsync();
        _store.UseProvider(false);

        (draft, var warnings) = await _store.SaveAsync(draft, dto => dto.LineItems[1].Quantity = 1);
        warnings.ShouldBeEmpty();
        Rates(draft).ShouldBe([20m, 8.25m]);

        (draft, _) = await _store.SaveAsync(draft, dto => dto.ShippingAddress = QuoteStore.Address("DE"));
        Rates(draft).ShouldBe([19m, 0m]);
    }

    /// <summary>The lines keep their ids, so a second page that is still open finds them too.</summary>
    [Fact]
    public async Task Lines_KeepTheirIds()
    {
        var draft = await CreateAsync();
        var ids = draft.LineItems.OrderBy(x => x.SortOrder).Select(x => x.Id).ToList();

        var (after, _) = await _store.SaveAsync(draft, dto =>
        {
            dto.LineItems.RemoveAt(0);
            dto.LineItems.Add(new CreateDraftOrderLineItemDto { Id = ids[1], Name = "Sent twice", UnitPrice = 2m });
            dto.LineItems.Add(new CreateDraftOrderLineItemDto { Id = Guid.NewGuid(), Name = "Unknown id", UnitPrice = 3m });
        });

        after.LineItems.OrderBy(x => x.SortOrder).Select(x => x.Name).ShouldBe(["Stand", "Sent twice", "Unknown id"]);
        after.LineItems.OrderBy(x => x.SortOrder).First().Id.ShouldBe(ids[1]);
        after.LineItems.Select(x => x.Id).Distinct().Count().ShouldBe(3);
        await using var db = _fixture.CreateDbContext();
        (await db.DraftOrderLineItems.CountAsync()).ShouldBe(3);
    }

    /// <summary>A copy of an order is a new quote: its tax is worked out for its address now.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyOfAnOrder_IsTaxedAnew(bool hasProvider)
    {
        _store.UseProvider(hasProvider);
        var draft = await CreateAsync(dto => dto.LineItems[1].TaxRate = hasProvider ? null : 7.5m);
        var converted = await _store.ConvertAsync(draft);
        converted.Success.ShouldBeTrue();
        await _store.Quotes.ChangeShopTaxAsync(10m, ShippingTaxConfigurationResult.NotTaxed());
        _store.Provider.Rates = [5m];

        var copied = await _fixture.GetService<IOrderOpsService>().DuplicateOrderToDraftAsync(
            new DuplicateOrderToDraftParameters { InvoiceId = converted.ResultObject!.Id });

        copied.Success.ShouldBeTrue();
        (await _store.ReloadAsync(copied.ResultObject!.Id)).LineItems.OrderBy(x => x.Name).Select(x => x.TaxRate)
            .ShouldBe(hasProvider ? [5m, 5m] : [10m, 7.5m]);
    }

    private Task<DraftOrder> CreateAsync(Action<CreateDraftOrderDto>? change = null) =>
        _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.LineItems[1].TaxGroupId = null;
            change?.Invoke(dto);
        });

    private static IEnumerable<decimal> Rates(DraftOrder draft) => draft.LineItems.OrderBy(x => x.SortOrder).Select(x => x.TaxRate);
}
