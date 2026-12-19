using Merchello.Core;
using Merchello.Core.Email;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Email.Services;

[Collection("Integration Tests")]
public class EmailTemplateDiscoveryServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public EmailTemplateDiscoveryServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void BuiltInRclTemplates_AllTwentyDiscoveredWithCompatibleTopics()
    {
        var discovery = _fixture.GetService<IEmailTemplateDiscoveryService>();
        var templates = discovery.GetAvailableTemplates();

        var expectedTemplates = new[]
        {
            "OrderConfirmation.cshtml",
            "OrderStatusChanged.cshtml",
            "OrderCancelled.cshtml",
            "PaymentReceived.cshtml",
            "PaymentFailed.cshtml",
            "RefundConfirmation.cshtml",
            "InvoiceReminder.cshtml",
            "InvoiceOverdue.cshtml",
            "ShipmentPreparing.cshtml",
            "ShipmentReadyForPickup.cshtml",
            "ShipmentShipped.cshtml",
            "ShipmentPickedUp.cshtml",
            "ShipmentDelivered.cshtml",
            "ShipmentCancelled.cshtml",
            "CustomerWelcome.cshtml",
            "PasswordReset.cshtml",
            "DigitalProductDelivered.cshtml",
            "SupplierOrder.cshtml",
            "LowStockAlert.cshtml",
            "AbandonedCartFirst.cshtml",
            "AbandonedCartReminder.cshtml",
            "AbandonedCartFinal.cshtml"
        };

        foreach (var path in expectedTemplates)
        {
            var match = templates.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));
            match.ShouldNotBeNull($"Built-in RCL template '{path}' should be discovered.");
            match!.Source.ShouldBe("BuiltIn");
            match.CompatibleTopics.ShouldNotBeEmpty($"Built-in RCL template '{path}' should resolve compatible topics.");
        }
    }

    [Fact]
    public void PhysicalHostTemplates_OverrideBuiltIn_ScanRecursively_ExcludePartials_AndRejectTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-email-discovery-{Guid.NewGuid():N}");
        var emailsDir = Path.Combine(tempRoot, "Views", "Emails");
        var customSubDir = Path.Combine(emailsDir, "Custom");
        var sharedDir = Path.Combine(emailsDir, "Shared");
        Directory.CreateDirectory(customSubDir);
        Directory.CreateDirectory(sharedDir);

        try
        {
            // Host override of built-in OrderConfirmation.cshtml
            File.WriteAllText(
                Path.Combine(emailsDir, "OrderConfirmation.cshtml"),
                "@model Merchello.Core.Email.Models.EmailModel<Merchello.Core.Notifications.Order.OrderCreatedNotification>\n<mjml><mj-body></mj-body></mjml>");

            // Custom template in nested directory
            File.WriteAllText(
                Path.Combine(customSubDir, "VipWelcome.cshtml"),
                "@model Merchello.Core.Email.Models.EmailModel<Merchello.Core.Notifications.CustomerNotifications.CustomerCreatedNotification>\n<mjml><mj-body></mj-body></mjml>");

            // Partials and Shared views must be excluded from discovery
            File.WriteAllText(Path.Combine(emailsDir, "_Layout.cshtml"), "<mjml />");
            File.WriteAllText(Path.Combine(sharedDir, "_EmailHeader.cshtml"), "<mj-section />");

            var envMock = new Mock<IHostEnvironment>();
            envMock.SetupGet(e => e.ContentRootPath).Returns(tempRoot);

            var service = new EmailTemplateDiscoveryService(
                Options.Create(new EmailSettings()),
                envMock.Object,
                _fixture.GetService<ICompiledEmailTemplateProvider>(),
                _fixture.GetService<IEmailTopicRegistry>());

            var templates = service.GetAvailableTemplates();

            var overrideTemplate = templates.Single(t => t.Path == "OrderConfirmation.cshtml");
            overrideTemplate.Source.ShouldBe("SiteOverride");
            overrideTemplate.IsHostOverride.ShouldBeTrue();
            overrideTemplate.CompatibleTopics.ShouldContain(Constants.EmailTopics.OrderCreated);

            var customTemplate = templates.Single(t => t.Path == "Custom/VipWelcome.cshtml");
            customTemplate.Source.ShouldBe("SiteCustom");
            customTemplate.CompatibleTopics.ShouldContain(Constants.EmailTopics.CustomerCreated);

            templates.ShouldNotContain(t => t.Path.Contains("_Layout", StringComparison.OrdinalIgnoreCase));
            templates.ShouldNotContain(t => t.Path.Contains("Shared/", StringComparison.OrdinalIgnoreCase));

            // Path traversal must be rejected
            service.TemplateExists("../appsettings.json").ShouldBeFalse();
            service.GetFullPath("../../secret.cshtml").ShouldBeNull();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EmailStarterPresetsService_CreatesAllTwentyDisabledConfigsIdempotently()
    {
        var presetsService = _fixture.GetService<IEmailStarterPresetsService>();
        var configService = _fixture.GetService<IEmailConfigurationService>();

        var firstRun = await presetsService.CreateStarterConfigurationsAsync();
        firstRun.CreatedCount.ShouldBe(40);
        firstRun.SkippedExistingCount.ShouldBe(0);

        var allConfigs = (await configService.QueryAsync(new EmailConfigurationQueryParameters { Page = 1, PageSize = 100 })).Items.ToList();
        allConfigs.Count.ShouldBe(40);
        allConfigs.All(c => !c.Enabled).ShouldBeTrue();
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.PaymentFailed && c.TemplatePath == "PaymentFailed.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.CheckoutAbandonedFirst && c.TemplatePath == "AbandonedCartFirst.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReviewRequest && c.TemplatePath == "ReviewRequest.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.CustomerMarketingConfirmation && c.TemplatePath == "CustomerMarketingConfirmation.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.CustomerAccountActivation && c.TemplatePath == "CustomerAccountActivation.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReturnRequested && c.TemplatePath == "ReturnRequested.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReturnApproved && c.TemplatePath == "ReturnApproved.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReturnRejected && c.TemplatePath == "ReturnRejected.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReturnReceived && c.TemplatePath == "ReturnReceived.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ReturnRefunded && c.TemplatePath == "ReturnRefunded.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionCreated && c.TemplatePath == "SubscriptionCreated.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionRenewed && c.TemplatePath == "SubscriptionRenewed.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionPaymentFailed && c.TemplatePath == "SubscriptionPaymentFailed.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionTrialEnding && c.TemplatePath == "SubscriptionTrialEnding.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionPaused && c.TemplatePath == "SubscriptionPaused.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionResumed && c.TemplatePath == "SubscriptionResumed.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionCancelled && c.TemplatePath == "SubscriptionCancelled.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.SubscriptionEnded && c.TemplatePath == "SubscriptionEnded.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ShipmentReadyForPickup && c.TemplatePath == "ShipmentReadyForPickup.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.ShipmentPickedUp && c.TemplatePath == "ShipmentPickedUp.cshtml");
        allConfigs.ShouldContain(c => c.Topic == Constants.EmailTopics.InventoryBackInStock && c.TemplatePath == "BackInStock.cshtml");

        // Second run must skip all 40 existing topics cleanly
        var secondRun = await presetsService.CreateStarterConfigurationsAsync();
        secondRun.CreatedCount.ShouldBe(0);
        secondRun.SkippedExistingCount.ShouldBe(40);
    }

    [Fact]
    public void MjmlCompiler_CompilesValidMjmlWithoutErrors()
    {
        var compiler = new MjmlCompiler(NullLogger<MjmlCompiler>.Instance);
        var result = compiler.Compile(
            "<mjml><mj-body><mj-section><mj-column><mj-text>Hello Merchello</mj-text></mj-column></mj-section></mj-body></mjml>");

        result.Success.ShouldBeTrue();
        result.Errors.ShouldBeEmpty();
        result.Html.ShouldContain("Hello Merchello");
    }
}
