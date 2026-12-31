using System.Reflection;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>The retry queue holds the orders of every store, so the job must handle each order as its own store.</summary>
[Collection("Integration Tests")]
public class FulfilmentRetryJobStoreScopeTests
{
    private readonly ServiceTestFixture _fixture;

    public FulfilmentRetryJobStoreScopeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task EveryStoresOrderIsRetried_InsideTheScopeOfItsOwnStore()
    {
        var storeContext = _fixture.GetService<IStoreContext>();
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await stores.GetDefaultStoreAsync())!;
        var storeB = await CreateStoreAsync(stores, "retry-b");
        var storeC = await CreateStoreAsync(stores, "retry-c");
        var data = _fixture.CreateDataBuilder();
        var provider = data.CreateFulfilmentProviderConfiguration();
        var orderB = CreateFailedOrder(data, storeB.Id, provider.Id);
        var orderC = CreateFailedOrder(data, storeC.Id, provider.Id);
        await data.SaveChangesAsync();

        var retried = new List<(Guid OrderId, Guid StoreId)>();
        var submissions = new Mock<IFulfilmentSubmissionService>();
        submissions.Setup(x => x.RetryOrderAsync(It.IsAny<RetryFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RetryFulfilmentOrderParameters, CancellationToken>((retry, _) => retried.Add((retry.OrderId, storeContext.CurrentStoreId)))
            .ReturnsAsync(new CrudResult<Order>());
        await using var services = new ServiceCollection()
            .AddSingleton(_fixture.GetService<IFulfilmentService>())
            .AddSingleton(submissions.Object)
            .AddSingleton(Mock.Of<IMerchelloNotificationPublisher>())
            .AddSingleton(storeContext)
            .AddSingleton(stores)
            .BuildServiceProvider();
        var job = new FulfilmentRetryJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new FulfilmentSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<FulfilmentRetryJob>.Instance);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            // The public loop starts with a delay of two minutes.
            var processQueue = typeof(FulfilmentRetryJob).GetMethod("ProcessRetryQueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)processQueue.Invoke(job, [CancellationToken.None])!;

            storeContext.CurrentStoreId.ShouldBe(defaultStore.Id);
        }

        retried.ShouldBe([(orderB, storeB.Id), (orderC, storeC.Id)], ignoreOrder: true);
    }

    private static async Task<MerchelloStore> CreateStoreAsync(IMerchelloMultiStoreService stores, string key) =>
        (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = key, DisplayName = key })).ResultObject!;

    private static Guid CreateFailedOrder(TestDataBuilder data, Guid storeId, Guid providerConfigurationId)
    {
        var invoice = data.CreateInvoice();
        invoice.StoreId = storeId;
        var order = data.CreateOrder(invoice, status: OrderStatus.FulfilmentFailed);
        order.StoreId = storeId;
        order.FulfilmentProviderConfigurationId = providerConfigurationId;
        order.FulfilmentErrorMessage = "The provider was not available.";
        order.FulfilmentRetryCount = 1;
        order.DateUpdated = DateTime.UtcNow.AddDays(-2);
        return order.Id;
    }
}
