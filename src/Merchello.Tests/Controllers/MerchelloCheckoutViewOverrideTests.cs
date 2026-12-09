using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

/// <summary>
/// Regression tests for GitHub Issue #91: host checkout view overrides in ~/Views/Checkout/
/// must take precedence over ~/App_Plugins/Merchello/Views/Checkout/ across controllers, layouts, and partials.
/// </summary>
public class MerchelloCheckoutViewOverrideTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public async Task CheckoutPasswordResetController_ReturnsLogicalViewName()
    {
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.ValidateResetTokenAsync("user@example.com", "token-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidateResetTokenResultDto { IsValid = true });

        var controller = new CheckoutPasswordResetController(memberServiceMock.Object);

        var result = await controller.Index("user@example.com", "token-123", CancellationToken.None);

        var viewResult = result.ShouldBeOfType<ViewResult>();
        viewResult.ViewName.ShouldBe("Checkout/ResetPassword");
    }

    [Fact]
    public void Startup_RegistersHostViewsFolderBeforeAppPluginsViewsFolder()
    {
        var source = StartupSourceReader.ReadAllRegistrationSources();
        var hostViewsIndex = source.IndexOf("\"/Views/{0}.cshtml\"", StringComparison.Ordinal);
        var appPluginsViewsIndex = source.IndexOf("\"/App_Plugins/Merchello/Views/{0}.cshtml\"", StringComparison.Ordinal);

        hostViewsIndex.ShouldBeGreaterThan(0);
        appPluginsViewsIndex.ShouldBeGreaterThan(0);
        hostViewsIndex.ShouldBeLessThan(appPluginsViewsIndex);
    }

    [Fact]
    public void CheckoutControllers_DoNotHardcodeAppPluginsCheckoutViewPaths()
    {
        var controllersDir = Path.Combine(RepoRoot, "src", "Merchello", "Controllers");
        string[] checkoutControllerFiles =
        [
            Path.Combine(controllersDir, "MerchelloCheckoutController.cs"),
            Path.Combine(controllersDir, "CheckoutPasswordResetController.cs"),
            Path.Combine(controllersDir, "CheckoutApiController.cs")
        ];

        foreach (var file in checkoutControllerFiles)
        {
            File.Exists(file).ShouldBeTrue($"Expected controller file at {file}");
            var content = File.ReadAllText(file);

            // Strip XML doc comments so only executable code / string literals are checked
            var codeLines = content
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal))
                .ToList();
            var codeOnly = string.Join('\n', codeLines);

            codeOnly.ShouldNotContain("~/App_Plugins/Merchello/Views/Checkout/");
            codeOnly.ShouldNotContain("/App_Plugins/Merchello/Views/Checkout/");
        }
    }

    [Fact]
    public void CheckoutRazorViews_UseLogicalLayoutAndPartialNamesWithoutHardcodedAppPluginsPaths()
    {
        var viewsDir = Path.Combine(RepoRoot, "src", "Merchello", "App_Plugins", "Merchello", "Views", "Checkout");
        Directory.Exists(viewsDir).ShouldBeTrue($"Expected checkout views directory at {viewsDir}");

        var viewFiles = Directory.GetFiles(viewsDir, "*.cshtml");
        viewFiles.Length.ShouldBeGreaterThanOrEqualTo(5);

        foreach (var file in viewFiles)
        {
            var content = File.ReadAllText(file);
            var fileName = Path.GetFileName(file);

            content.ShouldNotContain("~/App_Plugins/Merchello/Views/Checkout/", customMessage: $"{fileName} must not hardcode App_Plugins view path.");

            if (content.Contains("Layout =", StringComparison.Ordinal))
            {
                var usesLogicalCheckoutLayout = Regex.IsMatch(content, @"Layout\s*=\s*""Checkout/_Layout""");
                var usesModelLayoutViewName = Regex.IsMatch(content, @"Layout\s*=\s*Model\.LayoutViewName\s*;");
                var usesNullLayout = Regex.IsMatch(content, @"Layout\s*=\s*null\s*;");
                (usesLogicalCheckoutLayout || usesModelLayoutViewName || usesNullLayout).ShouldBeTrue(
                    $"{fileName} must use logical layout name \"Checkout/_Layout\", Model.LayoutViewName, or null for standalone views to allow host and per-store overrides without colliding with /Views/Shared/_Layout.cshtml.");
            }
        }
    }

    [Fact]
    public void RazorViewEngine_ResolvesHostCheckoutOverrideBeforeRclFallback()
    {
        var availablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/Views/Checkout/SinglePage.cshtml",
            "/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml",
            "/App_Plugins/Merchello/Views/Checkout/_Layout.cshtml",
            "/Views/Checkout/_OrderSummary.cshtml",
            "/App_Plugins/Merchello/Views/Checkout/_OrderSummary.cshtml"
        };

        var engine = CreateCheckoutRazorViewEngine(availablePaths);
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new RouteData { Values = { ["controller"] = "MerchelloCheckout", ["action"] = "Index" } },
            new ActionDescriptor());

        var singlePage = engine.FindView(actionContext, "Checkout/SinglePage", isMainPage: true);
        singlePage.Success.ShouldBeTrue();
        singlePage.View!.Path.ShouldBe("/Views/Checkout/SinglePage.cshtml");

        var layout = engine.FindView(actionContext, "Checkout/_Layout", isMainPage: false);
        layout.Success.ShouldBeTrue();
        layout.View!.Path.ShouldBe("/App_Plugins/Merchello/Views/Checkout/_Layout.cshtml");

        var partial = engine.FindView(actionContext, "Checkout/_OrderSummary", isMainPage: false);
        partial.Success.ShouldBeTrue();
        partial.View!.Path.ShouldBe("/Views/Checkout/_OrderSummary.cshtml");
    }

    [Fact]
    public void RazorViewEngine_FallsBackToRclCheckoutView_WhenNoHostOverrideExists()
    {
        var availablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml"
        };

        var engine = CreateCheckoutRazorViewEngine(availablePaths);
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new RouteData { Values = { ["controller"] = "MerchelloCheckout", ["action"] = "Index" } },
            new ActionDescriptor());

        var result = engine.FindView(actionContext, "Checkout/SinglePage", isMainPage: true);
        result.Success.ShouldBeTrue();
        result.View!.Path.ShouldBe("/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml");
    }

    [Fact]
    public void RazorViewEngine_ResolvesPerStoreCheckoutOverride_BeforeSharedHostAndRclViews()
    {
        var availablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/Views/Checkout/uk/SinglePage.cshtml",
            "/Views/Checkout/uk/_Layout.cshtml",
            "/Views/Checkout/SinglePage.cshtml",
            "/App_Plugins/Merchello/Views/Checkout/SinglePage.cshtml",
            "/App_Plugins/Merchello/Views/Checkout/_Layout.cshtml"
        };

        var engine = CreateCheckoutRazorViewEngine(availablePaths);
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new RouteData { Values = { ["controller"] = "MerchelloCheckout", ["action"] = "Index" } },
            new ActionDescriptor());

        var ukView = engine.FindView(actionContext, "Checkout/uk/SinglePage", isMainPage: true);
        ukView.Success.ShouldBeTrue();
        ukView.View!.Path.ShouldBe("/Views/Checkout/uk/SinglePage.cshtml");

        var ukLayout = engine.FindView(actionContext, "Checkout/uk/_Layout", isMainPage: false);
        ukLayout.Success.ShouldBeTrue();
        ukLayout.View!.Path.ShouldBe("/Views/Checkout/uk/_Layout.cshtml");

        var euView = engine.FindView(actionContext, "Checkout/eu/SinglePage", isMainPage: true);
        euView.Success.ShouldBeFalse();
    }

    private static RazorViewEngine CreateCheckoutRazorViewEngine(HashSet<string> availablePaths)
    {
        var options = new RazorViewEngineOptions();
        options.ViewLocationFormats.Add("/Views/{1}/{0}.cshtml");
        options.ViewLocationFormats.Add("/Views/Shared/{0}.cshtml");
        options.ViewLocationFormats.Add("/Views/{0}.cshtml");
        options.ViewLocationFormats.Add("/App_Plugins/Merchello/Views/{0}.cshtml");
        options.AreaViewLocationFormats.Add("/Areas/{2}/Views/{1}/{0}.cshtml");
        options.AreaViewLocationFormats.Add("/Areas/{2}/Views/Shared/{0}.cshtml");
        options.AreaViewLocationFormats.Add("/Views/Shared/{0}.cshtml");

        var pageActivator = new Mock<IRazorPageActivator>();
        var pageFactoryProvider = new Mock<IRazorPageFactoryProvider>();
        pageFactoryProvider
            .Setup(x => x.CreateFactory(It.IsAny<string>()))
            .Returns((string relativePath) =>
            {
                if (!availablePaths.Contains(relativePath))
                {
                    return new RazorPageFactoryResult(new Microsoft.AspNetCore.Mvc.Razor.Compilation.CompiledViewDescriptor(), null);
                }

                var descriptor = new Microsoft.AspNetCore.Mvc.Razor.Compilation.CompiledViewDescriptor
                {
                    RelativePath = relativePath
                };
                var pageMock = new Mock<IRazorPage>();
                pageMock.SetupProperty(p => p.Path, relativePath);
                return new RazorPageFactoryResult(descriptor, () => pageMock.Object);
            });

        return new RazorViewEngine(
            pageFactoryProvider.Object,
            pageActivator.Object,
            HtmlEncoder.Default,
            Options.Create(options),
            NullLoggerFactory.Instance,
            new DiagnosticListener("Merchello.Tests"));
    }
}
