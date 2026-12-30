using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// A gift set of a mug, a plate and a card is shared by all stores. The German store sells the set, the mug and the plate,
/// but does not list the card. Whoever works on the set there cannot see the card, and must not lose it.
/// </summary>
[Collection("Integration Tests")]
public class BundlePartsOutsideTheStoreTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private Product _set = null!;
    private Product _mug = null!;
    private Product _plate = null!;
    private Product _card = null!;
    private MerchelloStore _german = null!;

    public BundlePartsOutsideTheStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(BundleFulfilmentMode.ExplodeComponents)]
    [InlineData(BundleFulfilmentMode.PrePacked)]
    public async Task SavedUnchangedInTheStore_TheSetKeepsAllItsParts(BundleFulfilmentMode mode)
    {
        await OpenAsync(mode);

        using (InGermanStore())
        {
            var shown = (await Bundles.GetBundleConfigAsync(_set.Id)).ShouldNotBeNull();
            shown.Components.Select(part => part.ComponentProductId).ShouldBe([_mug.Id, _plate.Id], ignoreOrder: true);
            shown.HiddenComponentCount.ShouldBe(1);

            var saved = await Bundles.SaveBundleConfigAsync(_set.Id, ToSave(shown));

            saved.Success.ShouldBeTrue(saved.Messages.FirstOrDefault()?.Message);
            saved.ResultObject!.HiddenComponentCount.ShouldBe(1);
        }

        await ShouldContainAsync((_mug, 2), (_plate, 1), (_card, 3));
        var all = (await Bundles.GetBundleConfigAsync(_set.Id)).ShouldNotBeNull();
        (all.Components.Count, all.HiddenComponentCount).ShouldBe((3, 0));
    }

    [Fact]
    public async Task ChangedInTheStore_OnlyThePartsItShowsChange()
    {
        await OpenAsync();

        using (InGermanStore())
        {
            var config = ToSave((await Bundles.GetBundleConfigAsync(_set.Id))!);
            config.Components.RemoveAll(part => part.ComponentProductId == _plate.Id);
            config.Components.Single().Quantity = 5;
            (await Bundles.SaveBundleConfigAsync(_set.Id, config)).Success.ShouldBeTrue();
        }

        await ShouldContainAsync((_mug, 5), (_card, 3));
        (await new BundleTestCatalog(_fixture).GetCostsAsync(_set)).ShouldBe([(5 * 4m) + (3 * 1m)]);
    }

    [Fact]
    public async Task EditedWithAllStoresSelected_AnyPartCanBeRemoved()
    {
        await OpenAsync();
        var config = ToSave((await Bundles.GetBundleConfigAsync(_set.Id))!);
        config.Components.RemoveAll(part => part.ComponentProductId == _card.Id);

        (await Bundles.SaveBundleConfigAsync(_set.Id, config)).Success.ShouldBeTrue();

        await ShouldContainAsync((_mug, 2), (_plate, 1));
    }

    /// <summary>An agent changes the parts, or only how the set is packed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProposedByAnAgent_TheReviewerIsTold_AndTheCardStays(bool changesParts)
    {
        await OpenAsync();
        var payload = JsonSerializer.SerializeToElement<object>(changesParts
            ? new { productId = _set.Id, components = new[] { new { componentProductId = _mug.Id, quantity = 5 } } }
            : new { productId = _set.Id, fulfilmentMode = "PrePacked" });

        using (InGermanStore())
        {
            var handler = ActivatorUtilities.CreateInstance<ProductBundleProposalHandler>(_fixture.ServiceProvider);
            var staged = await handler.StageAsync(
                new McpProposalStageContext { CredentialKind = "ApiKey", CredentialId = "1", BaseUrl = "https://shop.example" }, payload);
            staged.Success.ShouldBeTrue(staged.Messages.FirstOrDefault()?.Message);
            staged.ResultObject!.Preview.Warnings.ShouldHaveSingleItem().ShouldContain("1 part");

            var applied = await handler.ExecuteAsync(
                new McpActionProposal { PayloadJson = staged.ResultObject.PayloadJson },
                new McpProposalExecuteContext { UserKey = Guid.NewGuid(), UserName = "Ann", BaseUrl = "https://shop.example", CurrentUser = Mock.Of<IUser>() });
            applied.Success.ShouldBeTrue(applied.Messages.FirstOrDefault()?.Message);
        }

        await ShouldContainAsync(changesParts ? [(_mug, 5), (_card, 3)] : [(_mug, 2), (_plate, 1), (_card, 3)]);
    }

    /// <summary>The list of changes shows what the set will cost, with the card.</summary>
    [Fact]
    public async Task ProposedByAnAgent_TheNewCostIncludesTheHiddenPart()
    {
        await OpenAsync();
        var payload = JsonSerializer.SerializeToElement(
            new { productId = _set.Id, components = new[] { new { componentProductId = _mug.Id, quantity = 5 } } });

        using (InGermanStore())
        {
            var handler = ActivatorUtilities.CreateInstance<ProductBundleProposalHandler>(_fixture.ServiceProvider);
            var state = (await handler.ReadCurrentStateAsync(payload)).ShouldNotBeNull();

            var cost = state.Effects.ShouldHaveSingleItem();
            (cost.Field, cost.OldValue, cost.NewValue).ShouldBe(("CostOfGoods", "13", "23"));
        }
    }

    private IProductBundleService Bundles => _fixture.GetService<IProductBundleService>();

    private async Task OpenAsync(BundleFulfilmentMode mode = BundleFulfilmentMode.ExplodeComponents)
    {
        var catalog = new BundleTestCatalog(_fixture);
        _mug = await catalog.CreateProductAsync("Mug", 4m);
        _plate = await catalog.CreateProductAsync("Plate", 2m);
        _card = await catalog.CreateProductAsync("Card", 1m);
        _set = await catalog.CreateProductAsync("Set");
        await catalog.SaveBundleAsync(_set, mode, (_mug, 2, false), (_plate, 1, false), (_card, 3, false));
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        _german = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "de", DisplayName = "Germany" })).ResultObject!;
        (await stores.SetStoreProductsAsync(
            _german.Id,
            restrictCatalogToAssignedProducts: true,
            [_set.ProductRootId, _mug.ProductRootId, _plate.ProductRootId])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private IDisposable InGermanStore() =>
        _fixture.GetService<IStoreContext>().BeginScope(_german.Id, _german.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

    private static SaveProductBundleConfigDto ToSave(ProductBundleConfigDto config) => new()
    {
        IsBundle = config.IsBundle,
        FulfilmentMode = config.FulfilmentMode,
        Components = config.Components
            .Select(part => new ProductBundleComponentInputDto { ComponentProductId = part.ComponentProductId, Quantity = part.Quantity, SortOrder = part.SortOrder })
            .ToList()
    };

    private async Task ShouldContainAsync(params (Product Product, int Quantity)[] expected)
    {
        await using var db = _fixture.CreateDbContext();
        var parts = await db.ProductBundleComponents.AsNoTracking().Where(c => c.BundleProductId == _set.Id).ToListAsync();
        parts.Select(part => (part.ComponentProductId, part.Quantity)).ShouldBe(expected.Select(e => (e.Product.Id, e.Quantity)), ignoreOrder: true);
    }
}
