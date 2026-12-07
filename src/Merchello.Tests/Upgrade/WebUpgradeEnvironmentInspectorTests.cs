using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Upgrade;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Xunit;

namespace Merchello.Tests.Upgrade;

public class WebUpgradeEnvironmentInspectorTests : IDisposable
{
    private readonly string _tempDir;

    public WebUpgradeEnvironmentInspectorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"merchello-upgrade-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ScanCheckoutViewsDirectory_DetectsDeletedPartialsAlpineDirectivesAndMissingRgbTokens()
    {
        var checkoutDir = Path.Combine(_tempDir, "Views", "Checkout");
        Directory.CreateDirectory(checkoutDir);

        File.WriteAllText(Path.Combine(checkoutDir, "_AddressForm.cshtml"), "<div>legacy</div>");
        File.WriteAllText(Path.Combine(checkoutDir, "_Layout.cshtml"), ":root { --color-primary: #111827; }\n<script src=\"/App_Plugins/Merchello/js/checkout/index.js\"></script>");
        File.WriteAllText(Path.Combine(checkoutDir, "SinglePage.cshtml"), "<div x-data=\"checkoutForm()\"></div>");
        File.WriteAllText(Path.Combine(checkoutDir, "_OrderSummary.cshtml"), "<div x-data=\"summary\">@Model.Basket</div>");

        var findings = WebUpgradeEnvironmentInspector.ScanCheckoutViewsDirectory(checkoutDir);

        findings.ShouldContain(f => f.Name == "_AddressForm.cshtml" && f.MatchedPattern == "Removed v1 partial");
        findings.ShouldContain(f => f.Name == "_Layout.cshtml" && f.MatchedPattern!.Contains("--color-*-rgb"));
        findings.ShouldContain(f => f.Name == "_Layout.cshtml" && f.MatchedPattern!.Contains("index.js"));
        findings.ShouldContain(f => f.Name == "SinglePage.cshtml" && f.MatchedPattern!.Contains("x-data"));
        findings.ShouldContain(f => f.Name == "_OrderSummary.cshtml" && f.MatchedPattern!.Contains("_OrderSummary.cshtml"));
    }

    [Fact]
    public void ScanEmailViewsDirectory_DetectsIsolatedHttpContextIssues()
    {
        var emailDir = Path.Combine(_tempDir, "Views", "Emails");
        Directory.CreateDirectory(emailDir);

        File.WriteAllText(Path.Combine(emailDir, "OrderConfirmation.cshtml"), "@{ var host = Context.Request.Host; var flash = TempData[\"msg\"]; }");

        var findings = WebUpgradeEnvironmentInspector.ScanEmailViewsDirectory(emailDir);

        findings.Count.ShouldBe(2);
        findings.ShouldContain(f => f.MatchedPattern!.Contains("Context.Request"));
        findings.ShouldContain(f => f.MatchedPattern!.Contains("TempData"));
    }

