using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.BackgroundJobs;

/// <summary>
/// The clean-up jobs that run after every start take their rows in batches. EF Core warns in the log about a batch without
/// an order. Here that warning is an error.
/// </summary>
[Collection("Integration Tests")]
public class CleanUpBatchOrderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CleanUpBatchOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task McpIpHashes_AreReadInAFixedOrder() =>
        await new McpMaintenanceService(StrictScopeProvider()).ReplaceUnkeyedIpHashesAsync();

    [Fact]
    public async Task StoredEmailSecrets_AreReadInAFixedOrder() =>
        await new OutboundDeliveryJob(
            _fixture.GetService<IServiceScopeFactory>(),
            StrictScopeProvider(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new WebhookSettings()),
            Options.Create(new EmailSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<OutboundDeliveryJob>.Instance).HideStoredEmailSecretsAsync(CancellationToken.None);

    private IEFCoreScopeProvider<MerchelloDbContext> StrictScopeProvider() => _fixture.CreateScopeProvider(options =>
        options.ConfigureWarnings(w => w.Throw(
            CoreEventId.RowLimitingOperationWithoutOrderByWarning,
            CoreEventId.FirstWithoutOrderByAndFilterWarning)));
}
