using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Tests.Analyzers.Infrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

public sealed class RequireGlobalResourceAuthOnGlobalMutationsAnalyzerTests
{
    [Theory]
    [InlineData("ProductCollection", "IProductCollectionService", "DeleteProductCollection(id)")]
    [InlineData("ProductFilter", "IProductFilterService", "DeleteFilter(id)")]
    [InlineData("ProductFilterGroup", "IProductFilterService", "ReorderFilterGroups([id])")]
    [InlineData("ProductCollectionTranslation", "ICatalogLocalizationService", "SaveCollectionTranslationAsync(new())")]
    [InlineData("TaxGroup", "ITaxService", "DeleteTaxGroup(id)")]
    [InlineData("CustomerSegment", "ICustomerSegmentService", "DeleteAsync(id)")]
    public async Task Change_to_an_entity_every_store_shares_is_reported_on_any_controller(string entity, string service, string call)
    {
        var messages = await AnalyzeAsync($$"""
            public sealed class BrandNewApiController({{service}} service) : MerchelloApiControllerBase
            {
                [HttpPost("anything")]
                public async Task<IActionResult> Change(Guid id) => Ok(await service.{{call}});
            }
            """);

        messages.ShouldHaveSingleItem().ShouldContain($"'Change' on 'BrandNewApiController' changes {entity},");
    }

    [Theory]
    [InlineData("IDiscountService", "DeleteAsync(id)")]
    [InlineData("IProductFilterService", "AssignFiltersToProduct(id, [])")]
    [InlineData("ICatalogLocalizationService", "SaveProductRootTranslationAsync(new())")]
    [InlineData("ICatalogLocalizationService", "SaveEmailTranslationAsync(new())")]
    public async Task Change_to_an_entity_of_a_store_is_allowed(string service, string call)
    {
        var messages = await AnalyzeAsync($$"""
            public sealed class BrandNewApiController({{service}} service) : MerchelloApiControllerBase
            {
                [HttpPost("anything")]
                public async Task<IActionResult> Change(Guid id) => Ok(await service.{{call}});
            }
            """);

        messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Change_and_check_are_both_found_through_private_helpers()
    {
        var messages = await AnalyzeAsync("""
            public sealed class SampleApiController(IProductCollectionService service) : MerchelloApiControllerBase
            {
                private Task<bool> IsAllowedAsync() =>
                    GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(null, null, null, null, User);

                private async Task<IActionResult> DeleteCoreAsync(Guid id) => Ok(await service.DeleteProductCollection(id));

                [HttpDelete("unchecked/{id:guid}")]
                public Task<IActionResult> Unchecked(Guid id) => DeleteCoreAsync(id);

                [HttpDelete("checked/{id:guid}")]
                public async Task<IActionResult> Checked(Guid id) => await IsAllowedAsync() ? await DeleteCoreAsync(id) : Forbid();
            }
            """);

        messages.ShouldHaveSingleItem().ShouldContain("'Unchecked'");
    }

    [Theory]
    [InlineData("Owner decision: staff of one store may change it", 0)]
    [InlineData("", 1)]
    [InlineData("  ", 1)]
    public async Task Marked_action_is_allowed_only_with_a_reason(string reason, int expectedMessages)
    {
        var messages = await AnalyzeAsync($$"""
            public sealed class SampleApiController(IProductCollectionService service) : MerchelloApiControllerBase
            {
                [HttpDelete("collections/{id:guid}")]
                [WithoutGlobalAuthorization("{{reason}}")]
                public async Task<IActionResult> Marked(Guid id) => Ok(await service.DeleteProductCollection(id));
            }
            """);

        messages.Count.ShouldBe(expectedMessages);
    }

    [Fact]
    public async Task Reads_previews_and_connection_tests_are_allowed()
    {
        var messages = await AnalyzeAsync("""
            public sealed class SampleApiController(IProductCollectionService service) : MerchelloApiControllerBase
            {
                [HttpGet("collections")]
                public async Task<IActionResult> Get() => Ok(await service.GetProductCollections());

                [HttpPost("collections/search")]
                public async Task<IActionResult> Search() => Ok(await service.GetProductCollections());

                [HttpPost("collections/preview")]
                public async Task<IActionResult> PreviewChange() => Ok(await service.CreateProductCollection("x"));

                [HttpPost("collections/test")]
                public async Task<IActionResult> Check() => Ok(await service.CreateProductCollection("x"));
            }
            """);

        messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Every_change_on_a_provider_controller_or_a_system_controller_is_reported()
    {
        var messages = await AnalyzeAsync("""
            public sealed class SampleProvidersApiController : MerchelloApiControllerBase
            {
                [HttpPut("sample-providers/active")]
                public IActionResult SetActive() => Ok();
            }

            public sealed class SystemApiController(IUpgradeAssistantService service) : MerchelloApiControllerBase
            {
                [HttpPost("system/complete")]
                public async Task<IActionResult> Complete() =>
                    GlobalResourceAuthorizationHelper.IsAdministrator(null, null, null, User) ? Ok(await service.CompleteUpgradeAsync()) : Forbid();

                [HttpPost("system/encrypt")]
                public async Task<IActionResult> Encrypt() => Ok(await service.EncryptLegacySecretsAsync());

                // Does not return a CrudResult.
                [HttpPost("system/secret")]
                public IActionResult Generate() => Ok(service.GenerateDownloadTokenSecret());

                [HttpPost("system/status")]
                public async Task<IActionResult> Status() => Ok(await service.GetStatusAsync());
            }
            """);

        messages.Count.ShouldBe(3);
        messages[0].ShouldContain("'SetActive'");
        messages[1].ShouldContain("'Encrypt'");
        messages[2].ShouldContain("'Generate'");
    }

    private static Task<IReadOnlyList<string>> AnalyzeAsync(string controllers) =>
        ProductCodeAnalyzer.GetMessagesAsync(new RequireGlobalResourceAuthOnGlobalMutationsAnalyzer(), $$"""
            using System;
            using System.Threading.Tasks;
            using Merchello.Authorization;
            using Merchello.Controllers;
            using Merchello.Core.Accounting.Services.Interfaces;
            using Merchello.Core.Customers.Services.Interfaces;
            using Merchello.Core.Discounts.Services.Interfaces;
            using Merchello.Core.Localization.Services.Interfaces;
            using Merchello.Core.Products.Services.Interfaces;
            using Merchello.Core.Upgrade.Services.Interfaces;
            using Microsoft.AspNetCore.Mvc;

            namespace Sample;

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class WithoutGlobalAuthorizationAttribute(string reason) : Attribute { public string Reason => reason; }

            {{controllers}}
            """);
}
