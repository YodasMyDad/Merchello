using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

public class StorefrontSwaggerRegistrationDriftTests
{
    [Fact]
    public void StorefrontApiName_ShouldRemainStable()
    {
        Core.Constants.StorefrontApiName.ShouldBe("merchello-storefront");
    }

    [Fact]
    public void AddMerchello_ShouldRegisterStorefrontSwaggerDocument()
    {
        var startupText = StartupSourceReader.ReadAllRegistrationSources();

        startupText.ShouldContain("AddBackOfficeOpenApiDocument(Core.Constants.StorefrontApiName");
    }

    [Fact]
    public void ExampleSite_ShouldOptIntoMerchelloExplicitly()
    {
        var programPath = ResolveRepoFilePath("src", "Merchello.Site", "Program.cs");
        var programText = File.ReadAllText(programPath);

        programText.ShouldContain(".AddMerchello()");
    }

    [Fact]
    public void PublicHeadlessControllers_ShouldMapToStorefrontApiDocument()
    {
        var controllerFiles = new[]
        {
            "StorefrontApiController.cs",
            "StorefrontSavedPaymentMethodsController.cs",
            "StorefrontUpsellController.cs",
            "CheckoutApiController.cs",
            "CheckoutPaymentsApiController.cs",
            "CheckoutLogApiController.cs",
            "PostPurchaseUpsellController.cs",
            "DownloadsController.cs",
            "ProductFeedsPublicController.cs"
        };

        foreach (var file in controllerFiles)
        {
            var path = ResolveRepoFilePath("src", "Merchello", "Controllers", file);
            var text = File.ReadAllText(path);

            text.ShouldContain("[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]", customMessage: file);
            text.ShouldContain("[MapToApi(Core.Constants.StorefrontApiName)]", customMessage: file);
        }
    }

    [Fact]
    public void WorldPayThreeDsReturn_ShouldBeExcludedFromOpenApiSpec()
    {
        var path = ResolveRepoFilePath("src", "Merchello", "Controllers", "CheckoutPaymentsApiController.cs");
        var text = File.ReadAllText(path);

        text.ShouldContain("[ApiExplorerSettings(IgnoreApi = true)]");
    }

    [Fact]
    public void DownloadsController_ShouldNotUseAuthorizeAttribute_SoSpasReceive401Json()
    {
        var path = ResolveRepoFilePath("src", "Merchello", "Controllers", "DownloadsController.cs");
        var text = File.ReadAllText(path);

        text.ShouldNotContain("[Authorize]");
        text.ShouldNotContain("[Authorize(");
    }

    private static string ResolveRepoFilePath(params string[] segments)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine([current.FullName, .. segments]);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"Unable to locate file from base directory: {Path.Combine(segments)}");
    }
}
