using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Http;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The handlers that save more than once stop halfway, because somebody else changes something just before the save or
/// because a service fails.
/// The person has to read exactly what is in the database.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalPartialSaveTests(MerchelloHttpFixture site)
{
    private readonly McpProposalReviewHost _host = new(site);
    private readonly string _name = $"Partial {Guid.NewGuid().ToString("N")[..12]}";

    [Fact]
    public async Task ManyProducts()
    {
        var first = await ProductAsync("First");
        var second = await ProductAsync("Second");

        var error = await StoppedAsync(
            McpActionKind.BulkCatalogUpdate,
            new { productIds = new[] { first, second }, priceAdjustment = new { mode = "set", value = 30 } },
            () => _host.QueryAsync(db => db.Products.Where(p => p.Id == second).ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, 12m))));

        Line(error, "These changes were saved:").ShouldContain("First");
        Line(error, "These changes were not saved:").ShouldContain("Second");
        (await PriceAsync(first)).ShouldBe(30m);
        (await PriceAsync(second)).ShouldBe(12m);
    }

    [Fact]
    public async Task NewProductWithVariants_StaysADraft()
    {
        var sku = $"P-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        await SeedAsync(d =>
        {
            d.CreateTaxGroup(_name, 20m);
            d.CreateProductType(_name);
        });

        var error = await StoppedAsync(
            McpActionKind.CreateProduct,
            new
            {
                rootName = _name, sku, price = 5m, taxGroupName = _name, productTypeName = _name,
                options = new[] { new { name = "Size", isVariant = true, values = new[] { new { name = "Small" }, new { name = "Large" } } } }
            },
            proposal => _host.ApplyAsync<IProductService>(proposal, nameof(IProductService.UpdateVariant), () => throw new TimeoutException()));

        Line(error, "These changes were saved:").ShouldContain($"product '{_name}' as a draft that is not in the shop");
        Line(error, "These changes were not saved:").ShouldContain("showing the product in the shop");
        (await _host.QueryAsync(db => db.RootProducts.Where(r => r.RootName == _name).Select(r => r.Status).SingleAsync())).ShouldBe(ProductStatus.Draft);

        // Asking again would make the product twice
        var again = await _host.StageAsync(McpActionKind.CreateProduct, new { rootName = _name, price = 5m, taxGroupName = _name, productTypeName = _name });
        again.Preview!.Warnings.ShouldContain(w => w.Contains("stopped halfway") && w.Contains(_name));
    }

    [Fact]
    public async Task PriceList()
    {
        var product = await ProductAsync("Gone");

        var error = await StoppedAsync(
            McpActionKind.ManagePriceList,
            new { name = _name, currencyCode = "EUR", entries = new[] { new { productId = product, price = 3m } } },
            proposal => _host.ApplyAsync<IPriceListService>(proposal, nameof(IPriceListService.UpsertEntriesAsync), () => throw new TimeoutException()));

        Line(error, "These changes were saved:").ShouldContain($"price list '{_name}'");
        // After an exception nobody knows whether the service had saved
        Line(error, "It is not certain whether this change was saved:").ShouldContain("1 price(s)");
        (await _host.QueryAsync(db => db.PriceLists.CountAsync(p => p.Name == _name))).ShouldBe(1);
    }

    [Fact]
    public async Task FilterGroup()
    {
        await _host.ChangeAsync(McpActionKind.ManageFilterGroup, new { name = _name, filters = new[] { new { name = "Red" } } });
        var group = await _host.QueryAsync(db => db.ProductFilterGroups.AsNoTracking().Include(g => g.Filters).SingleAsync(g => g.Name == _name));
        var filterId = group.Filters.Single().Id;

        var error = await StoppedAsync(
            McpActionKind.ManageFilterGroup,
            new { id = group.Id, name = $"{_name} new", filters = new[] { new { id = filterId, name = "Crimson" } } },
            () => _host.QueryAsync(db => db.ProductFilters.Where(f => f.Id == filterId).ExecuteDeleteAsync()));

        Line(error, "These changes were saved:").ShouldContain($"filter group '{_name} new'");
        Line(error, "These changes were not saved:").ShouldContain("filter 'Crimson'");
    }

    [Fact]
    public async Task Tax()
    {
        await _host.ChangeAsync(McpActionKind.TaxSetup, new { taxGroups = new[] { new { name = _name, taxPercentage = 5m } } });
        var groupId = await _host.QueryAsync(db => db.TaxGroups.Where(g => g.Name == _name).Select(g => g.Id).SingleAsync());

        var error = await StoppedAsync(
            McpActionKind.TaxSetup,
            new
            {
                taxGroups = new[] { new { name = $"{_name} new", taxPercentage = 7m } },
                shippingTaxOverrides = new[] { new { countryCode = "PT", shippingTaxGroupId = groupId } }
            },
            () => _host.QueryAsync(db => db.TaxGroups.Where(g => g.Id == groupId).ExecuteDeleteAsync()));

        Line(error, "These changes were saved:").ShouldContain($"tax group '{_name} new'");
        Line(error, "These changes were saved:").ShouldNotContain("shipping tax override");
        Line(error, "These changes were not saved:").ShouldContain("shipping tax override for PT");
    }

    [Fact]
    public async Task WarehouseAndShipping()
    {
        Guid warehouseId = default;
        Guid optionId = default;
        await SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse(_name, "GB");
            warehouseId = warehouse.Id;
            optionId = data.CreateShippingOption("Courier", warehouse, fixedCost: 6m).Id;
        });

        var error = await StoppedAsync(
            McpActionKind.WarehouseAndShippingSetup,
            new { warehouse = new { id = warehouseId, name = $"{_name} new" }, shippingOptions = new[] { new { id = optionId, fixedCost = 9m } } },
            () => _host.QueryAsync(db => db.ShippingOptions.Where(o => o.Id == optionId).ExecuteDeleteAsync()));

        Line(error, "These changes were saved:").ShouldContain($"{_name} new");
        Line(error, "These changes were not saved:").ShouldContain("shipping option");
    }

    /// <summary>Applies the proposal while <paramref name="meanwhile"/> happens and returns the message for the person.</summary>
    [Fact]
    public async Task StoreSetup_ThatStops_NamesWhatIsThere()
    {
        var scenario = McpProposalScenarios.All.Single(x => x.Name == "store setup");
        await scenario.PrepareAsync(_host);

        // The setup saves the tax group first. A record with that name stands for a setup that stopped after it.
        var error = await StoppedAsync(
            McpActionKind.StoreSetup,
            new
            {
                storeMode = "advanced", storeName = _name, storeCurrencyCode = await McpProposalScenarios.PossibleCurrencyAsync(_host), defaultShippingCountry = "GB",
                taxGroupName = _name, taxRate = 20, warehouseName = _name, shippingRegionMode = "domestic"
            },
            proposal => _host.ApplyAsync<IStoreSetupService>(proposal, nameof(IStoreSetupService.CompleteSetupAsync), () =>
            {
                site.SeedAsync(d => d.CreateTaxGroup(_name, 20m)).GetAwaiter().GetResult();
                throw new TimeoutException();
            }));

        Line(error, "These changes were saved:").ShouldBe($"These changes were saved: tax group '{_name}'.");
        Line(error, "These changes were not saved:").ShouldContain("details of the store");
    }

    [Fact]
    public async Task StoreSetup_WithoutTheSampleData_SaysSo()
    {
        await using var scope = site.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var status = await services.GetRequiredService<IStoreSetupService>().GetSetupStatusAsync();
        status.StoreName = _name;
        status.SetupCompleted = true;
        var setup = new Mock<IStoreSetupService>();
        setup.Setup(s => s.GetSetupStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(status);
        setup.Setup(s => s.CompleteSetupAsync(It.IsAny<CompleteStoreSetupDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<CompleteStoreSetupResultDto>
            {
                ResultObject = new CompleteStoreSetupResultDto { Success = true, SampleDataWarning = "The sample data stopped." }
            });
        var handler = ActivatorUtilities.CreateInstance<StoreSetupProposalHandler>(services, setup.Object);
        var context = new McpProposalExecuteContext
        {
            UserKey = Guid.NewGuid(), UserName = "Ann", BaseUrl = "https://localhost", CurrentUser = Mock.Of<IUser>()
        };

        var result = await handler.ExecuteAsync(
            new McpActionProposal { PayloadJson = $$"""{"storeName":"{{_name}}","installSampleData":true}""" },
            context);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message == "The sample data stopped.");
        var progress = context.Progress.Describe(isCertain: true);
        Line(progress, "These changes were saved:").ShouldContain("details of the store");
        Line(progress, "These changes were not saved:").ShouldContain("sample data");
    }

    private Task<string> StoppedAsync(McpActionKind kind, object arguments, Func<Task> meanwhile) =>
        StoppedAsync(kind, arguments, proposal => _host.ApplyAsync(proposal, meanwhile));

    private async Task<string> StoppedAsync(
        McpActionKind kind,
        object arguments,
        Func<McpProposalDetailDto, Task<McpProposalExecutionResult>> applyAsync)
    {
        var result = await applyAsync(await _host.StageAsync(kind, arguments));

        result.Succeeded.ShouldBeFalse();
        result.ErrorCode.ShouldBeOneOf("execution_partly_saved", "execution_exception");
        result.ErrorMessage!.ShouldContain("Check the records before you ask for a new proposal");
        return result.ErrorMessage!;
    }

    private static string Line(string message, string start) =>
        message.Split('\n').SingleOrDefault(l => l.StartsWith(start, StringComparison.Ordinal)).ShouldNotBeNull(message);

    private Task<decimal> PriceAsync(Guid productId) =>
        _host.QueryAsync(db => db.Products.Where(p => p.Id == productId).Select(p => p.Price).SingleAsync());

    private Task SeedAsync(Action<TestDataBuilder> seed) => _host.SeedAsync(seed);

    private async Task<Guid> ProductAsync(string name)
    {
        Guid id = default;
        await SeedAsync(data =>
        {
            var product = data.CreateProduct(name, data.CreateProductRoot($"{_name} {name}"), 10m);
            product.Sku = $"{_name} {name}";
            id = product.Id;
        });
        return id;
    }
}
