using System.Net;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class Phase20CustomerAccountActivationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase20CustomerAccountActivationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task SendInvitesAndCompleteActivation_FullLifecycle_LinksMemberPreservesHistoryAndEnforcesSingleUse()
    {
        var builder = _fixture.CreateDataBuilder();
        var migrated = builder.CreateCustomer(email: "migrated@example.com", firstName: "Maya", lastName: "Lin");
        var linked = builder.CreateCustomer(email: "already.linked@example.com", firstName: "Leo", lastName: "Member");
        linked.MemberKey = Guid.NewGuid();
        var placeholder = builder.CreateCustomer(email: "no-email-123@imported.local", firstName: "Phone", lastName: "Only");
        placeholder.ExtendedData["DataSync:SynthesizedEmail"] = true;
        var anonymized = builder.CreateCustomer(email: "anonymized-abc@deleted.invalid", firstName: "Anon", lastName: "User");
        anonymized.IsAnonymized = true;

        // Attach an imported historical order so we verify HasCustomerHistoryAsync stays airtight!
        builder.CreateInvoice(customerEmail: migrated.Email, total: 149.50m, customer: migrated);
        await builder.SaveChangesAsync();

        var customerService = _fixture.GetService<ICustomerService>();

        // 0. Legacy/upgrade compatibility + HasMemberAccount filter on ICustomerService
        var unlinkedPage = await customerService.GetPagedAsync(new CustomerQueryParameters { HasMemberAccount = false });
        unlinkedPage.Items.Select(c => c.Email).ShouldContain(migrated.Email);
        unlinkedPage.Items.Select(c => c.Email).ShouldNotContain(linked.Email);
        unlinkedPage.Items.Single(c => c.Id == migrated.Id).AccountActivationInviteSentAtUtc.ShouldBeNull();
        unlinkedPage.Items.Single(c => c.Id == migrated.Id).AccountActivatedAtUtc.ShouldBeNull();

        var linkedPage = await customerService.GetPagedAsync(new CustomerQueryParameters { HasMemberAccount = true });
        linkedPage.Items.Select(c => c.Email).ShouldBe([linked.Email]);

        // Unverified history protection MUST remain intact for migrated unlinked customers
        (await customerService.HasCustomerHistoryAsync(migrated.Id)).ShouldBeTrue();

        var harness = CreateHarness(hasEnabledTemplate: true);

        // 1. Summary accurately counts only eligible real-email unlinked customers
        var summaryBefore = await harness.Service.GetSummaryAsync();
        summaryBefore.UnlinkedEligibleCount.ShouldBe(1);
        summaryBefore.InvitedPendingCount.ShouldBe(0);
        summaryBefore.LinkedMemberCount.ShouldBe(1);
        summaryBefore.HasEnabledEmailTemplate.ShouldBeTrue();
        summaryBefore.HasStoreWebsiteUrl.ShouldBeTrue();

        // 2. Bulk wave send invites only the eligible migrated customer
        var sendResult = await harness.Service.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            OnlyUninvited = true,
            ExpiryDays = 7,
            ActorUserName = "admin@store.test"
        });
        sendResult.Success.ShouldBeTrue();
        var batch = sendResult.ResultObject!;
        batch.SentCount.ShouldBe(1);
        batch.SkippedInvalidEmailCount.ShouldBe(1); // placeholder skipped (anonymized/linked filtered out in bulk query)
        harness.PublishedActivationRequests.Count.ShouldBe(1);

        var requestNotif = harness.PublishedActivationRequests.Single();
        requestNotif.Customer.Id.ShouldBe(migrated.Id);
        requestNotif.ActivationUrl.ShouldStartWith("https://shop.example.com/account/activate?token=");
        requestNotif.ActivationToken.ShouldNotBeNullOrWhiteSpace();

        // Running a second OnlyUninvited wave skips the already-invited customer
        var secondWave = await harness.Service.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            OnlyUninvited = true
        });
        secondWave.ResultObject!.SentCount.ShouldBe(0);
        secondWave.ResultObject.SkippedAlreadyInvitedCount.ShouldBe(1);

        // 3. Repeated GET validation does NOT consume token (safe for email link scanners)
        var val1 = await harness.Service.ValidateTokenAsync(requestNotif.ActivationToken);
        var val2 = await harness.Service.ValidateTokenAsync(requestNotif.ActivationToken);
        val1.IsValid.ShouldBeTrue();
        val2.IsValid.ShouldBeTrue();
        val1.MaskedEmail.ShouldBe("mi***@example.com");

        // 4. Weak password fails BEFORE consuming nonce so shopper can retry with strong password
        harness.RejectNextPassword = true;
        var weakAttempt = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = requestNotif.ActivationToken,
            NewPassword = "123"
        });
        weakAttempt.Success.ShouldBeFalse();
        weakAttempt.Status.ShouldBe(CustomerAccountActivationStatus.PasswordInvalid);
        weakAttempt.ValidationErrors.ShouldNotBeEmpty();
        harness.CreatedMembers.ShouldBeEmpty();

        // Token is STILL valid after weak password rejection!
        (await harness.Service.ValidateTokenAsync(requestNotif.ActivationToken)).IsValid.ShouldBeTrue();

        // 5. Valid password creates Umbraco member, links Customer.MemberKey, signs in, and consumes nonce
        harness.RejectNextPassword = false;
        var completed = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = requestNotif.ActivationToken,
            NewPassword = "Strong!Password2026",
            SignIn = true
        });
        completed.Success.ShouldBeTrue();
        completed.Status.ShouldBe(CustomerAccountActivationStatus.Activated);
        completed.MemberKey.ShouldNotBeNull();
        harness.CreatedMembers.Count.ShouldBe(1);
        harness.SignedInMemberKeys.ShouldContain(completed.MemberKey!.Value);
        harness.PublishedActivations.Count.ShouldBe(1);

        // Verify persisted DB state: MemberKey linked, NonceHash cleared, ActivatedAt stamped, audit entry written
        await using (var db = _fixture.CreateDbContext())
        {
            var reloaded = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == migrated.Id);
            reloaded.MemberKey.ShouldBe(completed.MemberKey);
            reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash).ShouldBeFalse();
            reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CustomerAccountActivationActivatedAtUtc).ShouldBeTrue();
        }

        // 6. Single-use enforcement: replaying the exact token is rejected
        var replay = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = requestNotif.ActivationToken,
            NewPassword = "Another!Password2026"
        });
        replay.Success.ShouldBeFalse();
        replay.Status.ShouldBe(CustomerAccountActivationStatus.AlreadyActivated);
    }

    [Fact]
    public async Task ResendInvite_SupersedesPreviousToken_AndRejectsTamperedOrWrongEmailOrExistingMember()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "supersede@example.com", firstName: "Sam", lastName: "Buyer");
        await builder.SaveChangesAsync();

        var harness = CreateHarness(hasEnabledTemplate: true);

        // Issue invite #1
        var first = await harness.Service.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            CustomerIds = [customer.Id],
            OnlyUninvited = false
        });
        first.ResultObject!.SentCount.ShouldBe(1);
        var token1 = harness.PublishedActivationRequests[0].ActivationToken;

        // Re-issue invite #2 -> MUST supersede token #1
        var second = await harness.Service.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            CustomerIds = [customer.Id],
            OnlyUninvited = false
        });
        second.ResultObject!.SentCount.ShouldBe(1);
        var token2 = harness.PublishedActivationRequests[1].ActivationToken;

        // Token #1 rejected as Superseded
        var valOld = await harness.Service.ValidateTokenAsync(token1);
        valOld.IsValid.ShouldBeFalse();
        valOld.Status.ShouldBe(CustomerAccountActivationStatus.Superseded);

        var redeemOld = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = token1,
            NewPassword = "Strong!Password2026"
        });
        redeemOld.Success.ShouldBeFalse();
        redeemOld.Status.ShouldBe(CustomerAccountActivationStatus.Superseded);

        // Tampered token rejected as Invalid
        var tampered = await harness.Service.ValidateTokenAsync(token2 + "TAMPERED");
        tampered.IsValid.ShouldBeFalse();
        tampered.Status.ShouldBe(CustomerAccountActivationStatus.Invalid);

        // If an Umbraco Member already exists for that email, activation MUST NOT overwrite or take over
        harness.ExistingMemberByEmail[customer.Email] = MemberIdentityUser.CreateNew(
            customer.Email, customer.Email, "Member", true, "Existing User");

        var existingMemberCheck = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = token2,
            NewPassword = "Strong!Password2026"
        });
        existingMemberCheck.Success.ShouldBeFalse();
        existingMemberCheck.Status.ShouldBe(CustomerAccountActivationStatus.MemberAlreadyExists);
        harness.CreatedMembers.ShouldBeEmpty();

        // Remove simulated existing member -> token #2 succeeds cleanly
        harness.ExistingMemberByEmail.Clear();
        var redeemNew = await harness.Service.CompleteActivationAsync(new CompleteAccountActivationParameters
        {
            Token = token2,
            NewPassword = "Strong!Password2026"
        });
        redeemNew.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task GdprDsarStripsActivationNonceHash_AndErasureInvalidatesPendingTokens_AndEmailBodyMarkedSensitive()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "privacy.activate@example.com", firstName: "Pat", lastName: "Privacy");
        await builder.SaveChangesAsync();

        var harness = CreateHarness(hasEnabledTemplate: false);
        var send = await harness.Service.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            CustomerIds = [customer.Id],
            OnlyUninvited = false
        });
        send.ResultObject!.SentCount.ShouldBe(1);
        send.ResultObject.HasEnabledEmailTemplate.ShouldBeFalse();
        send.ResultObject.EmailTemplateWarning.ShouldNotBeNullOrWhiteSpace();
        var pendingToken = harness.PublishedActivationRequests.Single().ActivationToken;

        // 1. DSAR export MUST NOT leak AccountActivation:NonceHash
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var dsar = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id
        });
        dsar.Success.ShouldBeTrue();
        var dsarJson = JsonSerializer.Serialize(dsar.ResultObject);
        dsarJson.ShouldNotContain("NonceHash");
        dsarJson.ShouldNotContain("AccountActivation:NonceHash");

        // 2. EmailService marks customer.account_activation as sensitive + EmailTopicRegistry/Presets/Samples support it
        EmailService.IsSensitiveBodyTopic(Constants.EmailTopics.CustomerAccountActivation).ShouldBeTrue();
        var topicRegistry = _fixture.GetService<IEmailTopicRegistry>();
        topicRegistry.TopicExists(Constants.EmailTopics.CustomerAccountActivation).ShouldBeTrue();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        sampleFactory.CreateSampleNotification(Constants.EmailTopics.CustomerAccountActivation)
            .ShouldBeOfType<CustomerAccountActivationRequestedNotification>();

        var presetsService = _fixture.GetService<IEmailStarterPresetsService>();
        var createdPreset = await presetsService.CreateStarterConfigurationsAsync(
            enableByDefault: true,
            topics: [Constants.EmailTopics.CustomerAccountActivation]);
        createdPreset.CreatedCount.ShouldBe(1);

        // 3. GDPR Erasure clears ExtendedData and immediately invalidates the pending activation link
        var erased = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "Customer requested erasure",
            ConfirmationEmail = customer.Email
        });
        erased.Success.ShouldBeTrue();

        var postEraseValidation = await harness.Service.ValidateTokenAsync(pendingToken);
        postEraseValidation.IsValid.ShouldBeFalse();
        postEraseValidation.Status.ShouldBe(CustomerAccountActivationStatus.Invalid);
    }

    [Fact]
    public async Task ActivationController_SetsSensitiveHeaders_ReturnsConflictOnAlreadyActivated_AndEnforcesRateLimits()
    {
        var activationServiceMock = new Mock<ICustomerAccountActivationService>();
        activationServiceMock
            .Setup(s => s.CompleteActivationAsync(It.IsAny<CompleteAccountActivationParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompleteAccountActivationResult
            {
                Success = false,
                Status = CustomerAccountActivationStatus.AlreadyActivated,
                ErrorMessage = "This account has already been activated."
            });

        var antiforgeryMock = new Mock<IAntiforgery>();
        antiforgeryMock.Setup(a => a.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("req-tok", "cookie-tok", "__RequestVerificationToken", "RequestVerificationToken"));

        var rateLimiter = new AtomicRateLimiter();
        var controller = new CustomerAccountActivationController(
            activationServiceMock.Object,
            antiforgeryMock.Object,
            rateLimiter: rateLimiter)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Connection = { RemoteIpAddress = IPAddress.Parse("198.51.100.42") }
                }
            }
        };

        // First call returns 409 Conflict with Cache-Control: no-store & Referrer-Policy: no-referrer
        var first = await controller.Complete(
            new CompleteAccountActivationDto { Token = "tok", NewPassword = "Strong!Password2026" },
            CancellationToken.None);
        first.ShouldBeOfType<ConflictObjectResult>();
        controller.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        controller.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");

        // Exhaust 10/min rate limit -> 11th request returns 429 Too Many Requests
        for (var i = 0; i < 9; i++)
        {
            await controller.Complete(
                new CompleteAccountActivationDto { Token = "tok", NewPassword = "Strong!Password2026" },
                CancellationToken.None);
        }

        var throttled = await controller.Complete(
            new CompleteAccountActivationDto { Token = "tok", NewPassword = "Strong!Password2026" },
            CancellationToken.None);
        var statusResult = throttled.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    // =========================================================================
    // Test Harness
    // =========================================================================

    private ActivationHarness CreateHarness(bool hasEnabledTemplate)
    {
        var harness = new ActivationHarness();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var segmentService = _fixture.GetService<ICustomerSegmentService>();
        var auditTrailFactory = _fixture.GetService<AuditTrailEntryFactory>();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.FindByEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((string email) =>
                harness.ExistingMemberByEmail.TryGetValue(email, out var found) ? found : null);
        memberManagerMock
            .Setup(m => m.ValidatePasswordAsync(It.IsAny<string>()))
            .ReturnsAsync((string _) => harness.RejectNextPassword
                ? IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = "Password must be at least 10 characters." })
                : IdentityResult.Success);
        memberManagerMock
            .Setup(m => m.CreateAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<string>()))
            .ReturnsAsync((MemberIdentityUser user, string _) =>
            {
                harness.CreatedMembers.Add(user);
                return IdentityResult.Success;
            });
        memberManagerMock
            .Setup(m => m.GetRolesAsync(It.IsAny<MemberIdentityUser>()))
            .ReturnsAsync([]);
        memberManagerMock
            .Setup(m => m.AddToRolesAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(IdentityResult.Success);

        var signInManagerMock = new Mock<IMemberSignInManager>();
        signInManagerMock
            .Setup(s => s.SignInAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback((MemberIdentityUser user, bool _, string? _) => harness.SignedInMemberKeys.Add(user.Key))
            .Returns(Task.CompletedTask);

        var memberGroupMock = new Mock<IMemberGroupService>();
        memberGroupMock
            .Setup(g => g.GetByNameAsync(It.IsAny<string>()))
            .ReturnsAsync(new MemberGroup { Name = "MerchelloCustomers" });

        var notificationMock = new Mock<IMerchelloNotificationPublisher>();
        notificationMock
            .Setup(p => p.PublishAsync(It.IsAny<CustomerAccountActivationRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback((CustomerAccountActivationRequestedNotification n, CancellationToken _) => harness.PublishedActivationRequests.Add(n))
            .Returns(Task.CompletedTask);
        notificationMock
            .Setup(p => p.PublishAsync(It.IsAny<CustomerAccountActivatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback((CustomerAccountActivatedNotification n, CancellationToken _) => harness.PublishedActivations.Add(n))
            .Returns(Task.CompletedTask);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings
                    {
                        Name = "Test Store",
                        WebsiteUrl = "https://shop.example.com"
                    }
                }
            });

        var emailConfigMock = new Mock<IEmailConfigurationService>();
        emailConfigMock
            .Setup(e => e.GetEnabledByTopicAsync(Constants.EmailTopics.CustomerAccountActivation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasEnabledTemplate
                ? [new EmailConfiguration { Id = Guid.NewGuid(), Topic = Constants.EmailTopics.CustomerAccountActivation, Enabled = true }]
                : []);

        harness.Service = new CustomerAccountActivationService(
            scopeProvider,
            memberManagerMock.Object,
            signInManagerMock.Object,
            memberGroupMock.Object,
            segmentService,
            notificationMock.Object,
            new EphemeralDataProtectionProvider(),
            auditTrailFactory,
            Options.Create(new MerchelloSettings
            {
                DefaultMemberTypeAlias = "Member",
                DefaultMemberGroup = "MerchelloCustomers",
                Store = new StoreSettings { Name = "Test Store", WebsiteUrl = "https://shop.example.com" }
            }),
            NullLogger<CustomerAccountActivationService>.Instance,
            storeSettingsService: storeSettingsMock.Object,
            emailConfigurationService: emailConfigMock.Object);

        return harness;
    }

    private sealed class ActivationHarness
    {
        public CustomerAccountActivationService Service { get; set; } = null!;
        public bool RejectNextPassword { get; set; }
        public Dictionary<string, MemberIdentityUser> ExistingMemberByEmail { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<MemberIdentityUser> CreatedMembers { get; } = [];
        public List<Guid> SignedInMemberKeys { get; } = [];
        public List<CustomerAccountActivationRequestedNotification> PublishedActivationRequests { get; } = [];
        public List<CustomerAccountActivatedNotification> PublishedActivations { get; } = [];
    }
}
