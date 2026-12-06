using Merchello.Controllers;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

public class SettingsApiControllerTests
{
    [Fact]
    public async Task GetStoreConfiguration_ReturnsConfigurationPayload()
    {
        var expected = new StoreConfigurationDto
        {
            StoreKey = "default",
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Acme Store"
            }
        };

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(x => x.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        storeSettingsService
            .Setup(x => x.GetRuntimeSettings())
            .Returns(new MerchelloStoreRuntimeSettings());

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            storeSettingsService.Object);

        var result = await controller.GetStoreConfiguration(CancellationToken.None);
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<StoreConfigurationDto>();

        dto.StoreKey.ShouldBe("default");
        dto.Store.Name.ShouldBe("Acme Store");
        storeSettingsService.Verify(
            x => x.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SaveStoreConfiguration_ReturnsBadRequest_WhenServiceReturnsErrors()
    {
        var payload = new StoreConfigurationDto();
        var failedResult = new CrudResult<StoreConfigurationDto>
        {
            Messages =
            [
                new ResultMessage
                {
                    Message = "Configuration is required.",
                    ResultMessageType = ResultMessageType.Error
                }
            ]
        };

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(x => x.SaveStoreConfigurationAsync(payload, It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedResult);
        storeSettingsService
            .Setup(x => x.GetRuntimeSettings())
            .Returns(new MerchelloStoreRuntimeSettings());

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            storeSettingsService.Object);

        var result = await controller.SaveStoreConfiguration(payload, CancellationToken.None);
        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task SaveStoreConfiguration_ReturnsSavedConfiguration_WhenServiceSucceeds()
    {
        var payload = new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Updated Store"
            }
        };

        var saved = new StoreConfigurationDto
        {
            StoreKey = "default",
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Updated Store"
            }
        };

