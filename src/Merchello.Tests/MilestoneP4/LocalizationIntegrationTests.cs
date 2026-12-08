using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MilestoneP4;

[Collection("Integration Tests")]
public class LocalizationIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICatalogLocalizationService _localizationService;
    private readonly ICheckoutLocalizationService _checkoutLocalizationService;

    public LocalizationIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _localizationService = _fixture.GetService<ICatalogLocalizationService>();
        _checkoutLocalizationService = _fixture.GetService<ICheckoutLocalizationService>();
    }

    [Fact]
    public async Task SingleLanguageDefault_ReturnsIsMultiLanguageFalse_AndTwoUmbracoLanguagesActivatesMultiLanguage()
    {
        // Default fixture without ILanguageService => single language (hidden UI on single-language sites!)
        var defaultOverview = await _localizationService.GetConfiguredLanguagesAsync();
        defaultOverview.IsMultiLanguage.ShouldBeFalse();
        defaultOverview.Languages.Count.ShouldBe(1);

        // With 2 Umbraco languages configured => multi-language activates
        var enLang = new Mock<ILanguage>();
        enLang.SetupGet(l => l.IsoCode).Returns("en-US");
        enLang.SetupGet(l => l.CultureName).Returns("English (United States)");
        enLang.SetupGet(l => l.IsDefault).Returns(true);

        var daLang = new Mock<ILanguage>();
        daLang.SetupGet(l => l.IsoCode).Returns("da-DK");
        daLang.SetupGet(l => l.CultureName).Returns("Danish (Denmark)");
        daLang.SetupGet(l => l.IsDefault).Returns(false);

        var langServiceMock = new Mock<ILanguageService>();
        langServiceMock.Setup(s => s.GetAllAsync()).ReturnsAsync([enLang.Object, daLang.Object]);

        var multiService = new CatalogLocalizationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<LocalizationTranslationFactory>(),
            _fixture.GetService<ICacheService>(),
            langServiceMock.Object);

        var overview = await multiService.GetConfiguredLanguagesAsync();
        overview.IsMultiLanguage.ShouldBeTrue();
        overview.DefaultCulture.ShouldBe("en-US");
        overview.Languages.Select(l => l.IsoCode).ShouldBe(["en-US", "da-DK"]);
    }

    [Fact]
    public async Task AllSevenTranslationTables_RoundTripCrud_LocalizedUrlLookup_AndHreflangAlternates()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("EU WH", "DK");
        var taxGroup = builder.CreateTaxGroup("DK VAT", 25m);
        var collection = builder.CreateProductCollection("Outerwear");
        var filterGroup = new ProductFilterGroup { Id = Guid.NewGuid(), Name = "Color" };
        var filter = new ProductFilter { Id = Guid.NewGuid(), Name = "Blue", ProductFilterGroupId = filterGroup.Id, ParentGroup = filterGroup };
        _fixture.DbContext.ProductFilterGroups.Add(filterGroup);
        _fixture.DbContext.ProductFilters.Add(filter);
        var shippingOption = builder.CreateShippingOption("Express Delivery", warehouse, fixedCost: 15m);
        var productRoot = builder.CreateProductRoot("Blue Jacket", taxGroup);
        productRoot.RootUrl = "blue-jacket";
        var optionId = Guid.NewGuid();
        var optionValueId = Guid.NewGuid();
        await builder.SaveChangesAsync();

        // 1-3: ProductRoot + ProductOption + ProductOptionValue translations
        var savedProduct = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = productRoot.Id,
            Culture = "da-DK",
            RootName = "Blå Jakke",
            RootUrl = "/blaa-jakke/",
            PageTitle = "Blå Jakke | Butik",
            MetaDescription = "Varm vinterjakke",
            Description = "<p>Dansk beskrivelse</p>",
            OptionTranslations = [new OptionTranslationItemDto { ProductOptionId = optionId, Name = "Størrelse" }],
            OptionValueTranslations = [new OptionValueTranslationItemDto { ProductOptionValueId = optionValueId, Name = "Stor", FullName = "Størrelse: Stor" }]
        });
        savedProduct.Success.ShouldBeTrue();

        var loadedProduct = await _localizationService.GetProductRootTranslationAsync(productRoot.Id, "da-DK");
        loadedProduct.ShouldNotBeNull();
        loadedProduct.RootName.ShouldBe("Blå Jakke");
        loadedProduct.RootUrl.ShouldBe("blaa-jakke");
        loadedProduct.OptionTranslations.Single().Name.ShouldBe("Størrelse");
        loadedProduct.OptionValueTranslations.Single().FullName.ShouldBe("Størrelse: Stor");

        // Translated cultures list
        var cultures = await _localizationService.GetTranslatedCulturesForProductRootAsync(productRoot.Id);
        cultures.ShouldBe(["da-DK"]);

        // Localized URL routing lookup (exact culture AND neutral culture prefix "da")
        var byExact = await _localizationService.ResolveProductRootIdByLocalizedUrlAsync("da-DK", "blaa-jakke");
        byExact.ShouldBe(productRoot.Id);
        var byNeutral = await _localizationService.ResolveProductRootIdByLocalizedUrlAsync("da", "blaa-jakke");
        byNeutral.ShouldBe(productRoot.Id);

        // Hreflang alternates
        var alternates = await _localizationService.GetAlternateUrlsForProductRootAsync(productRoot.Id, "blue-jacket");
        alternates.ShouldContain(a => a.Culture == "en-US" && a.Url == "/blue-jacket");
        alternates.ShouldContain(a => a.Culture == "da-DK" && a.Url == "/da/blaa-jakke");

        // 4: Collection translation
        var colSave = await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection.Id,
            Culture = "da-DK",
            Name = "Overtøj"
        });
        colSave.Success.ShouldBeTrue();
        (await _localizationService.GetCollectionTranslationAsync(collection.Id, "da-DK"))!.Name.ShouldBe("Overtøj");

        // 5: Filter translation
        var filterSave = await _localizationService.SaveFilterTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = filter.Id,
            Culture = "da-DK",
            Name = "Blå"
        });
        filterSave.Success.ShouldBeTrue();
        (await _localizationService.GetFilterTranslationAsync(filter.Id, "da-DK"))!.Name.ShouldBe("Blå");

        // 6: ShippingOption translation
        var shipSave = await _localizationService.SaveShippingOptionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = shippingOption.Id,
            Culture = "da-DK",
            Name = "Ekspreslevering"
        });
        shipSave.Success.ShouldBeTrue();
        (await _localizationService.GetShippingOptionTranslationAsync(shippingOption.Id, "da-DK"))!.Name.ShouldBe("Ekspreslevering");

        // 7: EmailConfiguration translation (with neutral culture fallback "da" -> "da-DK")
        var emailConfig = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Confirmation",
            Topic = "order.created",
            SubjectExpression = "Order {{invoice.invoiceNumber}} confirmed",
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            Enabled = true
        };
        _fixture.DbContext.EmailConfigurations.Add(emailConfig);
        await _fixture.DbContext.SaveChangesAsync();

        var emailSave = await _localizationService.SaveEmailTranslationAsync(new EmailConfigurationTranslationDto
        {
            EmailConfigurationId = emailConfig.Id,
            Culture = "da-DK",
            SubjectExpression = "Ordrebekræftelse {{invoice.invoiceNumber}}",
            TemplatePath = "OrderConfirmation.da.cshtml"
        });
        emailSave.Success.ShouldBeTrue();

        var resolvedEmail = await _localizationService.GetEmailTranslationAsync(emailConfig.Id, "da");
        resolvedEmail.ShouldNotBeNull();
        resolvedEmail.SubjectExpression.ShouldBe("Ordrebekræftelse {{invoice.invoiceNumber}}");
        resolvedEmail.TemplatePath.ShouldBe("OrderConfirmation.da.cshtml");
    }

    [Fact]
    public async Task CheckoutLocalizationService_SupportsBuiltInBundles_AndUmbracoDictionaryOverrides()
    {
        var en = await _checkoutLocalizationService.GetLocalizedStringsAsync("en-US");
        en["checkout.delivery"].ShouldBe("Delivery");
        en["checkout.payNow"].ShouldBe("Pay now");

        var da = await _checkoutLocalizationService.GetLocalizedStringsAsync("da-DK");
        da["checkout.delivery"].ShouldBe("Levering");
        da["checkout.payNow"].ShouldBe("Betal nu");

        var de = await _checkoutLocalizationService.GetLocalizedStringsAsync("de-DE");
        de["checkout.delivery"].ShouldBe("Lieferung");

        var nl = await _checkoutLocalizationService.GetLocalizedStringsAsync("nl-NL");
        nl["checkout.delivery"].ShouldBe("Bezorging");

        var fr = await _checkoutLocalizationService.GetLocalizedStringsAsync("fr-FR");
        fr["checkout.delivery"].ShouldBe("Livraison");

        var es = await _checkoutLocalizationService.GetLocalizedStringsAsync("es-ES");
        es["checkout.delivery"].ShouldBe("Entrega");

        // Umbraco IDictionaryItemService overrides take precedence over built-in bundles
        var rootKey = Guid.NewGuid();
        var rootItem = new Mock<IDictionaryItem>();
        rootItem.SetupGet(i => i.Key).Returns(rootKey);
        rootItem.SetupGet(i => i.ItemKey).Returns("Merchello");

        var dictTranslation = new Mock<IDictionaryTranslation>();
        dictTranslation.SetupGet(t => t.LanguageIsoCode).Returns("da-DK");
        dictTranslation.SetupGet(t => t.Value).Returns("Leveringsadresse (Custom)");

        var dictItem = new Mock<IDictionaryItem>();
        dictItem.SetupGet(i => i.ItemKey).Returns("Merchello.checkout.delivery");
        dictItem.SetupGet(i => i.Translations).Returns([dictTranslation.Object]);

        var dictServiceMock = new Mock<IDictionaryItemService>();
        dictServiceMock.Setup(s => s.GetAtRootAsync()).ReturnsAsync([rootItem.Object]);
        dictServiceMock.Setup(s => s.GetDescendantsAsync(rootKey)).ReturnsAsync([dictItem.Object]);

        var customService = new CheckoutLocalizationService(dictServiceMock.Object);
        var customDa = await customService.GetLocalizedStringsAsync("da-DK");
        customDa["checkout.delivery"].ShouldBe("Leveringsadresse (Custom)");
        // Unoverridden key still uses Danish built-in bundle
        customDa["checkout.payNow"].ShouldBe("Betal nu");
    }
}
