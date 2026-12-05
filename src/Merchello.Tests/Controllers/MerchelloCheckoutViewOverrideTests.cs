using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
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
        var startupPath = Path.Combine(RepoRoot, "src", "Merchello", "Startup.cs");
        File.Exists(startupPath).ShouldBeTrue($"Expected Startup.cs at {startupPath}");

        var source = File.ReadAllText(startupPath);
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
                var usesNullLayout = Regex.IsMatch(content, @"Layout\s*=\s*null\s*;");
                (usesLogicalCheckoutLayout || usesNullLayout).ShouldBeTrue(
                    $"{fileName} must use logical layout name \"Checkout/_Layout\" (or null for standalone views) to allow host override without colliding with /Views/Shared/_Layout.cshtml.");
            }
        }
    }
}
