using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.Mcp.Review;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// Issuing a gift card with an AI assistant needs the permission to manage gift cards, and never shows a full code.
/// </summary>
[Collection("Integration Tests")]
public class McpGiftCardPermissionTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] OrdersOnly = [MerchelloPermissions.Orders.Read, MerchelloPermissions.Orders.Write];
    private static readonly string[] OrdersAndGiftCards = [.. OrdersOnly, MerchelloPermissions.GiftCards.Manage];

    private readonly ServiceTestFixture _fixture;
    private readonly IGiftCardService _giftCards;
    private readonly McpProposalTestEngine _engine;

    public McpGiftCardPermissionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _giftCards = _fixture.GetService<IGiftCardService>();
        _engine = new McpProposalTestEngine(_fixture, [new IssueGiftCardProposalHandler(_giftCards)]);
    }

    [Fact]
    public void Assistant_WithoutManageGiftCards_CannotUseTheTool()
    {
        var registry = new McpToolRegistry([new StageIssueGiftCardMcpTool(Mock.Of<IMcpProposalService>())]);

        registry.GetAuthorizedTools(Assistant(OrdersOnly)).ShouldBeEmpty();
        registry.TryGetAuthorizedTool("stage_issue_gift_card", Assistant(OrdersOnly), out _, out _).ShouldBeFalse();
        registry.GetAuthorizedTools(Assistant([MerchelloPermissions.GiftCards.Manage])).ShouldBeEmpty();
        registry.TryGetAuthorizedTool("stage_issue_gift_card", Assistant(OrdersAndGiftCards), out _, out _).ShouldBeTrue();
    }

    /// <summary>
    /// The second case is a proposal that was staged just before the upgrade.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approver_WithoutManageGiftCards_IsRefused(bool stagedBeforeTheUpgrade)
    {
        var proposal = await StageAsync();
        if (stagedBeforeTheUpgrade)
        {
            await SetStoredPermissionsAsync(proposal.Id, MerchelloPermissions.Orders.Write);
        }

        var refused = await ApproveAsync(proposal, OrdersOnly);

        refused.Succeeded.ShouldBeFalse();
        refused.StatusCode.ShouldBe(403);
        (await _giftCards.QueryGiftCardsAsync(new GiftCardQueryParameters())).TotalItems.ShouldBe(0);

        // The proposal stays open for somebody who may do it
        (await ApproveAsync(proposal, OrdersAndGiftCards)).Succeeded.ShouldBeTrue();
        (await _giftCards.QueryGiftCardsAsync(new GiftCardQueryParameters())).TotalItems.ShouldBe(1);
    }

    [Fact]
    public async Task Proposal_IsOnlyShownToWhoMayManageGiftCards()
    {
        var proposal = await StageAsync();

        (await _engine.Service.GetProposalForUserAsync(proposal.Id, User(OrdersOnly))).ShouldBeNull();
        (await _engine.Service.GetProposalForUserAsync(proposal.Id, User(OrdersAndGiftCards))).ShouldNotBeNull();
        (await ReadWithToolAsync(proposal.Id, Assistant(OrdersOnly))).IsError.ShouldBeTrue();
        (await ReadWithToolAsync(proposal.Id, Assistant(OrdersAndGiftCards))).IsError.ShouldBeFalse();
        (await ReadResourceAsync(proposal.Id, Assistant(OrdersOnly))).Found.ShouldBeFalse();
        (await ReadResourceAsync(proposal.Id, Assistant(OrdersAndGiftCards))).Found.ShouldBeTrue();

        // Also not to an assistant that was not given access to orders
        (await ReadWithToolAsync(proposal.Id, Assistant(OrdersAndGiftCards, McpScopes.McpRead))).IsError.ShouldBeTrue();
        McpProposalAccessHelper.CanReadProposal([MerchelloPermissions.GiftCards.Manage], Assistant(OrdersAndGiftCards, McpScopes.McpRead)).ShouldBeFalse();
    }

    [Fact]
    public void ProposalResource_IsListedForWhoMayManageGiftCards() =>
        Resources().ListResourceTemplates(Assistant([MerchelloPermissions.GiftCards.Manage]))
            .ShouldContain(t => t.UriTemplate.StartsWith("merchello://proposals/"));

    /// <summary>
    /// A code or PIN that the assistant sends is not used, and not repeated to the reviewer.
    /// </summary>
    [Fact]
    public async Task FullCode_IsNowhereInTheProposalTheAnswerOrTheAuditTrail()
    {
        const string sentCode = "GC-SENTBYAI2345";
        const string sentPin = "80416273";
        var staged = await StageAsync(new
        {
            initialBalance = 50m,
            currencyCode = "GBP",
            generatePin = true,
            customCode = sentCode,
            pin = sentPin
        });
        var assistant = Assistant(OrdersAndGiftCards);
        var shown = new List<string>
        {
            Json(staged),
            Json((await ReadWithToolAsync(staged.Id, assistant)).Data)
        };

        var applied = await ApproveAsync(staged, OrdersAndGiftCards);
        applied.Succeeded.ShouldBeTrue(applied.ErrorMessage);

        var card = (await _giftCards.QueryGiftCardsAsync(new GiftCardQueryParameters())).Items.Single();
        card.Code.ShouldNotBe(sentCode);
        var cardArguments = JsonSerializer.SerializeToElement(new { giftCardId = card.Id });
        shown.Add(Json(applied));
        shown.Add(Json((await ReadWithToolAsync(staged.Id, assistant)).Data));
        shown.Add((await ReadResourceAsync(staged.Id, assistant)).Text!);
        shown.Add(Json((await new GetGiftCardMcpTool(_giftCards).ExecuteAsync(Call(assistant), cardArguments)).Data));
        shown.Add(Json((await new SearchGiftCardsMcpTool(_giftCards).ExecuteAsync(Call(assistant), JsonSerializer.SerializeToElement(new { }))).Data));
        await using (var db = _fixture.CreateDbContext())
        {
            shown.Add(Json(await db.McpActionProposals.AsNoTracking().ToListAsync()));
            var audited = await db.AuditTrailEntries.AsNoTracking().ToListAsync();
            audited.ShouldNotBeEmpty();
            shown.Add(Json(audited));
        }

        string[] secrets = [card.Code, card.Code.Replace("GC-", string.Empty), sentCode, sentPin];
        shown.ShouldAllBe(text => !secrets.Any(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase)));
        applied.Proposal!.ResultJson!.ShouldContain(_giftCards.MaskCode(card.Code));
    }

    private async Task<McpProposalDetailDto> StageAsync(object? arguments = null)
    {
        var staged = await _engine.Service.StageAsync(
            McpActionKind.IssueGiftCard,
            _engine.StageContext,
            JsonSerializer.SerializeToElement(arguments ?? new { initialBalance = 25m, currencyCode = "GBP" }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject!;
    }

    private Task<McpProposalExecutionResult> ApproveAsync(McpProposalDetailDto proposal, string[] permissions) =>
        _engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, User(permissions), McpProposalTestEngine.BaseUrl);

    private async Task SetStoredPermissionsAsync(Guid proposalId, params string[] permissions)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.McpActionProposals.SingleAsync(p => p.Id == proposalId)).RequiredPermissionsJson = JsonSerializer.Serialize(permissions);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<McpToolResult> ReadWithToolAsync(Guid proposalId, AuthenticatedMcpContext assistant) =>
        new GetProposalMcpTool(_engine.Service).ExecuteAsync(Call(assistant), JsonSerializer.SerializeToElement(new { proposalId }));

    private Task<(bool Found, bool Authorized, string? MimeType, string? Text, string? ErrorMessage)> ReadResourceAsync(
        Guid proposalId,
        AuthenticatedMcpContext assistant) =>
        Resources().ReadResourceAsync($"merchello://proposals/{proposalId}", assistant, McpProposalTestEngine.BaseUrl);

    private McpResourceProvider Resources() => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        Mock.Of<IMerchelloStoreSettingsService>(),
        new ServiceCollection().AddSingleton<IMcpProposalService>(_engine.Service).BuildServiceProvider());

    private static McpToolExecutionContext Call(AuthenticatedMcpContext assistant) =>
        new() { Auth = assistant, BaseUrl = McpProposalTestEngine.BaseUrl, RequestId = "1" };

    private static AuthenticatedMcpContext Assistant(string[] permissions, params string[] scopes)
    {
        var granted = new HashSet<string>(
            scopes.Length > 0 ? scopes : [McpScopes.McpRead, McpScopes.OrdersRead, McpScopes.OrdersStage],
            StringComparer.OrdinalIgnoreCase);
        return new AuthenticatedMcpContext
        {
            CredentialKind = "oauth",
            CredentialId = Guid.NewGuid().ToString("D"),
            CredentialPrefix = "mch_mcp_test",
            UserKey = Guid.NewGuid(),
            UserName = "assistant",
            GrantedScopes = granted,
            EffectiveScopes = granted,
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

    private static string Json(object? value) => JsonSerializer.Serialize(value);
}
