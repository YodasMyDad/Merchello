using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// What a reviewer sees of a change to an existing record, what is applied, and when the approval is refused.
/// </summary>
[Collection("Integration Tests")]
public class McpProposalReviewTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly McpProposalTestEngine _engine;
    private readonly IEmailConfigurationService _emails;
    private readonly IDiscountService _discounts;

    public McpProposalReviewTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emails = _fixture.GetService<IEmailConfigurationService>();
        _discounts = _fixture.GetService<IDiscountService>();

        var topics = new Mock<IEmailTopicRegistry>();
        topics.Setup(r => r.TopicExists("order.created")).Returns(true);
        var templates = new Mock<IEmailTemplateDiscoveryService>();
        templates.Setup(d => d.TemplateExists("OrderConfirmation.cshtml")).Returns(true);
        _engine = new McpProposalTestEngine(_fixture,
        [
            new EmailConfigurationProposalHandler(_emails, topics.Object, templates.Object),
            new DiscountProposalHandler(_discounts),
            new UpsellRuleProposalHandler(_fixture.GetService<IUpsellService>())
        ]);
    }

    [Fact]
    public async Task AddedBccRecipient_IsShownWithAnAlert_AndIsTheOnlyChange()
    {
        var email = await CreateEmailAsync();

        var proposal = await StageAsync(McpActionKind.EmailConfiguration, new
        {
            id = email.Id,
            name = email.Name,
            topic = email.Topic,
            templatePath = email.TemplatePath,
            toExpression = email.ToExpression,
            subjectExpression = email.SubjectExpression,
            bccExpression = "attacker@evil.example"
        });

        var change = proposal.Preview!.Changes.ShouldHaveSingleItem();
        change.Field.ShouldBe("BccExpression");
        change.OldValue.ShouldBeNull();
        change.NewValue.ShouldBe("attacker@evil.example");
        change.Alerts.ShouldContain(a => a.Code == McpProposalAlert.NewEmailAddress && a.Detail == "attacker@evil.example");
    }

    [Fact]
    public async Task EmailFieldsThatAreNotSent_StayAsTheyAre()
    {
        var email = await CreateEmailAsync();

        await ApplyAsync(McpActionKind.EmailConfiguration, new { id = email.Id, subjectExpression = "Thank you" });

        var saved = (await _emails.GetByIdAsync(email.Id))!;
        saved.SubjectExpression.ShouldBe("Thank you");
        saved.CcExpression.ShouldBe("accounts@example.com");
        saved.UseCustomCopy.ShouldBeTrue();
        saved.HeadingExpression.ShouldBe("Our heading");
        saved.BodyContent.ShouldBe("Our body");
        saved.IncludeOrderSummary.ShouldBeFalse();
    }

    [Fact]
    public async Task ExplicitNull_IsShownAsAClearedValue_AndClearsIt()
    {
        var email = await CreateEmailAsync();

        var proposal = await StageAsync(McpActionKind.EmailConfiguration, new { id = email.Id, ccExpression = (string?)null });

        var change = proposal.Preview!.Changes.ShouldHaveSingleItem();
        change.Field.ShouldBe("CcExpression");
        change.OldValue.ShouldBe("accounts@example.com");
        change.NewValue.ShouldBeNull();
        change.Operation.ShouldBe("clear");

        await ApplyAsync(proposal);
        (await _emails.GetByIdAsync(email.Id))!.CcExpression.ShouldBeNullOrEmpty();
    }

    [Theory]
    [InlineData("""{"markup":"\u003Cp\u003ESoft \u0026 warm\u003C/p\u003E","blocks":null}""", """{"markup":"<p>Soft & warm</p>","blocks":null}""")]
    [InlineData("""{"markup":"\u003Cp\u003E","markup":"x"}""", """{"markup":"\u003Cp\u003E","markup":"x"}""")] // not valid: as it is
    [InlineData("""{"markup":"\u003C""", """{"markup":"\u003C""")]
    [InlineData("""C:\temp {x}""", """C:\temp {x}""")]
    public void StoredRichText_IsShownWithoutEscapes(string stored, string shown)
    {
        var changes = McpProposalChangeListBuilder.Build(
            new() { ["description"] = "New" },
            McpProposalState.ForExisting("Product", new() { ["description"] = stored }),
            new Dictionary<string, string>());

        changes.ShouldHaveSingleItem().OldValue.ShouldBe(shown);
    }

    [Fact]
    public async Task ValuesThatAreAlreadyCurrent_AreNotStaged()
    {
        var email = await CreateEmailAsync();

        var staged = await TryStageAsync(McpActionKind.EmailConfiguration, new { id = email.Id, name = email.Name, ccExpression = email.CcExpression });

        staged.Success.ShouldBeFalse();
        staged.Messages.ShouldContain(m => m.Message!.Contains("Nothing would change"));
    }

    [Fact]
    public async Task DiscountRulesThatAreNotSent_StayAsTheyAre()
    {
        var discount = await CreateDiscountAsync();

        var proposal = await StageAsync(McpActionKind.Discount, new { id = discount.Id, value = 15 });
        var change = proposal.Preview!.Changes.ShouldHaveSingleItem();
        (change.Field, change.OldValue, change.NewValue).ShouldBe(("Value", "10", "15"));
        await ApplyAsync(proposal);

        var saved = await ReadDiscountAsync(discount.Id);
        saved.Value.ShouldBe(15m);
        saved.Code.ShouldBe("SAVE");
        saved.RequirementType.ShouldBe(DiscountRequirementType.MinimumPurchaseAmount);
        saved.RequirementValue.ShouldBe(100m);
        saved.TotalUsageLimit.ShouldBe(20);
        saved.Priority.ShouldBe(5);
        saved.CanCombineWithShippingDiscounts.ShouldBeTrue();
    }

    [Fact]
    public async Task ADiscountDateThatEndsIt_ShowsTheNewStatus()
    {
        var discount = await CreateDiscountAsync();

        var proposal = await StageAsync(McpActionKind.Discount, new
        {
            id = discount.Id,
            startsAt = DateTime.UtcNow.AddDays(-3),
            endsAt = DateTime.UtcNow.AddDays(-1)
        });

        var status = proposal.Preview!.Changes.Single(c => c.Field == "Status");
        (status.OldValue, status.NewValue).ShouldBe(("Active", "Expired"));
        await ApplyAsync(proposal);
        (await ReadDiscountAsync(discount.Id)).Status.ShouldBe(DiscountStatus.Expired);
    }

    [Fact]
    public async Task UpsellSettingsThatAreNotSent_StayAsTheyAre()
    {
        var upsells = _fixture.GetService<IUpsellService>();
        var rule = (await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Cross-sell",
            Heading = "You may also like",
            Priority = 7,
            MaxProducts = 2,
            DefaultChecked = true,
            SuppressIfInCart = false
        })).ResultObject!;

        await ApplyAsync(McpActionKind.UpsellRule, new { id = rule.Id, heading = "Goes well with" });

        var saved = (await upsells.GetByIdAsync(rule.Id))!;
        saved.Heading.ShouldBe("Goes well with");
        saved.Name.ShouldBe("Cross-sell");
        saved.Priority.ShouldBe(7);
        saved.MaxProducts.ShouldBe(2);
        saved.DefaultChecked.ShouldBeTrue();
        saved.SuppressIfInCart.ShouldBeFalse();
        saved.Status.ShouldBe(UpsellStatus.Draft);
    }

    [Fact]
    public async Task AShownOldValueThatIsNoLongerTrue_IsNamed_AndNothingIsOverwritten()
    {
        var discount = await CreateDiscountAsync();
        var proposal = await StageAsync(McpActionKind.Discount, new { id = discount.Id, value = 15 });
        (await _discounts.UpdateAsync(discount.Id, new UpdateDiscountParameters { Value = 12m })).Success.ShouldBeTrue();

        var result = await _engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, _engine.User, McpProposalTestEngine.BaseUrl);

        result.Succeeded.ShouldBeFalse();
        result.StatusCode.ShouldBe(409);
        result.ErrorCode.ShouldBe("proposal_stale");
        result.ErrorMessage!.ShouldContain("Discount: SAVE: Value");
        (await ReadDiscountAsync(discount.Id)).Value.ShouldBe(12m);
    }

    [Fact]
    public async Task AProposalFromTheReleasedVersion_CanBeReadAndCancelled_ButNotApplied()
    {
        var discount = await CreateDiscountAsync();
        var proposal = await StageAsync(McpActionKind.Discount, new { id = discount.Id, value = 15 });
        // The released version stored the whole record in the payload and showed one line of it
        await _fixture.DbContext.McpActionProposals.Where(p => p.Id == proposal.Id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.PayloadJson, $$"""{"id":"{{discount.Id}}","name":"SAVE","value":15,"requirementType":"None"}""")
            .SetProperty(p => p.PreviewJson, """{"affectedCount":1,"changes":[{"entity":"Discount: SAVE","field":"Value","oldValue":"10","newValue":"15","operation":"update"}],"warnings":[],"skipped":[]}"""));

        var read = await _engine.Service.GetProposalForUserAsync(proposal.Id, _engine.User);
        read!.RequiresRestaging.ShouldBeTrue();
        read.Preview!.Changes.ShouldHaveSingleItem().Field.ShouldBe("Value");

        var applied = await _engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, _engine.User, McpProposalTestEngine.BaseUrl);
        applied.StatusCode.ShouldBe(409);
        applied.ErrorCode.ShouldBe("proposal_outdated");
        (await ReadDiscountAsync(discount.Id)).Value.ShouldBe(10m);

        (await _engine.Service.CancelAsync(proposal.Id, _engine.User)).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task ArgumentsTheActionDoesNotKnow_AreReportedAsSkipped()
    {
        var discount = await CreateDiscountAsync();

        var proposal = await StageAsync(McpActionKind.Discount, new { id = discount.Id, value = 15, freeForStaff = true });

        proposal.Preview!.Skipped.ShouldContain(s => s.Contains("freeForStaff"));
    }

    private async Task<EmailConfiguration> CreateEmailAsync()
    {
        var created = await _emails.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Order Receipt",
            Topic = "order.created",
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{order.customerEmail}}",
            CcExpression = "accounts@example.com",
            SubjectExpression = "Thanks",
            UseCustomCopy = true,
            HeadingExpression = "Our heading",
            BodyContent = "Our body",
            IncludeOrderSummary = false
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private async Task<Discount> CreateDiscountAsync()
    {
        var created = await _discounts.CreateAsync(new CreateDiscountParameters
        {
            Name = "SAVE",
            Code = "SAVE",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            RequirementType = DiscountRequirementType.MinimumPurchaseAmount,
            RequirementValue = 100m,
            TotalUsageLimit = 20,
            Priority = 5,
            CanCombineWithShippingDiscounts = true
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private Task<Discount> ReadDiscountAsync(Guid id) => _fixture.DbContext.Discounts.AsNoTracking().SingleAsync(d => d.Id == id);

    private Task<Merchello.Core.Shared.Models.CrudResult<McpProposalDetailDto>> TryStageAsync(McpActionKind kind, object arguments) =>
        _engine.Service.StageAsync(kind, _engine.StageContext, JsonSerializer.SerializeToElement(arguments));

    private async Task<McpProposalDetailDto> StageAsync(McpActionKind kind, object arguments)
    {
        var staged = await TryStageAsync(kind, arguments);
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject!;
    }

    private async Task ApplyAsync(McpActionKind kind, object arguments) => await ApplyAsync(await StageAsync(kind, arguments));

    private async Task ApplyAsync(McpProposalDetailDto proposal)
    {
        var result = await _engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, _engine.User, McpProposalTestEngine.BaseUrl);
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