    [Fact]
    public void ScanCustomCheckoutScripts_DetectsLegacyGlobalsAndSkipsBuiltInMerchelloFolder()
    {
        var wwwroot = Path.Combine(_tempDir, "wwwroot");
        var customDir = Path.Combine(wwwroot, "scripts");
        var builtInDir = Path.Combine(wwwroot, "App_Plugins", "Merchello", "js");
        Directory.CreateDirectory(customDir);
        Directory.CreateDirectory(builtInDir);

        File.WriteAllText(Path.Combine(customDir, "custom-adapter.js"), "import { base } from '/App_Plugins/Merchello/js/checkout/adapters/adapter-interface.js';\nAlpine.store('checkout').submit();");
        File.WriteAllText(Path.Combine(builtInDir, "ignored.js"), "window.MerchelloSinglePageAnalytics.track();");

        var findings = WebUpgradeEnvironmentInspector.ScanCustomCheckoutScripts(wwwroot);

        findings.Count.ShouldBe(2);
        findings.ShouldAllBe(f => f.FilePath!.StartsWith("wwwroot/scripts/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("full", 18)]
    [InlineData("store-manager", 12)]
    [InlineData("catalog-editor", 5)]
    [InlineData("order-fulfilment", 5)]
    [InlineData("read-only", 6)]
    public void ResolvePermissionPreset_ReturnsExpectedVerbCount(string preset, int expectedCount)
    {
        var verbs = WebUpgradeEnvironmentInspector.ResolvePermissionPreset(preset);
        verbs.ShouldNotBeNull();
        verbs.Count.ShouldBe(expectedCount);
        verbs.ShouldAllBe(v => MerchelloPermissions.IsMerchelloPermission(v));
    }

    [Fact]
    public void ResolvePermissionPreset_WhenUnknownPreset_ReturnsNull()
    {
        WebUpgradeEnvironmentInspector.ResolvePermissionPreset("super-hacker").ShouldBeNull();
    }

    [Fact]
    public async Task GrantUserGroupsAccessAsync_WhenNonAdminCaller_RejectsRequest()
    {
        var nonAdmin = new Mock<IUser>();
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(nonAdmin.Object);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.IsAdministrator(nonAdmin.Object)).Returns(false);

        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.ContentRootPath).Returns(_tempDir);
        env.SetupGet(e => e.WebRootPath).Returns(Path.Combine(_tempDir, "wwwroot"));

        var userGroupService = new Mock<IUserGroupService>();
        var inspector = new WebUpgradeEnvironmentInspector(
            env.Object,
            userGroupService.Object,
            accessor.Object,
            evaluator.Object,
            Options.Create(new KeyManagementOptions()),
            NullLogger<WebUpgradeEnvironmentInspector>.Instance);

        var result = await inspector.GrantUserGroupsAccessAsync(new GrantUserGroupsAccessDto
        {
            UserGroupKeys = [Guid.NewGuid()],
            PermissionPreset = "full",
        });

        result.Success.ShouldBeFalse();
        userGroupService.Verify(s => s.UpdateAsync(It.IsAny<IUserGroup>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task GrantUserGroupsAccessAsync_WhenAdminCaller_GrantsSectionAndPresetPermissions()
    {
        var adminKey = Guid.NewGuid();
        var groupKey = Guid.NewGuid();
        var admin = new Mock<IUser>();
        admin.SetupGet(u => u.Key).Returns(adminKey);

        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(admin.Object);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.IsAdministrator(admin.Object)).Returns(true);

        var allowedSections = new List<string> { "content" };
        var permissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Key).Returns(groupKey);
        group.SetupGet(g => g.Alias).Returns("editor");
        group.SetupGet(g => g.Name).Returns("Editors");
        group.SetupGet(g => g.AllowedSections).Returns(allowedSections);
        group.SetupGet(g => g.Permissions).Returns(permissions);
        group.Setup(g => g.AddAllowedSection(It.IsAny<string>()))
            .Callback((string s) => allowedSections.Add(s));

        var userGroupService = new Mock<IUserGroupService>();
        userGroupService.Setup(s => s.GetAsync(groupKey)).ReturnsAsync(group.Object);
        userGroupService.Setup(s => s.UpdateAsync(group.Object, adminKey))
            .ReturnsAsync(Attempt.SucceedWithStatus(UserGroupOperationStatus.Success, group.Object));

        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.ContentRootPath).Returns(_tempDir);
        env.SetupGet(e => e.WebRootPath).Returns(Path.Combine(_tempDir, "wwwroot"));

        var inspector = new WebUpgradeEnvironmentInspector(
            env.Object,
            userGroupService.Object,
            accessor.Object,
            evaluator.Object,
            Options.Create(new KeyManagementOptions()),
            NullLogger<WebUpgradeEnvironmentInspector>.Instance);

        var result = await inspector.GrantUserGroupsAccessAsync(new GrantUserGroupsAccessDto
        {
            UserGroupKeys = [groupKey],
            PermissionPreset = "catalog-editor",
        });

        result.Success.ShouldBeTrue();
        result.ResultObject!.UpdatedCount.ShouldBe(1);
        allowedSections.ShouldContain(Merchello.Core.Constants.Sections.Merchello);
        permissions.ShouldContain(MerchelloPermissions.Catalog.Write);
        permissions.Count.ShouldBe(5);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup lock in test teardown
        }

        GC.SuppressFinalize(this);
    }
}
