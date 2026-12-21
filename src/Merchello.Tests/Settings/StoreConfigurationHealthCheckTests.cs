using Merchello.Core;
using Merchello.Core.Data;
using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.BuiltIn;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Settings;

public class StoreConfigurationHealthCheckTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly MerchelloDbContext _db;

    public StoreConfigurationHealthCheckTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new MerchelloDbContext(options);
        _db.Database.EnsureCreated();
    }

    [Fact]
    public async Task ExecuteAsync_WhenCleanDevelopmentStore_ReturnsSuccess()
    {
        var check = CreateCheck(
            new MerchelloSettings { InstallSeedData = true },
            configValues: null,
            environmentName: Environments.Development);

        var result = await check.ExecuteAsync(CancellationToken.None);

        result.Status.ShouldBe(HealthCheckStatus.Success);
        result.AffectedCount.ShouldBe(0);
    }

    [Fact]
    public async Task ExecuteAsync_WhenDigitalProductsExistWithoutValidDownloadSecret_ReturnsError()
    {
        var taxGroup = new Merchello.Core.Accounting.Models.TaxGroup { Name = "Digital", TaxPercentage = 0m };
        var productType = new ProductType { Name = "Digital", Alias = "digital" };
        _db.TaxGroups.Add(taxGroup);
        _db.ProductTypes.Add(productType);
        _db.RootProducts.Add(new ProductRoot
        {
            RootName = "E-Book",
            RootUrl = "ebook",
            TaxGroup = taxGroup,
            ProductType = productType,
            IsDigitalProduct = true
        });
        await _db.SaveChangesAsync();

        var check = CreateCheck(
            new MerchelloSettings { DownloadTokenSecret = "too-short" },
            configValues: null,
            environmentName: Environments.Production);

        var result = await check.ExecuteAsync(CancellationToken.None);
        var details = await check.GetDetailPageAsync(1, 20, CancellationToken.None);

        result.Status.ShouldBe(HealthCheckStatus.Error);
        details.Items.ShouldContain(i =>
            i.Name.Contains("Download Signing Secret", StringComparison.OrdinalIgnoreCase) &&
            i.Description!.Contains("DownloadTokenSecret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExecuteAsync_WhenProductionHasInstallSeedDataAndTestModePaymentProvider_FlagsBoth()
    {
        _db.ProviderConfigurations.Add(new PaymentProviderSetting
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Stripe,
            DisplayName = "Stripe",
            IsEnabled = true,
            IsTestMode = true
        });
        await _db.SaveChangesAsync();

        var check = CreateCheck(
            new MerchelloSettings { InstallSeedData = true },
            configValues: null,
            environmentName: Environments.Production);

        var result = await check.ExecuteAsync(CancellationToken.None);
        var details = await check.GetDetailPageAsync(1, 20, CancellationToken.None);

        result.Status.ShouldBe(HealthCheckStatus.Warning);
        result.AffectedCount.ShouldBe(2);
        details.Items.ShouldContain(i => i.Description!.Contains("InstallSeedData", StringComparison.OrdinalIgnoreCase));
        details.Items.ShouldContain(i => i.Name.Contains("Test Mode", StringComparison.OrdinalIgnoreCase) && i.Description!.Contains("Stripe"));
    }

    [Fact]
    public async Task ExecuteAsync_WhenPersistedStoreAndLingeringAppSettingsMerchantKeysExist_ReturnsWarning()
    {
        _db.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = "default",
            StoreName = "Live Store"
        });
        await _db.SaveChangesAsync();

        var check = CreateCheck(
            new MerchelloSettings(),
            configValues: new Dictionary<string, string?>
            {
                ["Merchello:DisplayPricesIncTax"] = "true",
                ["Merchello:Store:Name"] = "Old AppSettings Store",
                ["Merchello:EnableCheckout"] = "true" // infra key — must NOT be flagged
            },
            environmentName: Environments.Production);

        var result = await check.ExecuteAsync(CancellationToken.None);
        var details = await check.GetDetailPageAsync(1, 20, CancellationToken.None);

        result.Status.ShouldBe(HealthCheckStatus.Warning);
        result.AffectedCount.ShouldBe(1);
        var item = details.Items.ShouldHaveSingleItem();
        item.Description.ShouldNotBeNull();
        item.Description!.ShouldContain("Merchello:DisplayPricesIncTax");
        item.Description.ShouldContain("Merchello:Store:Name");
        item.Description.ShouldNotContain("EnableCheckout");
    }

    [Fact]
    public async Task ExecuteAsync_WhenPaymentProviderRowHasNullIsTestMode_DoesNotThrow()
    {
        var provider = new PaymentProviderSetting
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Stripe,
            DisplayName = "Stripe Legacy",
            IsEnabled = true,
            IsTestMode = false
        };
        _db.ProviderConfigurations.Add(provider);
        await _db.SaveChangesAsync();

        // Simulate a legacy/partial TPH row where the nullable SQL IsTestMode column is NULL.
        await _db.Database.ExecuteSqlRawAsync(
            "UPDATE merchelloProviderConfigurations SET IsTestMode = NULL WHERE Id = {0}",
            provider.Id);

        var check = CreateCheck(
            new MerchelloSettings(),
            configValues: null,
            environmentName: Environments.Production);

        var result = await check.ExecuteAsync(CancellationToken.None);

        result.Status.ShouldBe(HealthCheckStatus.Success);
        result.AffectedCount.ShouldBe(0);
    }

    private StoreConfigurationHealthCheck CreateCheck(
        MerchelloSettings settings,
        Dictionary<string, string?>? configValues,
        string environmentName)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues ?? new Dictionary<string, string?>())
            .Build();

        var envMock = new Mock<IHostEnvironment>();
        envMock.SetupGet(e => e.EnvironmentName).Returns(environmentName);

        return new StoreConfigurationHealthCheck(
            CreateScopeProvider(_db),
            Options.Create(settings),
            configuration,
            envMock.Object);
    }

    private static IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(MerchelloDbContext db)
    {
        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<It.IsAnyType>>>()))
                    .Returns(new InvocationFunc(invocation =>
                    {
                        var del = (Delegate)invocation.Arguments[0]!;
                        return del.DynamicInvoke(db)!;
                    }));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
                    .Returns((Func<MerchelloDbContext, Task<bool>> func) => func(db));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<string>>>>()))
                    .Returns((Func<MerchelloDbContext, Task<List<string>>> func) => func(db));
                scopeMock.Setup(s => s.Complete()).Returns(true);
                return scopeMock.Object;
            });

        return scopeProviderMock.Object;
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }
}
