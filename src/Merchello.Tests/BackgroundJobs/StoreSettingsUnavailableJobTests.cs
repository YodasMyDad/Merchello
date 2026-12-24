using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.BackgroundJobs;

/// <summary>
/// A job that cannot read the store settings does nothing, keeps running, and tries again a minute later.
/// </summary>
public class StoreSettingsUnavailableJobTests
{
    private readonly List<TimeSpan> _waits = [];
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly Mock<IMerchelloStoreSettingsService> _settings = new();
    private int _failures = 1;
    private int _runs;

    public StoreSettingsUnavailableJobTests()
    {
        var runtime = new MerchelloStoreRuntimeSettings();
        runtime.AbandonedCheckout.Enabled = true;
        runtime.Checkout.UnpaidInvoiceExpirationHours = 24;
        _settings
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _failures-- > 0
                ? throw new StoreSettingsUnavailableException("default", new TimeoutException())
                : runtime);
    }

    [Fact]
    public async Task AbandonedCheckouts()
    {
        var service = new Mock<IAbandonedCheckoutService>();
        service
            .Setup(x => x.DetectAbandonedCheckoutsAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(RunAsync);

        await ShouldSkipOneRunAsync(service.Object, (scopes, seed, state) => new AbandonedCheckoutDetectionJob(
            scopes, seed, Options.Create(new AbandonedCheckoutSettings()), state, NullLogger<AbandonedCheckoutDetectionJob>.Instance)
        {
            Delay = WaitAsync
        });
    }

    [Fact]
    public async Task UnpaidInvoices()
    {
        var service = new Mock<IUnpaidInvoiceExpirationService>();
        service
            .Setup(x => x.ExpireUnpaidCheckoutInvoicesAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => RunAsync());

        await ShouldSkipOneRunAsync(service.Object, (scopes, seed, state) => new UnpaidInvoiceExpirationJob(
            scopes, seed, Options.Create(new CheckoutSettings()), state, NullLogger<UnpaidInvoiceExpirationJob>.Instance)
        {
            Delay = WaitAsync
        });
    }

    [Fact]
    public async Task InvoiceReminders()
    {
        var service = new Mock<IInvoiceReminderService>();
        service
            .Setup(x => x.ProcessRemindersAsync(It.IsAny<InvoiceReminderSettings>(), It.IsAny<CancellationToken>()))
            .Callback(() => RunAsync())
            .ReturnsAsync(new InvoiceReminderResult(0, 0));

        await ShouldSkipOneRunAsync(service.Object, (scopes, seed, state) => new InvoiceReminderJob(
            scopes, seed, Options.Create(new InvoiceReminderSettings()), state, NullLogger<InvoiceReminderJob>.Instance)
        {
            Delay = WaitAsync
        });
    }

    private async Task ShouldSkipOneRunAsync<TService>(
        TService service,
        Func<IServiceScopeFactory, ISeedDataInstallationState, IRuntimeState, BackgroundService> createJob)
        where TService : class
    {
        await using var services = new ServiceCollection()
            .AddSingleton(service)
            .AddSingleton(_settings.Object)
            .BuildServiceProvider();
        using var job = createJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<IRuntimeState>(x => x.Level == RuntimeLevel.Run));

        await job.StartAsync(CancellationToken.None);
        await job.ExecuteTask!;

        _runs.ShouldBe(1);
        // The wait at start-up, the short wait after the failed read, and the normal one after the run
        _waits.Count.ShouldBe(3);
        _waits[1].ShouldBe(TimeSpan.FromMinutes(1));
        _waits[2].ShouldBeGreaterThan(TimeSpan.FromMinutes(1));
    }

    private Task RunAsync()
    {
        _runs++;
        return Task.CompletedTask;
    }

    private Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        _waits.Add(delay);
        if (_waits.Count < 3)
        {
            return Task.CompletedTask;
        }

        _stop.Cancel();
        return Task.FromCanceled(_stop.Token);
    }
}
