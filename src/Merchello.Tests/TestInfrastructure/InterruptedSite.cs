using Merchello.Core;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.Checkout;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A site that stops in the middle of its work: from that moment nothing of it reaches the database. Emails and webhooks go
/// through the real handlers into the outbox.
/// </summary>
internal sealed class InterruptedSite : IMerchelloNotificationPublisher
{
    private readonly ServiceTestFixture _fixture;
    private readonly DatabaseOutage _outage = new();
    private readonly IMerchelloNotificationPublisher _emailsOnly;
    private readonly IMerchelloNotificationPublisher _emailsAndWebhooks;

    public InterruptedSite(ServiceTestFixture fixture, params IInterceptor[] interceptors)
    {
        _fixture = fixture;
        ScopeProvider = fixture.CreateScopeProvider([_outage, .. interceptors]);
        _emailsOnly = CreatePublisher(hasWebhooks: false);
        _emailsAndWebhooks = CreatePublisher(hasWebhooks: true);
        Invoices = ActivatorUtilities.CreateInstance<InvoiceService>(fixture.ServiceProvider, this, ScopeProvider);
    }

    public IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider { get; }

    public InvoiceService Invoices { get; }

    /// <summary>The names of the notifications that were published to the end.</summary>
    public List<string> Published { get; } = [];

    /// <summary>The site stops at the first notification of this type, before it is handled.</summary>
    public Type? StopsBefore { get; set; }

    /// <summary>The site stops when the emails of this notification are stored and its webhooks are not.</summary>
    public Type? StopsBetweenEmailsAndWebhooks { get; set; }

    /// <summary>The site stops when this notification is handled.</summary>
    public Type? StopsAfter { get; set; }

    public Func<INotification, Task>? OnPublishing { get; set; }

    /// <summary>What the job logged for whoever looks after the site, in all its runs.</summary>
    public List<string> Warnings { get; } = [];

    public Exception Stop()
    {
        _outage.Start(isTotal: true);
        return new InvalidOperationException("The site stopped.");
    }

    public void Start()
    {
        _outage.End();
        StopsBefore = StopsAfter = StopsBetweenEmailsAndWebhooks = null;
        _fixture.DbContext.ChangeTracker.Clear();
    }

    public async Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        if (OnPublishing != null)
        {
            await OnPublishing(notification);
        }

        var type = notification!.GetType();
        if (type == StopsBefore)
        {
            throw Stop();
        }

        if (type == StopsBetweenEmailsAndWebhooks)
        {
            await _emailsOnly.PublishAsync(notification, cancellationToken);
            throw Stop();
        }

