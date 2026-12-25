using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Http;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Stages and applies proposals in the in-process site, with the site's own handlers and services.
/// </summary>
internal sealed class McpProposalReviewHost(MerchelloHttpFixture site)
{
    private const string BaseUrl = "https://localhost";

    /// <summary>
    /// On SQLite: once the supplier's email exists, the order cannot be saved any more, so the outcome of the release is
    /// lost. Drop the trigger r2_o afterwards.
    /// </summary>
    public const string LoseTheOutcomeOfTheReleaseSql =
        "CREATE TRIGGER r2_o BEFORE UPDATE ON merchelloOrders " +
        "WHEN EXISTS (SELECT 1 FROM merchelloOutboundDeliveries d WHERE d.EntityId = NEW.Id AND d.Topic = 'fulfilment.supplier_order') " +
        "BEGIN SELECT RAISE(FAIL, 'r2 stop'); END";

    public IServiceProvider Services => site.Services;

    /// <summary>The store of the proposals. The default store when not set.</summary>
    public Guid? StoreId { get; set; }

    public Task SeedAsync(Action<TestDataBuilder> seed) => site.SeedAsync(seed);

    public async Task<McpProposalDetailDto> StageAsync(McpActionKind kind, object arguments) =>
        await UseAsync(async (service, _, user) =>
        {
            var staged = await StageAsync(service, user, kind, arguments);
            staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
            return staged.ResultObject!;
        });

