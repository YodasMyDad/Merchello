using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Handlers;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Auditing;

[Collection("Integration Tests")]
public class AuditTrailTests : IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private readonly IAuditTrailService _auditTrailService;
    private readonly IAuditChangeDetector _changeDetector;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;

    public AuditTrailTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _auditTrailService = fixture.GetService<IAuditTrailService>();
        _changeDetector = fixture.GetService<IAuditChangeDetector>();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = fixture.GetService<IStoreContext>();
    }

    public Task InitializeAsync()
    {
        _fixture.ResetDatabase();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Startup_ShouldRegisterAllAuditTrailHandlerNotificationInterfaces()
    {
        var handledNotificationTypeNames = typeof(AuditTrailHandler)
            .GetInterfaces()
            .Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
            .Select(x => x.GetGenericArguments()[0].Name)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        handledNotificationTypeNames.Count.ShouldBeGreaterThanOrEqualTo(50);

        var startupText = StartupSourceReader.ReadAllRegistrationSources();
        var registrationPattern = new Regex(
            @"AddNotificationAsyncHandler<\s*(?<notification>[^,>]+)\s*,\s*AuditTrailHandler\s*>",
            RegexOptions.Compiled);

        var registeredNotificationTypeNames = registrationPattern
            .Matches(startupText)
            .Select(match =>
            {
                var segments = match.Groups["notification"].Value.Trim().Split('.');
                return segments[^1];
            })
            .ToHashSet(StringComparer.Ordinal);

        var missing = handledNotificationTypeNames
            .Except(registeredNotificationTypeNames, StringComparer.Ordinal)
            .OrderBy(x => x)
            .ToList();

        missing.ShouldBeEmpty(
            $"Missing Startup registrations for AuditTrailHandler: {string.Join(", ", missing)}");
    }

    [Fact]
    public void ChangeDetector_DetectsModifiedFields_SkipsNotAudited_AndRedactsSensitiveFields()
    {
        var original = new SampleAuditedModel
        {
            Title = "Original Title",
            Price = 19.95m,
            ApiKey = "secret-old-key",
            InternalCacheStamp = "v1"
        };
        var updated = new SampleAuditedModel
        {
            Title = "Updated Title",
            Price = 24.95m,
            ApiKey = "secret-new-key",
            InternalCacheStamp = "v2"
        };

        var changes = _changeDetector.DetectChanges(original, updated);

        changes.Count.ShouldBe(3);
        changes.ShouldContain(c => c.FieldName == "Title" && c.OldValue == "Original Title" && c.NewValue == "Updated Title");
        changes.ShouldContain(c => c.FieldName == "Price" && c.OldValue == "19.95" && c.NewValue == "24.95");
        changes.ShouldContain(c =>
            c.FieldName == "ApiKey" &&
            c.OldValue == AuditTrailEntryFactory.RedactedValue &&
            c.NewValue == AuditTrailEntryFactory.RedactedValue);
        changes.ShouldNotContain(c => c.FieldName == "InternalCacheStamp");
    }

    [Fact]
    public void Factory_PreservesParameterlessCtor_RedactsSecrets_AndAppliesPrivacyToggles()
    {
        // Backward compatibility: parameterless constructor must continue working
        var defaultFactory = new AuditTrailEntryFactory();
        var defaultEntry = defaultFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Setting",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Updated,
            FieldName = "ClientSecret",
            OldValue = "old-secret",
            NewValue = "new-secret",
            IpAddress = "10.0.0.1",
            UserAgent = "Mozilla/5.0",
            ExtendedData = new Dictionary<string, object> { ["accessToken"] = "tok_live_123", ["region"] = "EU" }
        });

        defaultEntry.OldValue.ShouldBe(AuditTrailEntryFactory.RedactedValue);
        defaultEntry.NewValue.ShouldBe(AuditTrailEntryFactory.RedactedValue);
        defaultEntry.IpAddress.ShouldBe("10.0.0.1");
        defaultEntry.UserAgent.ShouldBe("Mozilla/5.0");
        defaultEntry.ExtendedData["accessToken"].ShouldBe(AuditTrailEntryFactory.RedactedValue);
        defaultEntry.ExtendedData["region"].ShouldBe("EU");

        // Privacy options disable IP and User-Agent storage
        var privacyFactory = new AuditTrailEntryFactory(Options.Create(new AuditTrailOptions
        {
            IncludeIpAddress = false,
            IncludeUserAgent = false
        }));
        var privateEntry = privacyFactory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Order",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Created,
            IpAddress = "198.51.100.2",
            UserAgent = "TestAgent/1.0"
        });
        privateEntry.IpAddress.ShouldBeNull();
        privateEntry.UserAgent.ShouldBeNull();
    }

    [Fact]
    public async Task AuditTrailService_ScopesMultiStore_PreservesLegacyNullStoreRows_AndExportsCsvJsonPdf()
    {
        var defaultStore = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        })).ResultObject!;
        var secondStore = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "US Store",
            StoreKey = "us",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US"
        })).ResultObject!;

        var sharedEntityId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();

        // 1) Legacy row with StoreId == null (upgrade compatibility: pre-Phase-21 rows)
        await _auditTrailService.LogAsync(new LogAuditEntryParameters
        {
            StoreId = null,
            EntityType = "Order",
            EntityId = sharedEntityId,
            EntityReference = "=HYPERLINK(\"https://evil.example\")",
            Action = AuditAction.Created,
            ActionDescription = "Legacy pre-upgrade order created",
            CorrelationId = correlationId,
            Source = "Backoffice"
        });

        // 2) Store-scoped row in defaultStore
        await _auditTrailService.LogAsync(new LogAuditEntryParameters
        {
            StoreId = defaultStore.Id,
            EntityType = "Order",
            EntityId = sharedEntityId,
            EntityReference = "INV-DEFAULT-1",
            Action = AuditAction.StatusChanged,
            ActionDescription = "Default store order shipped",
            FieldName = "Status",
            OldValue = "Processing",
            NewValue = "Shipped",
            CorrelationId = correlationId,
            Source = "ApiKey"
        });

        // 3) Store-scoped row in US store
        await _auditTrailService.LogAsync(new LogAuditEntryParameters
        {
            StoreId = secondStore.Id,
            EntityType = "Order",
            EntityId = Guid.NewGuid(),
            EntityReference = "INV-US-1",
            Action = AuditAction.Created,
            ActionDescription = "US store order created",
            Source = "Checkout"
        });

        // Scoped to defaultStore (isDefaultStore: true) -> sees defaultStore + legacy null StoreId, NOT US store
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var page = await _auditTrailService.QueryAsync(new AuditTrailQueryParameters { EntityType = "Order" });
            page.TotalItems.ShouldBe(2);
            page.Items.ShouldNotContain(e => e.EntityReference == "INV-US-1");
            page.Items.ShouldContain(e => e.EntityReference == "INV-DEFAULT-1");
            page.Items.ShouldContain(e => e.StoreId == null);

            var filterOptions = await _auditTrailService.GetFilterOptionsAsync();
            filterOptions.EntityTypes.ShouldContain("Order");
            filterOptions.Sources.ShouldContain("ApiKey");

            // Correlation lookup returns both correlated entries
            var correlated = await _auditTrailService.GetByCorrelationIdAsync(correlationId);
            correlated.Count.ShouldBe(2);

            // CSV export includes UTF-8 BOM and neutralizes formula injection (=HYPERLINK)
            await using var csvStream = await _auditTrailService.ExportAsync(new AuditTrailExportParameters
            {
                Format = ExportFormat.Csv,
                EntityType = "Order"
            });
            var csvBytes = ((MemoryStream)csvStream).ToArray();
            csvBytes[0].ShouldBe((byte)0xEF);
            csvBytes[1].ShouldBe((byte)0xBB);
            csvBytes[2].ShouldBe((byte)0xBF);
            var csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
            csvText.ShouldContain("'=HYPERLINK");
            csvText.ShouldNotContain(",=HYPERLINK");

            // JSON export is valid structured compliance envelope with entries array
            await using var jsonStream = await _auditTrailService.ExportAsync(new AuditTrailExportParameters
            {
                Format = ExportFormat.Json,
                EntityType = "Order"
            });
            var jsonText = Encoding.UTF8.GetString(((MemoryStream)jsonStream).ToArray());
            using var doc = JsonDocument.Parse(jsonText);
            doc.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
            doc.RootElement.GetProperty("totalEntries").GetInt32().ShouldBe(2);
            doc.RootElement.GetProperty("entries").GetArrayLength().ShouldBe(2);

            // PDF export produces valid PDFsharp document
            await using var pdfStream = await _auditTrailService.ExportAsync(new AuditTrailExportParameters
            {
                Format = ExportFormat.Pdf,
                EntityType = "Order"
            });
            var pdfBytes = ((MemoryStream)pdfStream).ToArray();
            pdfBytes.Length.ShouldBeGreaterThan(100);
            Encoding.ASCII.GetString(pdfBytes, 0, 5).ShouldBe("%PDF-");
        }

        // Scoped to non-default US store -> sees ONLY US store row (neither defaultStore nor legacy null StoreId)
        using (_storeContext.BeginScope(secondStore.Id, secondStore.StoreKey, isDefaultStore: false))
        {
            var usPage = await _auditTrailService.QueryAsync(new AuditTrailQueryParameters { EntityType = "Order" });
            usPage.TotalItems.ShouldBe(1);
            usPage.Items.Single().EntityReference.ShouldBe("INV-US-1");
        }
    }

    [Fact]
    public async Task AuditTrailHandler_LogsDomainEvents_SkipsDuringInstallAndSuppression_AndIsolatesFaults()
    {
        var seedStateMock = new Mock<ISeedDataInstallationState>();
        seedStateMock.SetupGet(s => s.IsInstalling).Returns(true);

        var handler = new AuditTrailHandler(
            _auditTrailService,
            NullLogger<AuditTrailHandler>.Instance,
            seedStateMock.Object,
            _storeContext);

        var order = new Order { Id = Guid.NewGuid(), InvoiceId = Guid.NewGuid(), WarehouseId = Guid.NewGuid(), Status = OrderStatus.Pending };

        // Skips while IsInstalling == true
        await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        (await _auditTrailService.QueryAsync(new AuditTrailQueryParameters { EntityId = order.Id })).TotalItems.ShouldBe(0);

        // Skips when AuditSuppressedStateKey is set
        seedStateMock.SetupGet(s => s.IsInstalling).Returns(false);
        var suppressedNotification = new OrderCreatedNotification(order);
        suppressedNotification.State[AuditTrailHandler.AuditSuppressedStateKey] = true;
        await handler.HandleAsync(suppressedNotification, CancellationToken.None);
        (await _auditTrailService.QueryAsync(new AuditTrailQueryParameters { EntityId = order.Id })).TotalItems.ShouldBe(0);

        // Normal domain event is logged cleanly
        await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        (await _auditTrailService.QueryAsync(new AuditTrailQueryParameters { EntityId = order.Id })).TotalItems.ShouldBe(1);

        // Fault isolation: service failure never throws out of handler
        var throwingService = new Mock<IAuditTrailService>();
        throwingService
            .Setup(s => s.LogAsync(It.IsAny<LogAuditEntryParameters>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated DB blip"));

        var faultHandler = new AuditTrailHandler(throwingService.Object, NullLogger<AuditTrailHandler>.Instance);
        await Should.NotThrowAsync(() => faultHandler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None));
    }

    [Fact]
    public async Task AuditTrailCleanupJob_PurgesExpiredEntries_AndRespectsRetentionDisabled()
    {
        var oldEntryId = Guid.NewGuid();
        var recentEntryId = Guid.NewGuid();

        using (var db = _fixture.CreateDbContext())
        {
            db.AuditTrailEntries.AddRange(
                new AuditTrailEntry
                {
                    Id = oldEntryId,
                    EntityType = "Order",
                    EntityId = Guid.NewGuid(),
                    Action = AuditAction.Created,
                    DateCreated = DateTime.UtcNow.AddDays(-400)
                },
                new AuditTrailEntry
                {
                    Id = recentEntryId,
                    EntityType = "Order",
                    EntityId = Guid.NewGuid(),
                    Action = AuditAction.Created,
                    DateCreated = DateTime.UtcNow.AddDays(-5)
                });
            await db.SaveChangesAsync();
        }

        var runtimeState = Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run);
        var serverRole = Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == ServerRole.Single);
        var scopeFactory = _fixture.GetService<IServiceScopeFactory>();

        // RetentionDays == 0 -> no-op
        var disabledOptions = Mock.Of<IOptionsMonitor<AuditTrailOptions>>(m =>
            m.CurrentValue == new AuditTrailOptions { RetentionDays = 0 });
        var disabledJob = new AuditTrailCleanupJob(
            scopeFactory,
            disabledOptions,
            runtimeState,
            serverRole,
            NullLogger<AuditTrailCleanupJob>.Instance);
        (await disabledJob.PurgeExpiredEntriesAsync(CancellationToken.None)).ShouldBe(0);

        // RetentionDays == 365 -> purges 400-day entry, retains 5-day entry
        var activeOptions = Mock.Of<IOptionsMonitor<AuditTrailOptions>>(m =>
            m.CurrentValue == new AuditTrailOptions { RetentionDays = 365 });
        var activeJob = new AuditTrailCleanupJob(
            scopeFactory,
            activeOptions,
            runtimeState,
            serverRole,
            NullLogger<AuditTrailCleanupJob>.Instance);
        var deletedCount = await activeJob.PurgeExpiredEntriesAsync(CancellationToken.None);
        deletedCount.ShouldBe(1);

        using (var db = _fixture.CreateDbContext())
        {
            (await db.AuditTrailEntries.AnyAsync(e => e.Id == oldEntryId)).ShouldBeFalse();
            (await db.AuditTrailEntries.AnyAsync(e => e.Id == recentEntryId)).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task GdprErasure_ScrubsProductReviewWebhookDeliveriesAndAuditTrailEntries()
    {
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var customerId = Guid.NewGuid();
        var reviewId = Guid.NewGuid();
        const string piiEmail = "alice.review.pii@example.com";

        using (var db = _fixture.CreateDbContext())
        {
            var dataBuilder = _fixture.CreateDataBuilder();
            var productRoot = dataBuilder.CreateProductRoot("GDPR Tea Kettle");
            await dataBuilder.SaveChangesAsync();

            db.Customers.Add(new Customer
            {
                Id = customerId,
                Email = piiEmail,
                FirstName = "Alice",
                LastName = "Reviewer"
            });
            db.ProductReviews.Add(new ProductReview
            {
                Id = reviewId,
                ProductRootId = productRoot.Id,
                CustomerId = customerId,
                AuthorName = "Alice Reviewer",
                AuthorEmail = piiEmail,
                Rating = 5,
                Title = "Loved it",
                Body = "Super fast boil",
                Status = ReviewStatus.Approved
            });
            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Webhook,
                ConfigurationId = Guid.NewGuid(),
                Topic = Merchello.Core.Constants.WebhookTopics.ReviewCreated,
                EntityId = reviewId,
                EntityType = "ProductReview",
                Status = OutboundDeliveryStatus.Succeeded,
                RequestBody = $$"""{"reviewId":"{{reviewId}}","authorName":"Alice Reviewer","authorEmail":"{{piiEmail}}"}""",
                DateCreated = DateTime.UtcNow
            });
            db.AuditTrailEntries.Add(new AuditTrailEntry
            {
                Id = Guid.NewGuid(),
                EntityType = "Customer",
                EntityId = customerId,
                EntityReference = piiEmail,
                Action = AuditAction.Created,
                ActionDescription = $"Customer '{piiEmail}' created.",
                DateCreated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var eraseResult = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId,
            Reason = "GDPR Art. 17 request",
            ActorUserName = "Compliance Officer"
        });
        eraseResult.Success.ShouldBeTrue(string.Join("; ", eraseResult.Messages.Select(m => m.Message)));

        using (var verifyDb = _fixture.CreateDbContext())
        {
            var deliveries = await verifyDb.OutboundDeliveries
                .Where(d => d.EntityId == reviewId)
                .ToListAsync();
            deliveries.ShouldNotBeEmpty();
            deliveries.All(d => !(d.RequestBody?.Contains(piiEmail, StringComparison.OrdinalIgnoreCase) ?? false)).ShouldBeTrue();

            var customerAudits = await verifyDb.AuditTrailEntries
                .Where(a => a.EntityId == customerId)
                .ToListAsync();
            customerAudits.All(a =>
                !(a.EntityReference?.Contains(piiEmail, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !(a.ActionDescription?.Contains(piiEmail, StringComparison.OrdinalIgnoreCase) ?? false))
                .ShouldBeTrue();
        }
    }

    private sealed class SampleAuditedModel
    {
        public string Title { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public string ApiKey { get; set; } = string.Empty;

        [NotAudited]
        public string InternalCacheStamp { get; set; } = string.Empty;
    }
}
