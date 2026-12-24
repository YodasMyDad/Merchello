using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>Settings where "not in the file", "none" and a value are three different things.</summary>
[Collection("Integration Tests")]
public class ConfigSyncCarriedSettingsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true);
    private readonly Mock<IEmailAttachmentResolver> _attachments = new();
    private readonly Mock<IEmailTemplateDiscoveryService> _templateFiles = new();

    public ConfigSyncCarriedSettingsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _attachments.Setup(x => x.ValidateAliases(It.IsAny<IEnumerable<string>>(), It.IsAny<string>()))
            .Returns((IEnumerable<string> aliases, string _) => aliases.Where(a => a != "order-invoice-pdf").ToList());
        _templateFiles.Setup(x => x.TemplateExists("OrderConfirmation.cshtml")).Returns(true);
        _fixture.DbContext.MerchelloStores.Add(_store);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, "Inherit", null)]
    [InlineData(null, "excluded", false)]
    [InlineData(false, "Included", true)]
    public async Task Import_ShippingTaxOfAMarket(bool? before, string? inFile, bool? after)
    {
        var market = new Market { StoreId = _store.Id, Name = "EU", Alias = "eu", ShippingPricesIncludeTax = before };
        await AddAsync(market);
        var snapshot = await ExportAsync();
        snapshot.Markets.Single().ShippingTaxMode = inFile;

        await ImportAsync(snapshot);

        await using var db = _fixture.CreateDbContext();
        (await db.Markets.SingleAsync()).ShippingPricesIncludeTax.ShouldBe(after);
    }

    [Fact]
    public async Task Import_HomeTaxCountryThatTheSourceCleared_IsClearedOnTheTarget()
    {
        var cleared = await ExportAsync();
        await SetHomeCountryAsync("DE");
        await ImportAsync(cleared);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.MerchelloStores.SingleAsync()).HomeTaxCountryCode.ShouldBeNull();
        }

        await SetHomeCountryAsync("DE");
        cleared.StoreSettings!.HomeTaxCountryCode = null;
        await ImportAsync(cleared);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.MerchelloStores.SingleAsync()).HomeTaxCountryCode.ShouldBe("DE", "an older file does not say that it was cleared");
        }
    }

    [Fact]
    public async Task Import_EmailAttachments_AreCarried_AndMissingFilesAreNamed()
    {
        await AddAsync(CreateEmail("OrderConfirmation.cshtml", ["order-invoice-pdf"]));
        var snapshot = await ExportAsync();
        snapshot.EmailTemplates.Single().AttachmentAliases.ShouldBe(["order-invoice-pdf"]);

        snapshot.EmailTemplates.Single().AttachmentAliases = null;
        (await ImportAsync(snapshot)).Warnings.ShouldBeEmpty();
        (await GetAliasesAsync()).ShouldBe(["order-invoice-pdf"], "a file of an older version does not have the list");

        snapshot.EmailTemplates.Single().AttachmentAliases = ["order-invoice-pdf", "our-own-label"];
        snapshot.EmailTemplates.Single().TemplatePath = "OurOwn.cshtml";
        var warnings = (await ImportAsync(snapshot)).Warnings;
        warnings.Count.ShouldBe(2);
        warnings.ShouldContain(w => w.Contains("Email 'Order'") && w.Contains("'our-own-label'") && !w.Contains("order-invoice-pdf"));
        warnings.ShouldContain(w => w.Contains("'OurOwn.cshtml' does not exist on this site"));
        (await GetAliasesAsync()).ShouldBe(["order-invoice-pdf", "our-own-label"]);

        snapshot.EmailTemplates.Single().AttachmentAliases = [];
        await ImportAsync(snapshot);
        (await GetAliasesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Import_KeepsWhatBelongsToTheSite()
    {
        var logo = Guid.NewGuid();
        var snapshot = await ExportAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync();
            store.StoreEmail = "shop@example.com";
            store.Email.DefaultFromAddress = "shop@example.com";
            store.Ucp = new MerchelloStoreUcpSettings { PublicBaseUrl = "https://live.example", AllowedAgents = ["https://agent.example"], CapabilityOrder = false };
            store.StoreLogoMediaKey = logo;
            store.OrderStatusSigningSecret = "secret";
            store.StoreName = "Live shop";
            await db.SaveChangesAsync();
        }

        await ImportAsync(snapshot);

        await using var check = _fixture.CreateDbContext();
        var target = await check.MerchelloStores.SingleAsync();
        target.StoreName.ShouldBe("Live shop");
        target.StoreLogoMediaKey.ShouldBe(logo);
        target.StoreEmail.ShouldBe("shop@example.com");
        target.Email.DefaultFromAddress.ShouldBe("shop@example.com");
        target.Ucp.PublicBaseUrl.ShouldBe("https://live.example");
        target.Ucp.AllowedAgents.ShouldBe(["https://agent.example"]);
        target.Ucp.CapabilityOrder.ShouldBe(false);
        target.OrderStatusSigningSecret.ShouldBe("secret");
    }

    private static EmailConfiguration CreateEmail(string templatePath, List<string> attachments) => new()
    {
        Name = "Order", Topic = "order.created", TemplatePath = templatePath, AttachmentAliases = attachments
    };

    private async Task<List<string>> GetAliasesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.EmailConfigurations.SingleAsync()).AttachmentAliases;
    }

    private async Task SetHomeCountryAsync(string? code)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.SingleAsync()).HomeTaxCountryCode = code;
        await db.SaveChangesAsync();
    }

    private async Task AddAsync(object entity)
    {
        await using var db = _fixture.CreateDbContext();
        db.Add(entity);
        await db.SaveChangesAsync();
    }

    private async Task<StoreConfigSnapshotDto> ExportAsync()
    {
        using var scope = _fixture.CreateScope();
        return await CreateService(scope).ExportAsync();
    }

    private async Task<ConfigSyncDiffResultDto> ImportAsync(StoreConfigSnapshotDto snapshot)
    {
        using var scope = _fixture.CreateScope();
        var result = await CreateService(scope).ImportAsync(new ConfigSyncImportRequestDto { Snapshot = snapshot, DryRun = false });
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }

    private StoreConfigSyncService CreateService(IServiceScope scope) =>
        ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, _attachments.Object, _templateFiles.Object);
}