    public async Task<McpProposalExecutionResult> ApplyAsync(McpProposalDetailDto proposal, Dictionary<string, string>? secrets = null) =>
        await UseAsync((service, _, user) => proposal.Mode == nameof(McpProposalMode.ProviderSecretHandoff)
            ? service.CompleteProviderHandoffAsync(
                proposal.Id,
                new CompleteProviderHandoffDto { SecretFields = secrets ?? [], TypedConfirmation = proposal.ConfirmationPhrase },
                user,
                BaseUrl)
            : service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, user, BaseUrl));

    /// <summary>Applies a proposal for a request that can be cancelled.</summary>
    public Task<McpProposalExecutionResult> ApplyAsync(McpProposalDetailDto proposal, CancellationToken ct) =>
        UseAsync((service, _, user) => service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, user, BaseUrl, ct));

    /// <summary>Applies a proposal while somebody else changes something between the last check and the save.</summary>
    public Task<McpProposalExecutionResult> ApplyAsync(McpProposalDetailDto proposal, Func<Task> beforeSave) =>
        UseAsync((service, _, user) => service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, user, BaseUrl), (_, handler) => new InterruptedProposalHandler(handler, beforeSave));

    /// <summary>Applies a proposal while something happens just before the handler calls a method of one of its services.</summary>
    public Task<McpProposalExecutionResult> ApplyAsync<TService>(McpProposalDetailDto proposal, string methodName, Action before)
        where TService : class =>
        UseAsync(
            (service, _, user) => service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, user, BaseUrl),
            (services, handler) => handler.ActionKind.ToString() == proposal.ActionKind
                ? (IMcpProposalHandler)ActivatorUtilities.CreateInstance(
                    services,
                    handler.GetType(),
                    InterruptedService<TService>.Create(services.GetRequiredService<TService>(), methodName, before))
                : handler);

    /// <summary>Stages and applies a proposal that must succeed.</summary>
    public async Task ChangeAsync(McpActionKind kind, object arguments)
    {
        var result = await ApplyAsync(await StageAsync(kind, arguments));
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
    }

    /// <summary>Stages a proposal that must be refused and returns the reason.</summary>
    public Task<string> RefusedAsync(McpActionKind kind, object arguments) =>
        UseAsync(async (service, _, user) =>
        {
            var staged = await StageAsync(service, user, kind, arguments);
            staged.Success.ShouldBeFalse();
            return string.Join("; ", staged.Messages.Select(m => m.Message));
        });

    /// <summary>A second store next to the default one. It is made once.</summary>
    public async Task<Guid> SecondStoreAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var stores = scope.ServiceProvider.GetRequiredService<IMerchelloMultiStoreService>();
        if (await stores.GetStoreByKeyAsync("second-store") is { } existing)
        {
            return existing.Id;
        }

        var created = await stores.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Second store",
            StoreKey = "second-store",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "IE",
            StoreMode = StoreMode.Advanced
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        return created.ResultObject!.Id;
    }

    /// <summary>A store in simple mode has one warehouse.</summary>
    public async Task AllowMoreWarehousesAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var stores = scope.ServiceProvider.GetRequiredService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var store = (await stores.GetDefaultStoreAsync())!;
        var updated = await stores.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = store.Id,
            DisplayName = store.DisplayName,
            IsDefault = true,
            StoreMode = StoreMode.Advanced
        });
        updated.Success.ShouldBeTrue(string.Join("; ", updated.Messages.Select(m => m.Message)));
    }

    public Task<List<McpProposalChangeItem>> ListChangesAsync(McpActionKind kind, string payloadJson) =>
        UseAsync(async (_, handlers, _) =>
        {
            using var payload = JsonDocument.Parse(payloadJson);
            var state = await handlers.Single(h => h.ActionKind == kind).ReadCurrentStateAsync(payload.RootElement);
            return McpProposalChangeListBuilder.Build(
                (JsonObject)JsonNode.Parse(payloadJson)!,
                state.ShouldNotBeNull(),
                new Dictionary<string, string>());
        });

    public async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        await using var services = Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }

    public Task<string> PayloadOfAsync(Guid proposalId) =>
        QueryAsync(db => db.McpActionProposals.Where(p => p.Id == proposalId).Select(p => p.PayloadJson!).SingleAsync());

    private static Task<CrudResult<McpProposalDetailDto>> StageAsync(McpProposalService service, IUser user, McpActionKind kind, object arguments) =>
        service.StageAsync(
            kind,
            new McpProposalStageContext
            {
                CredentialKind = "oauth",
                CredentialId = Guid.NewGuid().ToString("D"),
                UserKey = user.Key,
                UserName = user.Username,
                CurrentUser = user,
                BaseUrl = BaseUrl
            },
            JsonSerializer.SerializeToElement(arguments));

    private async Task<T> UseAsync<T>(
        Func<McpProposalService, List<IMcpProposalHandler>, IUser, Task<T>> work,
        Func<IServiceProvider, IMcpProposalHandler, IMcpProposalHandler>? replaceHandler = null)
    {
        await using var scope = Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var handlers = services.GetServices<IMcpProposalHandler>()
            .Select(h => replaceHandler?.Invoke(services, h) ?? h)
            .ToList();
        var user = (await services.GetRequiredService<IUserService>().GetAsync(UmbracoConstants.Security.SuperUserKey))!;

        var options = new Mock<IOptionsMonitor<McpOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = true,
            MaxExecutionsPerHour = 1000,
            MaxAffectedRecordsPerDay = 100000
        });
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings
        {
            Mcp = new MerchelloStoreMcpSettings { Enabled = true, AllowWriteProposals = true }
        });

        var service = new McpProposalService(
            services.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            services.GetRequiredService<McpActionProposalFactory>(),
            handlers,
            settings.Object,
            services.GetRequiredService<IMerchelloPermissionEvaluator>(),
            services.GetRequiredService<IMcpAuditService>(),
            options.Object,
            NullLogger<McpProposalService>.Instance,
            services.GetService<IStoreContext>(),
            services.GetService<IMerchelloMultiStoreService>(),
            services.GetService<IUserService>(),
            services.GetService<IEntityService>());

        var store = await FindStoreAsync(services);
        using var storeScope = BeginStoreScope(services, store);
        return await work(service, handlers, user);
    }

    /// <summary>The store that the site finds for every request. There is none until something saves the store.</summary>
    public async Task<MerchelloStore?> FindStoreAsync(IServiceProvider services)
    {
        var stores = services.GetRequiredService<IMerchelloMultiStoreService>();
        return StoreId.HasValue ? await stores.GetStoreByIdAsync(StoreId.Value) : await stores.GetDefaultStoreAsync();
    }

    public static IDisposable? BeginStoreScope(IServiceProvider services, MerchelloStore? store) =>
        store == null ? null : services.GetRequiredService<IStoreContext>().BeginScope(store.Id, store.StoreKey, store.IsDefault);
}