        await _emailsAndWebhooks.PublishAsync(notification, cancellationToken);
        Published.Add(type.Name);
        if (type == StopsAfter)
        {
            throw Stop();
        }
    }

    public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification =>
        Task.FromResult(false);

    /// <summary>One email and one webhook for each of the topics.</summary>
    public async Task SubscribeToAsync(params string[] topics)
    {
        await using var db = _fixture.CreateDbContext();
        foreach (var topic in topics)
        {
            db.WebhookSubscriptions.Add(new WebhookSubscription
            {
                Id = Guid.NewGuid(),
                Name = topic,
                Topic = topic,
                TargetUrl = "https://127.0.0.1:1/hook",
                Secret = "secret",
                IsActive = true
            });
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = topic,
                Topic = topic,
                Enabled = true,
                TemplatePath = "None.cshtml",
                SubjectExpression = topic,
                ToExpression = "buyer@example.com"
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>What is in the outbox, for example "Webhook order.created", in alphabetical order.</summary>
    public async Task<List<string>> GetOutboxAsync() =>
        (await GetDeliveriesAsync()).Select(d => $"{d.DeliveryType} {d.Topic}").Order(StringComparer.Ordinal).ToList();

    public async Task<List<OutboundDelivery>> GetDeliveriesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().ToListAsync();
    }

    /// <summary>Makes the last try of every mark older, as if the site was off for a while.</summary>
    public async Task LetTimePassAsync(int minutes = 20)
    {
        await using var db = _fixture.CreateDbContext();
        foreach (var invoice in await db.Invoices.ToListAsync())
        {
            foreach (var key in UnfinishedWork.Keys)
            {
                if (UnfinishedWork.Get(invoice.ExtendedData, key) is { } work)
                {
                    var data = new Dictionary<string, object>(invoice.ExtendedData);
                    (work with { LastTryAtUtc = work.LastTryAtUtc.AddMinutes(-minutes) }).Set(data, key);
                    invoice.ExtendedData = data;
                }
            }
        }

        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>Runs both at the same moment, each with its own database scopes.</summary>
    public static async Task RunAtOnceAsync(Func<Task> first, Func<Task> second)
    {
        Task both;
        using (ExecutionContext.SuppressFlow())
        {
            both = Task.WhenAll(Task.Run(first), Task.Run(second));
        }

        await both;
    }

    /// <summary>One run of the job, on this server or as if it was on another one.</summary>
    public async Task RunJobAsync(
        IInventoryService? inventory = null,
        IFulfilmentSubmissionService? fulfilment = null,
        IDigitalProductService? downloads = null,
        IGiftCardService? giftCards = null,
        int expectedErrors = 0)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(ScopeProvider)
            .AddSingleton<IMerchelloNotificationPublisher>(this)
            .AddSingleton<IInvoiceService>(Invoices)
            .AddSingleton(inventory ?? _fixture.GetService<IInventoryService>())
            .AddSingleton(fulfilment ?? Mock.Of<IFulfilmentSubmissionService>())
            .AddSingleton(_fixture.GetService<IFulfilmentService>())
            .AddSingleton(_fixture.GetService<IPaymentService>())
            .AddSingleton(downloads ?? Mock.Of<IDigitalProductService>())
            .AddSingleton(giftCards ?? _fixture.GetService<IGiftCardService>())
            .AddSingleton(_fixture.GetService<IPurchasedGiftCardService>())
            .AddSingleton(_fixture.GetService<ICurrencyService>())
            .AddSingleton(_fixture.GetService<IAuditTrailService>())
            .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
            .AddSingleton(_fixture.GetService<IStoreContext>())
            .AddSingleton(_fixture.GetService<IUcpOrderMapper>())
            .AddSingleton(_fixture.GetService<IUcpWebhookDeliveryService>())
            .AddSingleton(_fixture.GetService<IOptions<ProtocolSettings>>())
            .AddSingleton(_fixture.GetService<IOptions<MerchelloSettings>>())
            .AddSingleton(_fixture.GetService<IMerchelloStoreSettingsService>())
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .BuildServiceProvider();
        var log = new JobLogger();
        await new UnfinishedOrderJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<IRuntimeState>(),
            log).FinishInterruptedWorkAsync(CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        Warnings.AddRange(log.Warnings);
        log.Errors.Count.ShouldBe(expectedErrors);
    }

    private sealed class JobLogger : ILogger<UnfinishedOrderJob>
    {
        public List<string> Errors { get; } = [];

        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                (logLevel >= LogLevel.Error ? Errors : Warnings).Add($"{formatter(state, exception)} {exception}");
            }
        }
    }

    private MerchelloNotificationPublisher CreatePublisher(bool hasWebhooks)
    {
        var services = new ServiceCollection();
        AddHandlers<InvoiceSavedNotification>();
        AddHandlers<OrderCreatedNotification>();
        AddHandlers<OrderSavedNotification>();
        AddHandlers<SubscriptionRenewedNotification>();
        AddHandlers<DigitalProductDeliveredNotification>();
        AddHandlers<PaymentCreatedNotification>();
        AddHandlers<PaymentCapturedNotification>();
        AddHandlers<InvoicePaidByEditNotification>();
        return new MerchelloNotificationPublisher(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MerchelloNotificationPublisher>.Instance);

        void AddHandlers<TNotification>() where TNotification : INotification
        {
            if (typeof(EmailNotificationHandler).IsAssignableTo(typeof(INotificationAsyncHandler<TNotification>)))
            {
                services.AddScoped(_ => (INotificationAsyncHandler<TNotification>)
                    (object)ActivatorUtilities.CreateInstance<EmailNotificationHandler>(_fixture.ServiceProvider));
            }

            if (hasWebhooks)
            {
                services.AddScoped(_ => (INotificationAsyncHandler<TNotification>)
                    (object)ActivatorUtilities.CreateInstance<WebhookNotificationHandler>(_fixture.ServiceProvider));
            }
        }
    }
}
