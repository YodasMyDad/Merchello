using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Tests.Mcp.Review;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// An AI assistant can do for a staff member what that person can do in the Backoffice, and no more.
/// </summary>
[Collection("Integration Tests")]
public class McpPermissionsOfThePagesTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] SettingsOnly = [MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write];
    private static readonly string[] SettingsAndCatalog = [.. SettingsOnly, MerchelloPermissions.Catalog.Read, MerchelloPermissions.Catalog.Write];

    private readonly ServiceTestFixture _fixture;
    private readonly McpProposalTestEngine _engine;

    public McpPermissionsOfThePagesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _engine = new McpProposalTestEngine(_fixture, [new ManageMarketProposalHandler(_fixture.GetService<IMarketService>())]);
    }

    /// <summary>A market holds prices, so its page needs the permission to change the catalogue.</summary>
    [Fact]
    public void ChangingAMarket_NeedsWhatThePageNeeds()
    {
        var registry = new McpToolRegistry([new StageManageMarketMcpTool(Mock.Of<IMcpProposalService>())]);

        ShouldBeAvailable(registry, "stage_manage_market", SettingsOnly, false);
        ShouldBeAvailable(registry, "stage_manage_market", [MerchelloPermissions.Catalog.Write], false);
        ShouldBeAvailable(registry, "stage_manage_market", SettingsAndCatalog, true);
    }

    /// <summary>The second case is a proposal that was staged just before the upgrade.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovingAMarket_NeedsWhatThePageNeeds(bool wasStagedBeforeTheUpgrade)
    {
        var marketId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Markets.Add(new Market { Id = marketId, Name = "France", Alias = "france", CurrencyCode = "EUR" });
            await db.SaveChangesAsync();
        }

        var staged = await _engine.Service.StageAsync(
            McpActionKind.ManageMarket,
            _engine.StageContext,
            JsonSerializer.SerializeToElement(new { id = marketId, percentageAdjustment = -90m }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        var proposal = staged.ResultObject.ShouldNotBeNull();
        if (wasStagedBeforeTheUpgrade)
        {
            await using var db = _fixture.CreateDbContext();
            await db.McpActionProposals.Where(p => p.Id == proposal.Id).ExecuteUpdateAsync(p => p.SetProperty(
                x => x.RequiredPermissionsJson, JsonSerializer.Serialize(new[] { MerchelloPermissions.Settings.Write })));
        }

        var refused = await _engine.Service.ExecuteAsync(proposal.Id, null, User(SettingsOnly), McpProposalTestEngine.BaseUrl);

        refused.Succeeded.ShouldBeFalse();
        refused.StatusCode.ShouldBe(403);
        (await AdjustmentAsync(marketId)).ShouldBe(0m);

        var applied = await _engine.Service.ExecuteAsync(proposal.Id, null, User(SettingsAndCatalog), McpProposalTestEngine.BaseUrl);
        applied.Succeeded.ShouldBeTrue(applied.ErrorMessage);
        (await AdjustmentAsync(marketId)).ShouldBe(-90m);
    }

    /// <summary>The gift card pages need the permission to see discounts.</summary>
    [Theory]
    [InlineData("search_gift_cards")]
    [InlineData("get_gift_card")]
    public void ReadingGiftCards_NeedsWhatThePageNeeds(string tool)
    {
        var giftCards = Mock.Of<IGiftCardService>();
        var registry = new McpToolRegistry([new SearchGiftCardsMcpTool(giftCards), new GetGiftCardMcpTool(giftCards)]);

        ShouldBeAvailable(registry, tool, [MerchelloPermissions.Orders.Read], false);
        ShouldBeAvailable(registry, tool, [MerchelloPermissions.Discounts.Read], false);
        ShouldBeAvailable(registry, tool, [MerchelloPermissions.Orders.Read, MerchelloPermissions.Discounts.Read], true);
    }

    private static void ShouldBeAvailable(McpToolRegistry registry, string tool, string[] permissions, bool isAvailable)
    {
        var assistant = Assistant(permissions);
        registry.GetAuthorizedTools(assistant).Any(t => t.Name == tool).ShouldBe(isAvailable);
        registry.TryGetAuthorizedTool(tool, assistant, out _, out _).ShouldBe(isAvailable);
    }

    private async Task<decimal> AdjustmentAsync(Guid marketId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Markets.AsNoTracking().SingleAsync(m => m.Id == marketId)).PercentageAdjustment;
    }

    private static AuthenticatedMcpContext Assistant(string[] permissions)
    {
        var scopes = new HashSet<string>(McpScopes.AllNames, StringComparer.OrdinalIgnoreCase);
        return new AuthenticatedMcpContext
        {
            CredentialKind = "oauth",
            CredentialId = Guid.NewGuid().ToString("D"),
            CredentialPrefix = "mch_mcp_test",
            UserKey = Guid.NewGuid(),
            UserName = "assistant",
            GrantedScopes = scopes,
            EffectiveScopes = scopes,
            EffectivePermissions = new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase),
            AllowWriteProposals = true
        };
    }

    private static IUser User(string[] permissions)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("staff");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());
        group.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("approver");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
