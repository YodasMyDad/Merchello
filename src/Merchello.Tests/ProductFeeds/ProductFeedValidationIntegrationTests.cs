using Merchello.Core;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

[Collection("Integration Tests")]
public class ProductFeedValidationIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProductFeedValidationIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ValidateAsync_MissingImageLink_ReturnsMissingRequiredFieldIssue()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: false);
        var productId = Guid.NewGuid();

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(
                    BuildItemXml(
                        productId,
                        includeImageLink: false)),
                ItemCount = 1,
                Items =
                [
                    new ProductFeedGeneratedItem
                    {
                        ProductId = productId
                    }
                ]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto());

        result.ShouldNotBeNull();
        result!.Issues.ShouldContain(x =>
            x.Code == "missing_required_field" &&
            x.Field == "image_link" &&
            x.Severity == "error" &&
            x.ProductName == "Test Product");
    }

    [Fact]
    public async Task ValidateAsync_RequestedPreviewProductIds_ReturnsPreviewForExistingProduct()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: false);
        var productId = Guid.NewGuid();

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(
                    BuildItemXml(
                        productId,
                        includeImageLink: true,
                        title: "Preview Product",
                        price: "15.00 USD")),
                ItemCount = 1,
                Items =
                [
                    new ProductFeedGeneratedItem
                    {
                        ProductId = productId
                    }
                ]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto
        {
            PreviewProductIds = [productId]
        });

        result.ShouldNotBeNull();
        result!.ProductPreviews.Count.ShouldBe(1);
        result.ProductPreviews[0].ProductId.ShouldBe(productId.ToString());
        result.ProductPreviews[0].ProductName.ShouldBe("Preview Product");
        result.ProductPreviews[0].Title.ShouldBe("Preview Product");
        result.ProductPreviews[0].Price.ShouldBe("15.00 USD");
        result.ProductPreviews[0].Fields.ShouldContain(x =>
            x.Field == "title" &&
            x.Value == "Preview Product");
    }

    [Fact]
    public async Task ValidateAsync_UnknownRequestedPreviewProductIds_ReturnsMissingIds()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: false);
        var knownProductId = Guid.NewGuid();
        var unknownProductId = Guid.NewGuid();

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(
                    BuildItemXml(
                        knownProductId,
                        includeImageLink: true)),
                ItemCount = 1,
                Items =
                [
                    new ProductFeedGeneratedItem
                    {
                        ProductId = knownProductId
                    }
                ]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto
        {
            PreviewProductIds = [unknownProductId]
        });

        result.ShouldNotBeNull();
        result!.ProductPreviews.ShouldBeEmpty();
        result.MissingRequestedProductIds.ShouldContain(unknownProductId.ToString());
    }

    [Fact]
    public async Task ValidateAsync_GeneratorWarnings_IncludesWarningsInValidationResponse()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: false);
        var productId = Guid.NewGuid();

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(
                    BuildItemXml(
                        productId,
                        includeImageLink: true)),
                ItemCount = 1,
                Warnings = ["Product warning"],
                Items =
                [
                    new ProductFeedGeneratedItem
                    {
                        ProductId = productId
                    }
                ]
            },
            promotionResult: new ProductPromotionFeedGenerationResult
            {
                Xml = "<rss version=\"2.0\"><channel></channel></rss>",
                PromotionCount = 0,
                Warnings = ["Promotion warning"]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto());

        result.ShouldNotBeNull();
        result!.Warnings.ShouldContain("Product warning");
        result.Warnings.ShouldContain("Promotion warning");
        result.WarningCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task ValidateAsync_CountryTaxModeMismatch_AddsFeedLevelWarning()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: true);
        var productId = Guid.NewGuid();

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(
                    BuildItemXml(
                        productId,
                        includeImageLink: true)),
                ItemCount = 1,
                Items =
                [
                    new ProductFeedGeneratedItem
                    {
                        ProductId = productId
                    }
                ]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto());

        result.ShouldNotBeNull();
        result!.Warnings.ShouldContain(x =>
            x.Contains("Tax mode differs from Google default for US", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateAsync_GoogleSpecChecks_FlagsInvalidGtinHtmlSalePriceDuplicateIdAndSingleHighlight()
    {
        var feed = await CreateFeedAsync(countryCode: "US", includeTaxInPrice: false);
        var productId = Guid.NewGuid();
        var itemXml =
            $"""
             <item>
               <g:id>SKU-DUP</g:id>
               <g:title>Bad Spec Product</g:title>
               <g:description>&lt;p&gt;Contains HTML&lt;/p&gt;</g:description>
               <g:link>https://example.com/products/bad</g:link>
               <g:image_link>https://example.com/images/bad.jpg</g:image_link>
               <g:availability>in_stock</g:availability>
               <g:price>20.00 USD</g:price>
               <g:sale_price>25.00 USD</g:sale_price>
               <g:gtin>4006381333930</g:gtin>
               <g:product_highlight>Only one bullet</g:product_highlight>
             </item>
             <item>
               <g:id>SKU-DUP</g:id>
               <g:title>Duplicate Item</g:title>
               <g:description>Clean text</g:description>
               <g:link>https://example.com/products/dup</g:link>
               <g:image_link>https://example.com/images/dup.jpg</g:image_link>
               <g:availability>in_stock</g:availability>
               <g:price>10.00 USD</g:price>
             </item>
             """;

        var service = CreateService(
            productResult: new ProductFeedGenerationResult
            {
                Xml = BuildFeedXml(itemXml),
                ItemCount = 2,
                Items =
                [
                    new ProductFeedGeneratedItem { ProductId = productId, ItemId = "SKU-DUP" }
                ]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto
        {
            PreviewProductIds = [productId]
        });

        result.ShouldNotBeNull();
        result!.Issues.ShouldContain(x => x.Code == "invalid_gtin" && x.Field == "gtin");
        result.Issues.ShouldContain(x => x.Code == "html_in_description" && x.Severity == "warning");
        result.Issues.ShouldContain(x => x.Code == "sale_price_not_lower" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "duplicate_id" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "product_highlight_too_few" && x.Severity == "warning");

        // SKU-mode preview lookup maps ProductId -> ItemId ("SKU-DUP") while preserving ProductId GUID for UI matching
        result.ProductPreviews.Count.ShouldBe(1);
        result.ProductPreviews[0].ProductId.ShouldBe(productId.ToString());
        result.ProductPreviews[0].Fields.ShouldContain(x => x.Field == "id" && x.Value == "SKU-DUP");
    }

    [Fact]
    public async Task ValidateAsync_OpenAiJsonl_FlagsMissingRequiredFieldsHtmlPlaceholderBrandCheckoutAndVariantGroupErrors()
    {
        var feed = await CreateFeedAsync(
            countryCode: "US",
            includeTaxInPrice: false,
            channel: Constants.ProductFeedChannels.OpenAi,
            format: Constants.ProductFeedFormats.Jsonl);

        var productId = Guid.NewGuid();
        var invalidJsonl =
            $$"""
              {"item_id":"{{productId}}","group_id":"{{productId}}","title":"OpenAI Item","description":"<b>Raw HTML</b>","url":"https://example.com/p","brand":"N/A","seller_name":"Shop","image_url":"https://example.com/img.jpg","availability":"in_stock","price":"15.00 USD","is_eligible_search":false,"is_eligible_checkout":true}
              """;

        var service = CreateService(
            productResult: new ProductFeedGenerationResult(),
            openAiResult: new ProductFeedGenerationResult
            {
                Content = invalidJsonl,
                Format = Constants.ProductFeedFormats.Jsonl,
                ContentType = "application/x-ndjson; charset=utf-8",
                FileExtension = "jsonl",
                ItemCount = 1,
                Items = [new ProductFeedGeneratedItem { ProductId = productId, ItemId = productId.ToString() }]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto
        {
            PreviewProductIds = [productId]
        });

        result.ShouldNotBeNull();
        result!.Channel.ShouldBe(Constants.ProductFeedChannels.OpenAi);
        result.Format.ShouldBe(Constants.ProductFeedFormats.Jsonl);
        result.Issues.ShouldContain(x => x.Code == "missing_required_field" && x.Field == "target_countries" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "missing_required_field" && x.Field == "store_country" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "html_in_description" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "invalid_brand_placeholder" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "group_id_equals_item_id" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "checkout_requires_search" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "checkout_requires_privacy_policy" && x.Field == "seller_privacy_policy" && x.Severity == "error");
        result.Issues.ShouldContain(x => x.Code == "checkout_requires_tos" && x.Field == "seller_tos" && x.Severity == "error");
        result.ProductPreviews.Count.ShouldBe(1);
        result.ProductPreviews[0].Title.ShouldBe("OpenAI Item");
    }

    [Fact]
    public async Task ValidateAsync_OpenAiCsvWithInvalidAdsMetadata_FlagsInvalidJsonAndValidatesColumns()
    {
        var feed = await CreateFeedAsync(
            countryCode: "US",
            includeTaxInPrice: false,
            channel: Constants.ProductFeedChannels.OpenAi,
            format: Constants.ProductFeedFormats.Csv);

        var productId = Guid.NewGuid();
        var csv =
            $"item_id,title,description,url,brand,seller_name,image_url,availability,price,target_countries,store_country,ads_metadata\r\n" +
            $"{productId},Clean Mug,Ceramic travel mug,https://example.com/mug,Acme,Acme Store,https://example.com/mug.jpg,in_stock,19.99 USD,US,US,\"not-json\"\r\n";

        var service = CreateService(
            productResult: new ProductFeedGenerationResult(),
            openAiResult: new ProductFeedGenerationResult
            {
                Content = csv,
                Format = Constants.ProductFeedFormats.Csv,
                ContentType = "text/csv; charset=utf-8",
                FileExtension = "csv",
                ItemCount = 1,
                Items = [new ProductFeedGeneratedItem { ProductId = productId, ItemId = productId.ToString() }]
            });

        var result = await service.ValidateAsync(feed.Id, new ValidateProductFeedDto());

        result.ShouldNotBeNull();
        result!.ProductItemCount.ShouldBe(1);
        result.Issues.ShouldContain(x => x.Code == "invalid_ads_metadata" && x.Field == "ads_metadata" && x.Severity == "error");
        result.ErrorCount.ShouldBe(1); // Only the invalid_ads_metadata error; all required fields valid
    }

    [Fact]
    public async Task ProductFeedService_OpenAiCreateMetadataFileLookupAndDiskSnapshotFlag_WorkEndToEnd()
    {
        var openAiJsonl = "{\"item_id\":\"SKU-1\",\"title\":\"Chair\"}\n";
        var service = CreateService(
            productResult: new ProductFeedGenerationResult(),
            openAiResult: new ProductFeedGenerationResult
            {
                Content = openAiJsonl,
                Format = Constants.ProductFeedFormats.Jsonl,
                ContentType = "application/x-ndjson; charset=utf-8",
                FileExtension = "jsonl",
                ItemCount = 1
            });

        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-openai-feed-test-{Guid.NewGuid():N}");
        service.FeedArtifactDirectory = tempDir;

        try
        {
            // Metadata returns both Google Shopping and OpenAI channels
            var metadata = await service.GetMetadataAsync();
            metadata.Channels.ShouldContain(c => c.Alias == Constants.ProductFeedChannels.GoogleShopping && c.SupportsPromotions);
            metadata.Channels.ShouldContain(c => c.Alias == Constants.ProductFeedChannels.OpenAi && !c.SupportsPromotions && c.CustomLabelsSupportCustomKeys);

            // Create OpenAI JSONL feed
            var createResult = await service.CreateFeedAsync(new CreateProductFeedDto
            {
                Name = "ChatGPT US Catalog",
                Channel = Constants.ProductFeedChannels.OpenAi,
                Format = Constants.ProductFeedFormats.Jsonl,
                CountryCode = "US",
                CurrencyCode = "USD",
                LanguageCode = "en",
                IsEnabled = true
            });

            createResult.Success.ShouldBeTrue();
            var created = createResult.ResultObject!;
            created.Channel.ShouldBe(Constants.ProductFeedChannels.OpenAi);
            created.Format.ShouldBe(Constants.ProductFeedFormats.Jsonl);
            created.EndpointPath.ShouldBe($"/api/merchello/feeds/{created.Slug}.jsonl");
            created.SupportsPromotions.ShouldBeFalse();

            // Rebuild writes file artifact
            var rebuild = await service.RebuildAsync(created.Id);
            rebuild.ShouldNotBeNull();
            rebuild!.Success.ShouldBeTrue();

            // Correct format serves file; mismatched format returns null
            var jsonlFile = await service.GetFeedFileAsync(created.Slug, Constants.ProductFeedFormats.Jsonl);
            jsonlFile.ShouldNotBeNull();
            jsonlFile!.ContentType.ShouldBe("application/x-ndjson; charset=utf-8");
            File.Exists(jsonlFile.FilePath).ShouldBeTrue();

            var wrongFormat = await service.GetFeedFileAsync(created.Slug, Constants.ProductFeedFormats.Csv);
            wrongFormat.ShouldBeNull();

            // Clear DB inline snapshot to simulate >1MB feed stored only on disk: HasProductSnapshot must STILL be true!
            var entity = await _fixture.DbContext.ProductFeeds.FindAsync(created.Id);
            entity.ShouldNotBeNull();
            entity!.LastSuccessfulProductFeedXml = null;
            await _fixture.DbContext.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var detail = await service.GetFeedAsync(created.Id);
            detail.ShouldNotBeNull();
            detail!.HasProductSnapshot.ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private ProductFeedService CreateService(
        ProductFeedGenerationResult productResult,
        ProductPromotionFeedGenerationResult? promotionResult = null,
        ProductFeedGenerationResult? openAiResult = null)
    {
        var productGeneratorMock = new Mock<IGoogleProductFeedGenerator>();
        productGeneratorMock
            .Setup(x => x.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(productResult);
        productGeneratorMock
            .Setup(x => x.GenerateToStreamAsync(It.IsAny<ProductFeed>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProductFeed _, Stream stream, CancellationToken ct) =>
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(productResult.Content);
                await stream.WriteAsync(bytes, ct);
                return productResult;
            });

        var promotionGeneratorMock = new Mock<IGooglePromotionFeedGenerator>();
        promotionGeneratorMock
            .Setup(x => x.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<ProductFeedGenerationResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(promotionResult ?? new ProductPromotionFeedGenerationResult
            {
                Xml = "<rss version=\"2.0\"><channel></channel></rss>",
                PromotionCount = 0,
                Warnings = []
            });

        var effectiveOpenAiResult = openAiResult ?? new ProductFeedGenerationResult
        {
            Content = string.Empty,
            Format = Constants.ProductFeedFormats.Jsonl,
            ContentType = "application/x-ndjson; charset=utf-8",
            FileExtension = "jsonl"
        };

        var openAiGeneratorMock = new Mock<IOpenAiProductFeedGenerator>();
        openAiGeneratorMock
            .Setup(x => x.GenerateAsync(It.IsAny<ProductFeed>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(effectiveOpenAiResult);
        openAiGeneratorMock
            .Setup(x => x.GenerateToStreamAsync(It.IsAny<ProductFeed>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProductFeed _, Stream stream, CancellationToken ct) =>
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(effectiveOpenAiResult.Content);
                await stream.WriteAsync(bytes, ct);
                return effectiveOpenAiResult;
            });

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock
            .Setup(x => x.GetResolvers())
            .Returns([]);
        resolverRegistryMock
            .Setup(x => x.GetResolver(It.IsAny<string>()))
            .Returns((IProductFeedValueResolver?)null);

        return new ProductFeedService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFeedFactory(),
            new SlugHelper(),
            productGeneratorMock.Object,
            promotionGeneratorMock.Object,
            resolverRegistryMock.Object,
            _fixture.CacheServiceMock.Object,
            NullLogger<ProductFeedService>.Instance,
            openAiProductFeedGenerator: openAiGeneratorMock.Object);
    }

    private async Task<ProductFeed> CreateFeedAsync(
        string countryCode,
        bool? includeTaxInPrice,
        string channel = Constants.ProductFeedChannels.GoogleShopping,
        string format = Constants.ProductFeedFormats.Xml)
    {
        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Validation Feed",
            Slug = $"validation-feed-{Guid.NewGuid():N}",
            IsEnabled = true,
            Channel = channel,
            Format = format,
            CountryCode = countryCode,
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = includeTaxInPrice
        };

        _fixture.DbContext.ProductFeeds.Add(feed);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return feed;
    }

    private static string BuildFeedXml(string itemXml)
    {
        return
            """
            <rss version="2.0" xmlns:g="http://base.google.com/ns/1.0">
              <channel>
            """
            + itemXml +
            """
              </channel>
            </rss>
            """;
    }

    private static string BuildItemXml(
        Guid productId,
        bool includeImageLink,
        string title = "Test Product",
        string price = "10.00 USD")
    {
        var imageElement = includeImageLink
            ? "<g:image_link>https://example.com/images/test.jpg</g:image_link>"
            : string.Empty;

        return
            $"""
             <item>
               <g:id>{productId}</g:id>
               <g:title>{title}</g:title>
               <g:description>Test description</g:description>
               <g:link>https://example.com/products/test</g:link>
               {imageElement}
               <g:availability>in_stock</g:availability>
               <g:price>{price}</g:price>
             </item>
             """;
    }
}
