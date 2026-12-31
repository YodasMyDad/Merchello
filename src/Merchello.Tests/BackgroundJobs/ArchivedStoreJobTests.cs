using System.Reflection;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Discounts.Services;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.BackgroundJobs;

/// <summary>
/// An archived store sells nothing, but it can still have paid orders, stock that is held and messages that wait.
/// The jobs that finish such business go on. The jobs that bring in new business, or chase customers, stop.
/// </summary>
[Collection("Integration Tests")]
public class ArchivedStoreJobTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private MerchelloStore _store = null!;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var stores = fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        _store = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "closed", DisplayName = "Closed" })).ResultObject!;
        fixture.DbContext.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(typeof(UpsellStatusJob), "ReleaseExpiredPostPurchaseHoldsAsync", true)]
    [InlineData(typeof(UnpaidInvoiceExpirationJob), "RunExpirationCycleAsync", true)]
    [InlineData(typeof(OutboundDeliveryJob), "ProcessPendingRetriesAsync", true)]
    [InlineData(typeof(FulfilmentPollingJob), "PollAllProvidersAsync", true)]
    [InlineData(typeof(DraftOrderExpiryJob), "RunCycleAsync", true)]
    [InlineData(typeof(ExchangeRateRefreshJob), "RefreshOnceAsync", true)]
    [InlineData(typeof(GiftCardExpirationJob), "RunCycleAsync", true)]
    [InlineData(typeof(UpsellStatusJob), "UpdateExpiredUpsellsAsync", false)]
    [InlineData(typeof(InvoiceReminderJob), "ProcessInvoiceRemindersAsync", false)]
    [InlineData(typeof(BackInStockNotificationJob), "ProcessAllStoresAsync", false)]
    [InlineData(typeof(AbandonedCheckoutDetectionJob), "RunDetectionCycleAsync", false)]
    [InlineData(typeof(DiscountStatusJob), "UpdateExpiredDiscountsAsync", false)]
    [InlineData(typeof(ProductFeedRefreshJob), "RefreshEnabledFeedsAsync", false)]
    public async Task Job_WorksForAnArchivedStore_OnlyWhenItFinishesBusiness(Type job, string cycle, bool isWorking)
    {
        (await RunAsync(job, cycle)).ShouldContain("closed", "the store is open");
        await ArchiveAsync();

        var visited = await RunAsync(job, cycle);

        visited.ShouldContain("default");
        visited.Contains("closed").ShouldBe(isWorking);
    }

    [Fact]
    public void EveryJobThatVisitsTheStores_IsInTheListAbove()
    {
        var folder = Path.Combine(RepositoryRoot.Path, "src");
        var jobs = new[] { "Merchello.Core", "Merchello" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(folder, project), "*Job.cs", SearchOption.AllDirectories))
            .Where(file => File.ReadAllText(file).Contains("MultiStoreBackgroundJobHelper."))
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .ToList();
        var listedIn = GetType().GetMethod(nameof(Job_WorksForAnArchivedStore_OnlyWhenItFinishesBusiness))!;
        var listed = listedIn
            .GetCustomAttributes<InlineDataAttribute>()
            .SelectMany(row => row.GetData(listedIn))
            .Select(row => ((Type)row[0]!).Name)
            // Its cycle has no method of its own. ReviewInvitationJobTests covers it.
            .Append(nameof(ReviewInvitationJob))
            .Distinct();

        jobs.ShouldBe(listed, ignoreOrder: true);
    }

    [Fact]
    public async Task PaidOrderOfAnArchivedStore_IsReleased_WhenItsHoldEnds()
    {
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Warehouse", "GB");
        var invoice = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.OnHold);
        invoice.StoreId = order.StoreId = _store.Id;
        var windowEnd = DateTime.UtcNow.AddMinutes(-1);
        invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
        {
            ["PostPurchaseEligible"] = true,
            ["PostPurchaseWindowStartUtc"] = windowEnd.AddMinutes(-5).ToString("O"),
            ["PostPurchaseWindowEndsUtc"] = windowEnd.ToString("O"),
            ["PostPurchaseProviderAlias"] = "stripe",
            ["PostPurchaseOriginalOrderStatus"] = $"{{\"{order.Id}\":{(int)OrderStatus.ReadyToFulfill}}}"
        };
        await builder.SaveChangesAsync();
        await ArchiveAsync();

        await RunAsync(typeof(UpsellStatusJob), "ReleaseExpiredPostPurchaseHoldsAsync");

        await using var db = fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task GiftCardOfAnArchivedStore_SendsNoReminderToSpendIt()
    {
        var card = fixture.GetService<GiftCardFactory>().Create(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "GBP",
            ExpirationDate = DateTime.UtcNow.AddDays(2)
        });
        card.StoreId = _store.Id;
        fixture.DbContext.GiftCards.Add(card);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        await ArchiveAsync();

        await RunAsync(typeof(GiftCardExpirationJob), "RunCycleAsync");

        await using var db = fixture.CreateDbContext();
        var stored = await db.GiftCards.AsNoTracking().SingleAsync(g => g.Id == card.Id);
        stored.Status.ShouldBe(GiftCardStatus.Active);
        stored.DateUpdated.ShouldBe(card.DateUpdated, "the reminder marks the card");
    }

    private async Task ArchiveAsync()
    {
        (await fixture.GetService<IMerchelloMultiStoreService>().ArchiveStoreAsync(_store.Id)).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>Runs one cycle of the job and returns the keys of the stores in which it asked for a service.</summary>
    private async Task<HashSet<string>> RunAsync(Type job, string cycle)
    {
        var visited = new HashSet<string>();
        var scopes = new RecordingScopeFactory(fixture.GetService<IServiceScopeFactory>(), fixture.GetService<IStoreContext>(), visited);
        var instance = job.GetConstructors().Single().Invoke(job.GetConstructors().Single().GetParameters().Select(p =>
            p.ParameterType == typeof(IServiceScopeFactory) ? scopes
            : fixture.ServiceProvider.GetService(p.ParameterType) ??
              (p.HasDefaultValue ? null : ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))!).Object)).ToArray());
        var method = job.GetMethod(cycle, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).ShouldNotBeNull();
        var arguments = method.GetParameters().Select(object? (p) =>
            p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : p.ParameterType == typeof(TimeSpan) ? TimeSpan.FromHours(1)
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType)
            : null).ToArray();
        await (Task)method.Invoke(instance, arguments)!;
        fixture.DbContext.ChangeTracker.Clear();
        return visited;
    }

    private sealed class RecordingScopeFactory(IServiceScopeFactory inner, IStoreContext store, HashSet<string> visited) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new RecordingScope(inner.CreateScope(), store, visited);
    }

    private sealed class RecordingScope(IServiceScope inner, IStoreContext store, HashSet<string> visited) : IServiceScope, IServiceProvider
    {
        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType)
        {
            visited.Add(store.CurrentStoreKey);
            return inner.ServiceProvider.GetService(serviceType);
        }

        public void Dispose() => inner.Dispose();
    }
}
