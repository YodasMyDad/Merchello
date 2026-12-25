using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The proposal service on the fixture's database, with the handlers a test chooses.
/// </summary>
internal sealed class McpProposalTestEngine(
    ServiceTestFixture fixture,
    IEnumerable<IMcpProposalHandler> handlers,
    IMcpAuditService? auditService = null)
{
    public const string BaseUrl = "https://shop.example.com";

    public IUser User { get; } = CreateUser();

    public McpProposalService Service { get; } = new(
        fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        fixture.GetService<McpActionProposalFactory>(),
        handlers,
        Settings(),
        fixture.GetService<IMerchelloPermissionEvaluator>(),
        auditService ?? fixture.GetService<IMcpAuditService>(),
        Mock.Of<IOptionsMonitor<McpOptions>>(o => o.CurrentValue == new McpOptions { AllowEnable = true }),
        NullLogger<McpProposalService>.Instance);

    public McpProposalStageContext StageContext => new()
    {
        CredentialKind = "oauth",
        CredentialId = Guid.NewGuid().ToString("D"),
        UserKey = User.Key,
        UserName = User.Username,
        CurrentUser = User,
        BaseUrl = BaseUrl
    };

    private static IMerchelloStoreSettingsService Settings()
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings
        {
            Mcp = new MerchelloStoreMcpSettings { Enabled = true, AllowWriteProposals = true }
        });
        return settings.Object;
    }

    private static IUser CreateUser()
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("admin");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(MerchelloPermissions.All, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("reviewer");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
