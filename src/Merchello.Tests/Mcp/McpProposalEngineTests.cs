using System.Text.Json;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class McpProposalEngineTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpProposalEngineTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ProposalEngine_TypedConfirmationMismatch_RejectsWithoutCallingHandler()
    {
        var handler = new FakeProposalHandler(McpActionKind.StoreSetup, requiresTypedConfirm: true, confirmPhrase: "APPLY SETUP");
        var service = CreateProposalService([handler]);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);

        var staged = await service.StageAsync(
            McpActionKind.StoreSetup,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"storeName":"Demo"}""").RootElement);
        staged.Success.ShouldBeTrue();

        var wrongConfirm = await service.ExecuteAsync(staged.ResultObject!.Id, "WRONG PHRASE", admin, "https://shop.example.com");
        wrongConfirm.Succeeded.ShouldBeFalse();
        wrongConfirm.StatusCode.ShouldBe(400);
        wrongConfirm.ErrorCode.ShouldBe("confirmation_mismatch");
        handler.ExecutionCount.ShouldBe(0);

        // Correct confirmation (case-insensitive + trimmed) succeeds
        var ok = await service.ExecuteAsync(staged.ResultObject.Id, "  apply setup  ", admin, "https://shop.example.com");
        ok.Succeeded.ShouldBeTrue();
        ok.StatusCode.ShouldBe(200);
        ok.Proposal!.Status.ShouldBe(nameof(McpProposalStatus.Executed));
        handler.ExecutionCount.ShouldBe(1);
    }

    [Fact]
    public async Task ProposalEngine_ExpiredProposal_Returns409WithoutCallingHandler()
    {
        var handler = new FakeProposalHandler(McpActionKind.UpdateStoreSettings, requiresTypedConfirm: false);
        var service = CreateProposalService([handler]);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);

        var staged = await service.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"storeName":"Updated"}""").RootElement);
        staged.Success.ShouldBeTrue();

        // Force proposal into expired state in DB
        await _fixture.DbContext.McpActionProposals
            .Where(p => p.Id == staged.ResultObject!.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));

        var result = await service.ExecuteAsync(staged.ResultObject!.Id, null, admin, "https://shop.example.com");
        result.Succeeded.ShouldBeFalse();
        result.StatusCode.ShouldBe(409);
        result.ErrorCode.ShouldBe("proposal_expired");
        handler.ExecutionCount.ShouldBe(0);
    }

    [Fact]
    public async Task ProposalEngine_StaleSnapshotHash_Returns409WithoutCallingHandler()
    {
        var handler = new FakeProposalHandler(McpActionKind.UpdateStoreSettings, requiresTypedConfirm: false)
        {
            CurrentSnapshotValue = "version-1"
        };
        var service = CreateProposalService([handler]);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);

        var staged = await service.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"storeName":"Updated"}""").RootElement);
        staged.Success.ShouldBeTrue();

        // Underlying entity mutates between stage and execute
        handler.CurrentSnapshotValue = "version-2-drifted";

        var result = await service.ExecuteAsync(staged.ResultObject!.Id, null, admin, "https://shop.example.com");
        result.Succeeded.ShouldBeFalse();
        result.StatusCode.ShouldBe(409);
        result.ErrorCode.ShouldBe("proposal_stale");
        handler.ExecutionCount.ShouldBe(0);
    }

    [Fact]
    public async Task ProposalEngine_ConcurrentDoubleExecuteRace_ExecutesExactlyOnce()
    {
        var handler = new FakeProposalHandler(McpActionKind.UpdateStoreSettings, requiresTypedConfirm: false)
        {
            ExecutionDelayMs = 80
        };
        var service = CreateProposalService([handler]);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);

        var staged = await service.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"storeName":"Race"}""").RootElement);
        staged.Success.ShouldBeTrue();
        var proposalId = staged.ResultObject!.Id;

        var task1 = Task.Run(() => service.ExecuteAsync(proposalId, null, admin, "https://shop.example.com"));
        var task2 = Task.Run(() => service.ExecuteAsync(proposalId, null, admin, "https://shop.example.com"));
        var results = await Task.WhenAll(task1, task2);

        handler.ExecutionCount.ShouldBe(1);
        results.Count(r => r.Succeeded).ShouldBe(1);
        results.Count(r => !r.Succeeded && r.StatusCode == 409).ShouldBe(1);
    }

    [Fact]
    public async Task ProposalEngine_MissingLivePermission_Returns403AndRejectsSecretInput()
    {
        var handler = new FakeProposalHandler(McpActionKind.UpdateStoreSettings, requiresTypedConfirm: false);
        var service = CreateProposalService([handler]);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);
        var readOnlyUser = CreateUser(MerchelloPermissions.Settings.Read);

        // Layer 3: Any secret pattern in arguments is hard-rejected on stage
        var secretAttempt = await service.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"note":"sk_live_secret1234567890"}""").RootElement);
        secretAttempt.Success.ShouldBeFalse();

        var staged = await service.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"storeName":"Safe"}""").RootElement);
        staged.Success.ShouldBeTrue();

        // Layer 8: Executing user lacking Settings.Write is blocked with 403
        var denied = await service.ExecuteAsync(staged.ResultObject!.Id, null, readOnlyUser, "https://shop.example.com");
        denied.Succeeded.ShouldBeFalse();
        denied.StatusCode.ShouldBe(403);
        denied.ErrorCode.ShouldBe("forbidden");
        handler.ExecutionCount.ShouldBe(0);
    }

    [Fact]
    public async Task ProposalEngine_VelocityAndBlastRadiusCaps_Enforce429()
    {
        var handler = new FakeProposalHandler(McpActionKind.UpdateStoreSettings, requiresTypedConfirm: false);
        var service = CreateProposalService([handler], maxExecutionsPerHour: 1, maxAffectedPerDay: 5);
        var admin = CreateUser(MerchelloPermissions.Settings.Write);

        var p1 = await service.StageAsync(McpActionKind.UpdateStoreSettings, CreateStageContext(admin), JsonDocument.Parse("{}").RootElement);
        var p2 = await service.StageAsync(McpActionKind.UpdateStoreSettings, CreateStageContext(admin), JsonDocument.Parse("{}").RootElement);
        p1.Success.ShouldBeTrue();
        p2.Success.ShouldBeTrue();

        (await service.ExecuteAsync(p1.ResultObject!.Id, null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();

        var capped = await service.ExecuteAsync(p2.ResultObject!.Id, null, admin, "https://shop.example.com");
        capped.Succeeded.ShouldBeFalse();
        capped.StatusCode.ShouldBe(429);
        capped.ErrorCode.ShouldBe("velocity_cap_exceeded");
    }

    [Theory]
    [InlineData("Bearer mch_mcp_faketoken123456")]
    [InlineData("Bearer mch_live_fakeapikey123456")]
    public async Task BackofficeProposalsController_RejectsMcpBearerTokensOnExecute(string authHeader)
    {
        var proposalServiceMock = new Mock<IMcpProposalService>();
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        var permServiceMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permServiceMock.Setup(p => p.GetCurrentUser()).Returns(CreateUser(MerchelloPermissions.Settings.Write));

        var controller = new McpProposalsApiController(
            proposalServiceMock.Object,
            storeSettingsMock.Object,
            permServiceMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = authHeader;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.ExecuteProposal(Guid.NewGuid(), new ExecuteMcpProposalDto { TypedConfirmation = "APPLY" });
        result.ShouldBeOfType<UnauthorizedObjectResult>();
        proposalServiceMock.Verify(
            s => s.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<IUser>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private McpProposalService CreateProposalService(
        IEnumerable<IMcpProposalHandler> handlers,
        int maxExecutionsPerHour = 20,
        int maxAffectedPerDay = 500)
    {
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Mcp = new MerchelloStoreMcpSettings
            {
                Enabled = true,
                AllowWriteProposals = true
            }
        };
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettings()).Returns(runtime);
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);

        var optsMonitor = new Mock<IOptionsMonitor<McpOptions>>();
        optsMonitor.SetupGet(m => m.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = true,
            ProposalTtlMinutes = 15,
            MaxExecutionsPerHour = maxExecutionsPerHour,
            MaxAffectedRecordsPerDay = maxAffectedPerDay
        });

        return new McpProposalService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<McpActionProposalFactory>(),
            handlers,
            storeSettingsMock.Object,
            _fixture.GetService<IMerchelloPermissionEvaluator>(),
            _fixture.GetService<IMcpAuditService>(),
            optsMonitor.Object,
            Mock.Of<ILogger<McpProposalService>>());
    }

    private static McpProposalStageContext CreateStageContext(IUser user) => new()
    {
        CredentialKind = "oauth",
        CredentialId = Guid.NewGuid().ToString("D"),
        UserKey = user.Key,
        UserName = user.Username,
        BaseUrl = "https://shop.example.com"
    };

    private static IUser CreateUser(params string[] permissions)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("editors");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("backoffice-user");
        user.SetupGet(u => u.Name).Returns("Backoffice User");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    private sealed class FakeProposalHandler(
        McpActionKind kind,
        bool requiresTypedConfirm,
        string? confirmPhrase = null) : IMcpProposalHandler
    {
        private int _executionCount;
        public int ExecutionCount => Volatile.Read(ref _executionCount);
        public string CurrentSnapshotValue { get; set; } = "initial-snapshot";
        public int ExecutionDelayMs { get; set; }

        public McpActionKind ActionKind => kind;
        public McpProposalMode Mode => McpProposalMode.DirectExecute;
        public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];
        public bool RequiresTypedConfirm => requiresTypedConfirm;

        public string? BuildConfirmationPhrase(McpProposalPreview preview) => confirmPhrase;

        public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default) =>
            Task.FromResult<McpProposalState?>(McpProposalState.ForNew(
                "Store",
                [new McpProposalChangeItem { Entity = "Store", Field = "Name", OldValue = "Old", NewValue = "New" }]));

        public Task<CrudResult<McpStagedProposalData>> StageAsync(
            McpProposalStageContext context,
            JsonElement arguments,
            CancellationToken ct = default)
        {
            var result = new CrudResult<McpStagedProposalData>
            {
                ResultObject = new McpStagedProposalData
                {
                    ActionKind = kind,
                    Mode = Mode,
                    Title = $"Fake {kind}",
                    Summary = "Test proposal",
                    PayloadJson = arguments.GetRawText(),
                    Preview = new McpProposalPreview
                    {
                        AffectedCount = 1
                    },
                    TargetIds = ["default"],
                    SnapshotHash = McpCryptoHelper.ComputeSha256Hex(CurrentSnapshotValue),
                    ConfirmationPhrase = confirmPhrase,
                    RequiresTypedConfirm = requiresTypedConfirm,
                    RequiredPermissions = RequiredPermissions
                }
            };
            return Task.FromResult(result);
        }

        public Task<string> ComputeSnapshotHashAsync(
            JsonElement payload,
            IReadOnlyList<string> targetIds,
            CancellationToken ct = default) =>
            Task.FromResult(McpCryptoHelper.ComputeSha256Hex(CurrentSnapshotValue));

        public async Task<CrudResult<object>> ExecuteAsync(
            McpActionProposal proposal,
            McpProposalExecuteContext context,
            CancellationToken ct = default)
        {
            if (ExecutionDelayMs > 0)
            {
                await Task.Delay(ExecutionDelayMs, ct);
            }

            Interlocked.Increment(ref _executionCount);
            return new CrudResult<object> { ResultObject = new { applied = true } };
        }
    }
}
