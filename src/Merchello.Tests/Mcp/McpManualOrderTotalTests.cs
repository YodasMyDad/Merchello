using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// A manual order of an AI agent: the total that staff approve, and that the agent may tell the buyer, is the total of the
/// order. The proposal shows it before the order exists.
/// </summary>
[Collection("Integration Tests")]
public class McpManualOrderTotalTests : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Email = "buyer@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly CreateManualOrderProposalHandler _handler;
    private MerchelloSettings _settings = null!;
    private (bool PricesIncludeTax, bool ShippingPricesIncludeTax, string Currency, string? HomeCountry, string? DefaultCountry) _before;
    private Guid _taxGroupId;

    public McpManualOrderTotalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _handler = new CreateManualOrderProposalHandler(
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<ITaxService>(),
            _fixture.GetService<IWarehouseService>(),
            _fixture.GetService<IMerchelloStoreSettingsService>());
    }

    public async Task InitializeAsync()
    {
        _settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        _before = (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.StoreCurrencyCode, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry);
        (_settings.StoreCurrencyCode, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry) = ("GBP", "GB", "GB");

        var data = _fixture.CreateDataBuilder();
        _taxGroupId = data.CreateTaxGroup("Standard", 20m).Id;
        var warehouse = data.CreateWarehouse("Main", "GB");
        data.CreateShippingOption("Van", warehouse, fixedCost: 5m);
        await data.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.StoreCurrencyCode, _settings.HomeTaxCountryCode, _settings.DefaultShippingCountry) = _before;
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync((RegisteredTaxProvider?)null);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(true, false, "GBP", 50, 2, 100, 16.67)]
    [InlineData(false, false, "GBP", 50, 2, 120, 20)]
    [InlineData(false, true, "GBP", 50, 2, 100, 0)]
    [InlineData(true, true, "GBP", 50, 2, 83.33, 0)]
    [InlineData(false, false, "JPY", 103, 1, 124, 21)]
    public async Task TheShownTotal_IsTheTotalOfTheOrder(
        bool pricesIncludeTax, bool isExempt, string currency, decimal price, int quantity, decimal total, decimal tax)
    {
        (_settings.PricesIncludeTax, _settings.StoreCurrencyCode) = (pricesIncludeTax, currency);
        if (isExempt)
        {
            await AddExemptBuyerAsync();
        }

        var staged = await StageAsync(price, quantity);

        var shown = staged.Preview.Metadata.ShouldNotBeNull();
        shown["estimatedTotal"].ShouldBe(total);
        shown["estimatedTax"].ShouldBe(tax);
        shown["pricesIncludeTax"].ShouldBe(pricesIncludeTax);
        staged.Summary.ShouldContain($"{total:0.00} {currency}");
        (await ShownTotalAsync(staged)).ShouldStartWith($"{total:0.00} {currency} ");

        var invoice = await ApplyAsync(staged);
        invoice.Total.ShouldBe(total);
        invoice.Tax.ShouldBe(tax);
    }

    [Fact]
    public async Task LookingAtAProposal_SavesNothing()
    {
        var staged = await StageAsync(50m, 2);
        await ShownTotalAsync(staged);

        (await _fixture.DbContext.Customers.CountAsync()).ShouldBe(0);
        (await _fixture.DbContext.Invoices.CountAsync()).ShouldBe(0);
    }

    /// <summary>A tax service may charge for every request, and a proposal is read many times.</summary>
    [Fact]
    public async Task ATaxService_IsNotAskedForAProposal_AndTheReviewerIsTold()
    {
        var provider = new Mock<ITaxProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("avalara", "Avalara", null, null, true, true));
        provider.Setup(p => p.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TaxCalculationResult.Failed("Not available"));
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider.Object, setting: null, configuration: null));

        var staged = await StageAsync(50m, 2);
        var shown = await ShownTotalAsync(staged);

        provider.Verify(p => p.CalculateOrderTaxAsync(It.IsAny<TaxCalculationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        shown.ShouldContain("Avalara");
        staged.Preview.Warnings.ShouldContain(w => w.Contains("Avalara"));
    }

    /// <summary>The database may find somebody else with almost the same address. Their terms are not those of the buyer.</summary>
    [Fact]
    public async Task ALookAlikeAddress_GivesNoTaxExemption()
    {
        await AddExemptBuyerAsync("büyer@example.com");

        (await StageAsync(50m, 2)).Preview.Metadata.ShouldNotBeNull()["estimatedTotal"].ShouldBe(120m);
    }

    [Fact]
    public async Task AnOrderThatCannotBeMade_IsRefusedBeforeStaffSeeIt()
    {
        await _fixture.DbContext.ShippingOptions.ExecuteDeleteAsync();

        var staged = await _handler.StageAsync(Context, Order(50m, 2));

        staged.Success.ShouldBeFalse();
        staged.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("no shipping options");
    }

    private static McpProposalStageContext Context => new()
    {
        CredentialKind = "oauth",
        CredentialId = Guid.NewGuid().ToString("D"),
        UserKey = Guid.NewGuid(),
        UserName = "Agent",
        CurrentUser = Mock.Of<IUser>(),
        BaseUrl = "https://shop.example.com"
    };

    private JsonElement Order(decimal price, int quantity) => JsonSerializer.SerializeToElement(new
    {
        billingAddress = new { name = "Ann", addressOne = "1 Road", townCity = "York", postalCode = "Y1", countryCode = "GB", email = Email },
        customItems = new[] { new { name = "Mug", price, quantity, taxGroupId = _taxGroupId, isPhysicalProduct = true } }
    });

    private async Task<McpStagedProposalData> StageAsync(decimal price, int quantity)
    {
        var staged = await _handler.StageAsync(Context, Order(price, quantity));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject.ShouldNotBeNull();
    }

    private async Task<string> ShownTotalAsync(McpStagedProposalData staged)
    {
        using var payload = JsonDocument.Parse(staged.PayloadJson);
        var state = (await _handler.ReadCurrentStateAsync(payload.RootElement)).ShouldNotBeNull();
        return state.Effects.Single(e => e.Field == "EstimatedTotal").NewValue.ShouldNotBeNull();
    }

    private async Task<Invoice> ApplyAsync(McpStagedProposalData staged)
    {
        var applied = await _handler.ExecuteAsync(
            new McpActionProposal { PayloadJson = staged.PayloadJson },
            new McpProposalExecuteContext { UserKey = Guid.NewGuid(), UserName = "Admin", CurrentUser = Mock.Of<IUser>(), BaseUrl = "https://shop.example.com" });
        applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
        return await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync();
    }

    private async Task AddExemptBuyerAsync(string email = Email)
    {
        _fixture.DbContext.Customers.Add(new Customer { Email = email, FirstName = "Ann", TaxExempt = true, TaxExemptionNumber = "X1" });
        await _fixture.DbContext.SaveChangesAsync();
    }
}