        var serviceResult = new CrudResult<StoreConfigurationDto>
        {
            ResultObject = saved
        };

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(x => x.SaveStoreConfigurationAsync(payload, It.IsAny<CancellationToken>()))
            .ReturnsAsync(serviceResult);
        storeSettingsService
            .Setup(x => x.GetRuntimeSettings())
            .Returns(new MerchelloStoreRuntimeSettings());

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            storeSettingsService.Object);

        var result = await controller.SaveStoreConfiguration(payload, CancellationToken.None);
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<StoreConfigurationDto>();

        dto.Store.Name.ShouldBe("Updated Store");
    }

    [Fact]
    public void GetProductOptionSettings_DeduplicatesBoundAliases()
    {
        // Simulates .NET options binding appending configured arrays to default-initialized arrays.
        var settings = Options.Create(new MerchelloSettings
        {
            OptionTypeAliases = ["colour", "size", "material", "pattern", "colour", "size", "material", "pattern"],
            OptionUiAliases = ["dropdown", "colour", "image", "checkbox", "radiobutton", "dropdown", "colour", "image", "checkbox", "radiobutton"]
        });

        var controller = CreateController(settings, new ConfigurationBuilder().Build());

        var result = controller.GetProductOptionSettings().ShouldBeOfType<OkObjectResult>();
        var dto = result.Value.ShouldBeOfType<ProductOptionSettingsDto>();

        dto.OptionTypeAliases.ShouldBe(["colour", "size", "material", "pattern"]);
        dto.OptionUiAliases.ShouldBe(["dropdown", "colour", "image", "checkbox", "radiobutton"]);
    }

    [Fact]
    public void GetProductOptionSettings_PrefersConfiguredAliasesOverBoundAppendedDefaults()
    {
        // Simulate a bound value polluted by default-initialized arrays.
        var settings = Options.Create(new MerchelloSettings
        {
            OptionTypeAliases = ["colour", "size", "material", "pattern", "finish"],
            OptionUiAliases = ["dropdown", "colour", "image", "checkbox", "radiobutton", "chips"]
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Merchello:OptionTypeAliases:0"] = "finish",
                ["Merchello:OptionTypeAliases:1"] = "texture",
                ["Merchello:OptionUiAliases:0"] = "chips"
            })
            .Build();

        var controller = CreateController(settings, config);

        var result = controller.GetProductOptionSettings().ShouldBeOfType<OkObjectResult>();
        var dto = result.Value.ShouldBeOfType<ProductOptionSettingsDto>();

        dto.OptionTypeAliases.ShouldBe(["finish", "texture"]);
        dto.OptionUiAliases.ShouldBe(["chips"]);
    }

    [Fact]
    public async Task GetSettings_ReturnsRuntimeCurrencyModeAndSetupState()
    {
        var defaultWarehouseId = Guid.NewGuid();
        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                StoreMode = StoreMode.Simple,
                DefaultWarehouseId = defaultWarehouseId,
                SetupCompleted = true,
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    DefaultShippingCountry = "GB",
                    InvoiceNumberPrefix = "UK-",
                    LowStockThreshold = 4
                }
            });

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            storeSettingsService.Object);

        var result = await controller.GetSettings(CancellationToken.None);
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<StoreSettingsDto>();

        dto.CurrencyCode.ShouldBe("GBP");
        dto.CurrencySymbol.ShouldBe("£");
        dto.DefaultShippingCountry.ShouldBe("GB");
        dto.StoreMode.ShouldBe("simple");
        dto.IsSimpleMode.ShouldBeTrue();
        dto.DefaultWarehouseId.ShouldBe(defaultWarehouseId);
        dto.SetupCompleted.ShouldBeTrue();
        dto.InvoiceNumberPrefix.ShouldBe("UK-");
        dto.LowStockThreshold.ShouldBe(4);
    }

    [Fact]
    public async Task SwitchStoreMode_ReturnsBadRequest_WhenModeIsInvalid()
    {
        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build());

        var result = await controller.SwitchStoreMode(
            new SwitchStoreModeDto { StoreMode = "invalid-mode" },
            CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task SwitchStoreMode_DelegatesToService_AndReturnsUpdatedConfiguration()
    {
        var updated = new StoreConfigurationDto
        {
            StoreKey = "default",
            Store = new StoreConfigurationStorePanelDto { StoreMode = "advanced" }
        };

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService
            .Setup(x => x.SwitchStoreModeAsync(StoreMode.Advanced, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<StoreConfigurationDto> { ResultObject = updated });

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            storeSettingsService.Object);

        var result = await controller.SwitchStoreMode(
            new SwitchStoreModeDto { StoreMode = "advanced" },
            CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<StoreConfigurationDto>();
        dto.Store.StoreMode.ShouldBe("advanced");
        storeSettingsService.Verify(
            x => x.SwitchStoreModeAsync(StoreMode.Advanced, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void GetCurrencies_ReturnsSupportedCurrenciesFromCurrencyService()
    {
        var currencyService = new Mock<ICurrencyService>();
        currencyService
            .Setup(x => x.GetSupportedCurrencies())
            .Returns([
                new CurrencyDto { Code = "GBP", Symbol = "£", DecimalPlaces = 2, Name = "British Pound" },
                new CurrencyDto { Code = "USD", Symbol = "$", DecimalPlaces = 2, Name = "US Dollar" }
            ]);

        var controller = CreateController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            currencyService: currencyService.Object);

        var result = controller.GetCurrencies();
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var currencies = ok.Value.ShouldBeAssignableTo<IReadOnlyList<CurrencyDto>>();

        currencies.ShouldNotBeNull();
        currencies.Count.ShouldBe(2);
        currencies[0].Code.ShouldBe("GBP");
    }

    private static SettingsApiController CreateController(
        IOptions<MerchelloSettings> settings,
        IConfiguration configuration,
        IMerchelloStoreSettingsService? storeSettingsService = null,
        ICurrencyService? currencyService = null)
    {
        storeSettingsService ??= new Mock<IMerchelloStoreSettingsService>().Object;

        return new SettingsApiController(
            settings,
            configuration,
            new Mock<ILocalityCatalog>().Object,
            null!,
            storeSettingsService,
            new Mock<ILogger<SettingsApiController>>().Object,
            currencyService);
    }
}
