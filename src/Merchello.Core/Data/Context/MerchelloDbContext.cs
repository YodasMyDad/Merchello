using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Reflection;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.Webhooks.Models;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Localization.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Seo.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Extensions;

namespace Merchello.Core.Data;

/// <summary>
/// Merchello database context - uses Umbraco's database provider automatically
/// </summary>
public class MerchelloDbContext : DbContext
{
    public MerchelloDbContext(DbContextOptions<MerchelloDbContext> options)
        : base(ConfigureOptions(options))
    {
    }

    // Product DbSets
    public DbSet<ProductRoot> RootProducts => Set<ProductRoot>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductCollection> ProductCollections => Set<ProductCollection>();
    public DbSet<ProductRootCollection> ProductRootCollections => Set<ProductRootCollection>();
    public DbSet<ProductFilter> ProductFilters => Set<ProductFilter>();
    public DbSet<ProductFilterGroup> ProductFilterGroups => Set<ProductFilterGroup>();
    public DbSet<ProductType> ProductTypes => Set<ProductType>();
    public DbSet<ProductTag> ProductTags => Set<ProductTag>();
    public DbSet<ProductRootTag> ProductRootTags => Set<ProductRootTag>();
    public DbSet<ProductWarehouse> ProductWarehouses => Set<ProductWarehouse>();
    public DbSet<InventoryMovement> InventoryMovements => Set<InventoryMovement>();
    public DbSet<ProductRootWarehouse> ProductRootWarehouses => Set<ProductRootWarehouse>();
    public DbSet<ProductFeed> ProductFeeds => Set<ProductFeed>();
    public DbSet<ProductSyncRun> ProductSyncRuns => Set<ProductSyncRun>();
    public DbSet<ProductSyncIssue> ProductSyncIssues => Set<ProductSyncIssue>();

    // Unified DataSync / Store Migration DbSets
    public DbSet<DataSyncSession> DataSyncSessions => Set<DataSyncSession>();
    public DbSet<DataSyncRun> DataSyncRuns => Set<DataSyncRun>();
    public DbSet<DataSyncIssue> DataSyncIssues => Set<DataSyncIssue>();
    public DbSet<DataSyncRunRecord> DataSyncRunRecords => Set<DataSyncRunRecord>();
    public DbSet<DataSyncMappingPreset> DataSyncMappingPresets => Set<DataSyncMappingPreset>();

    // Customer DbSets
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<CustomerSegment> CustomerSegments => Set<CustomerSegment>();
    public DbSet<CustomerSegmentMember> CustomerSegmentMembers => Set<CustomerSegmentMember>();

    // Checkout DbSets
    public DbSet<Basket> Baskets => Set<Basket>();
    public DbSet<AbandonedCheckout> AbandonedCheckouts => Set<AbandonedCheckout>();

    // Supplier DbSets
    public DbSet<Supplier> Suppliers => Set<Supplier>();

    // Warehouse DbSets
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();

    // Accounting DbSets
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<LineItem> LineItems => Set<LineItem>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<CustomOrderStatus> CustomOrderStatuses => Set<CustomOrderStatus>();
    public DbSet<DocumentTemplate> DocumentTemplates => Set<DocumentTemplate>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<TaxGroup> TaxGroups => Set<TaxGroup>();
    public DbSet<TaxGroupRate> TaxGroupRates => Set<TaxGroupRate>();
    public DbSet<ShippingTaxOverride> ShippingTaxOverrides => Set<ShippingTaxOverride>();

    // Shipping DbSets
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<ShippingOption> ShippingOptions => Set<ShippingOption>();
    public DbSet<ProviderConfiguration> ProviderConfigurations => Set<ProviderConfiguration>();

    // Fulfilment DbSets
    public DbSet<FulfilmentSyncLog> FulfilmentSyncLogs => Set<FulfilmentSyncLog>();
    public DbSet<FulfilmentWebhookLog> FulfilmentWebhookLogs => Set<FulfilmentWebhookLog>();

    // Payment Provider DbSets
    public DbSet<SavedPaymentMethod> SavedPaymentMethods => Set<SavedPaymentMethod>();

    // Exchange Rate & Tax Provider DbSets are consolidated into ProviderConfigurations

    // Discount DbSets
    public DbSet<Discount> Discounts => Set<Discount>();
    public DbSet<DiscountUsage> DiscountUsages => Set<DiscountUsage>();
    public DbSet<DiscountCouponCode> DiscountCouponCodes => Set<DiscountCouponCode>();

    // Draft Orders DbSets
    public DbSet<DraftOrder> DraftOrders => Set<DraftOrder>();
    public DbSet<DraftOrderLineItem> DraftOrderLineItems => Set<DraftOrderLineItem>();

    // Upsell DbSets
    public DbSet<UpsellRule> UpsellRules => Set<UpsellRule>();
    public DbSet<UpsellEvent> UpsellEvents => Set<UpsellEvent>();

    // Webhook DbSets
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<OutboundDelivery> OutboundDeliveries => Set<OutboundDelivery>();

    // Email DbSets
    public DbSet<EmailConfiguration> EmailConfigurations => Set<EmailConfiguration>();

    // Digital Products DbSets
    public DbSet<DownloadLink> DownloadLinks => Set<DownloadLink>();

    // Protocol Signing Keys & Durable Protocol State DbSets
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<ProtocolSession> ProtocolSessions => Set<ProtocolSession>();
    public DbSet<ProtocolIdempotencyRecord> ProtocolIdempotencyRecords => Set<ProtocolIdempotencyRecord>();

    // Audit Trail DbSets
    public DbSet<AuditTrailEntry> AuditTrailEntries => Set<AuditTrailEntry>();

    // Customer Address DbSets
    public DbSet<CustomerAddress> CustomerAddresses => Set<CustomerAddress>();

    // Gift Card DbSets
    public DbSet<GiftCard> GiftCards => Set<GiftCard>();
    public DbSet<GiftCardTransaction> GiftCardTransactions => Set<GiftCardTransaction>();

    // Search DbSets
    public DbSet<SearchProviderSetting> SearchProviderSettings => Set<SearchProviderSetting>();

    // Store Settings & Multi-Store DbSets
    public DbSet<MerchelloStore> MerchelloStores => Set<MerchelloStore>();
    public DbSet<MerchelloStoreDomain> MerchelloStoreDomains => Set<MerchelloStoreDomain>();
    public DbSet<MerchelloStoreProduct> MerchelloStoreProducts => Set<MerchelloStoreProduct>();
    public DbSet<MerchelloStoreWarehouse> MerchelloStoreWarehouses => Set<MerchelloStoreWarehouse>();

    // Markets & Multi-Currency Price Lists DbSets (P4.2)
    public DbSet<Market> Markets => Set<Market>();
    public DbSet<MarketCountry> MarketCountries => Set<MarketCountry>();
    public DbSet<PriceList> PriceLists => Set<PriceList>();
    public DbSet<PriceListEntry> PriceListEntries => Set<PriceListEntry>();
    public DbSet<PriceListAssignment> PriceListAssignments => Set<PriceListAssignment>();

    // Localization Translation DbSets (P4.3)
    public DbSet<ProductRootTranslation> ProductRootTranslations => Set<ProductRootTranslation>();
    public DbSet<ProductOptionTranslation> ProductOptionTranslations => Set<ProductOptionTranslation>();
    public DbSet<ProductOptionValueTranslation> ProductOptionValueTranslations => Set<ProductOptionValueTranslation>();
    public DbSet<ProductCollectionTranslation> ProductCollectionTranslations => Set<ProductCollectionTranslation>();
    public DbSet<ProductFilterTranslation> ProductFilterTranslations => Set<ProductFilterTranslation>();
    public DbSet<ShippingOptionTranslation> ShippingOptionTranslations => Set<ShippingOptionTranslation>();
    public DbSet<EmailConfigurationTranslation> EmailConfigurationTranslations => Set<EmailConfigurationTranslation>();

    // Returns DbSets
    public DbSet<Return> Returns => Set<Return>();
    public DbSet<ReturnLineItem> ReturnLineItems => Set<ReturnLineItem>();
    public DbSet<ReturnReason> ReturnReasons => Set<ReturnReason>();

    // Subscription & Selling Plan DbSets
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<SubscriptionInvoice> SubscriptionInvoices => Set<SubscriptionInvoice>();
    public DbSet<SellingPlanGroup> SellingPlanGroups => Set<SellingPlanGroup>();
    public DbSet<SellingPlan> SellingPlans => Set<SellingPlan>();
    public DbSet<ProductRootSellingPlanGroup> ProductRootSellingPlanGroups => Set<ProductRootSellingPlanGroup>();
    public DbSet<ProductBundleComponent> ProductBundleComponents => Set<ProductBundleComponent>();

    // MCP Server & Guarded Action Proposal DbSets
    public DbSet<McpOAuthClient> McpOAuthClients => Set<McpOAuthClient>();
    public DbSet<McpOAuthAuthorizeRequest> McpOAuthAuthorizeRequests => Set<McpOAuthAuthorizeRequest>();
    public DbSet<McpOAuthAuthorizationCode> McpOAuthAuthorizationCodes => Set<McpOAuthAuthorizationCode>();
    public DbSet<McpOAuthGrant> McpOAuthGrants => Set<McpOAuthGrant>();
    public DbSet<McpApiKey> McpApiKeys => Set<McpApiKey>();
    public DbSet<McpActionProposal> McpActionProposals => Set<McpActionProposal>();

    // Reviews DbSets
    public DbSet<ProductReview> ProductReviews => Set<ProductReview>();
    public DbSet<ReviewInvitation> ReviewInvitations => Set<ReviewInvitation>();
    public DbSet<ReviewVote> ReviewVotes => Set<ReviewVote>();

    // SEO: Product URL Change History & Redirects DbSets
    public DbSet<UrlRedirect> UrlRedirects => Set<UrlRedirect>();
    public DbSet<ProductUrlHistory> ProductUrlHistories => Set<ProductUrlHistory>();

    // Back-in-Stock Waitlist DbSet
    public DbSet<BackInStockSubscription> BackInStockSubscriptions => Set<BackInStockSubscription>();

    // M2M Admin API Keys DbSet
    public DbSet<CommerceApiKey> CommerceApiKeys => Set<CommerceApiKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
        ReadDatesAsUtc(modelBuilder);
    }

    /// <summary>
    /// All dates are UTC, but the database does not keep that mark. Without it, JSON has no "Z", and code that converts a date
    /// to UTC moves it by the offset of the server. A mapping can still set a converter of its own.
    /// </summary>
    private static void ReadDatesAsUtc(ModelBuilder modelBuilder)
    {
        var converter = new ValueConverter<DateTime, DateTime>(
            value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value,
            value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        foreach (var date in modelBuilder.Model.GetEntityTypes()
                     .SelectMany(type => type.GetProperties())
                     .Where(property => property.GetValueConverter() == null &&
                                        (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTime)))
        {
            date.SetValueConverter(converter);
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        MarkOrdersSeenBeforeSent();
        UpdateConcurrencyTokens();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        MarkOrdersSeenBeforeSent();
        await UcpOrderEventFollowUp.MarkTrackedChangesAsync(this, cancellationToken);
        await GiftCardFollowUp.MarkTrackedChangesAsync(this, cancellationToken);
        UpdateConcurrencyTokens();
        await KeepEntriesOfOthersAsync(cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Extended data and invoice notes are each saved as one value. On SQL Server another server can save its own entries
    /// after this one read the row, and writing the old value back would lose them: a payment that was sent to the gateway,
    /// what a fulfilment provider was sent, or a staff note. So the row is locked, read again, and only the changes made
    /// here are saved. On SQLite a write scope keeps every other writer out.
    /// </summary>
    private async Task KeepEntriesOfOthersAsync(CancellationToken cancellationToken)
    {
        if (!OrderRowLock.IsSqlServer(this))
        {
            return;
        }

        // Everybody locks invoices before orders, and each of them in this order
        foreach (var entry in ChangeTracker.Entries<Invoice>().Where(entry => entry.State == EntityState.Modified).OrderBy(entry => entry.Entity.Id).ToList())
        {
            var extendedData = entry.Property(i => i.ExtendedData);
            var notes = entry.Property(i => i.Notes);
            if (!IsChanged(extendedData) && !IsChanged(notes))
            {
                continue;
            }

            await OrderRowLock.AcquireInvoiceAsync(this, entry.Entity.Id, cancellationToken);
            var saved = await Invoices
                .AsNoTracking()
                .Where(i => i.Id == entry.Entity.Id)
                .Select(i => new { i.ExtendedData, i.Notes })
                .FirstOrDefaultAsync(cancellationToken);
            if (saved != null)
            {
                KeepSaved(extendedData, saved.ExtendedData, ExtendedDataMerger.Merge);
                KeepSaved(notes, saved.Notes, InvoiceNoteMerger.Merge);
            }
        }

        foreach (var entry in ChangeTracker.Entries<Order>().Where(entry => entry.State == EntityState.Modified).OrderBy(entry => entry.Entity.Id).ToList())
        {
            var extendedData = entry.Property(o => o.ExtendedData);
            if (!IsChanged(extendedData))
            {
                continue;
            }

            await OrderRowLock.AcquireOrderAsync(this, entry.Entity.Id, cancellationToken);
            var saved = await Orders
                .AsNoTracking()
                .Where(o => o.Id == entry.Entity.Id)
                .Select(o => o.ExtendedData)
                .FirstOrDefaultAsync(cancellationToken);
            KeepSaved(extendedData, saved, ExtendedDataMerger.Merge);
        }

        static bool IsChanged<TEntity, TValue>(PropertyEntry<TEntity, TValue> property)
            where TEntity : class
            where TValue : class =>
            property.OriginalValue is { } before &&
            property.CurrentValue is { } after &&
            !property.Metadata.GetValueComparer().Equals(before, after);

        static void KeepSaved<TEntity, TValue>(PropertyEntry<TEntity, TValue> property, TValue? saved, Func<TValue, TValue, TValue, TValue> merge)
            where TEntity : class
            where TValue : class
        {
            if (saved == null || !IsChanged(property))
            {
                return;
            }

            property.CurrentValue = merge(saved, property.OriginalValue, property.CurrentValue);

            // When this save is repeated, the entries of others must not look like changes made here
            property.OriginalValue = saved;
        }
    }

    /// <summary>
    /// Every route that sends or closes an order (staff, the API, bulk actions, imports, automations, shipments) saves it
    /// here. Only orders that go to a fulfilment provider need the mark.
    /// </summary>
    private void MarkOrdersSeenBeforeSent()
    {
        foreach (var entry in ChangeTracker.Entries<Order>().Where(entry => entry.State == EntityState.Modified).ToList())
        {
            if (entry.Entity.Status is OrderStatus.Cancelled or OrderStatus.Shipped or OrderStatus.Completed)
            {
                UnsentOrder.Close(entry.Entity);
                if (entry.Entity.ExtendedData.ContainsKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey))
                {
                    var cleaned = new Dictionary<string, object>(entry.Entity.ExtendedData);
                    cleaned.Remove(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
                    entry.Entity.ExtendedData = cleaned;
                }
            }

            if (entry.Entity.Status is OrderStatus.Shipped or OrderStatus.Completed &&
                (entry.Entity.FulfilmentProviderConfigurationId.HasValue ||
                 !string.IsNullOrEmpty(entry.Entity.FulfilmentProviderReference)))
            {
                OrderSeenBeforeSent.Mark(
                    entry.Entity,
                    entry.Property(x => x.Status).OriginalValue,
                    entry.Property(x => x.ShippedDate).OriginalValue);
            }
        }
    }

    private void UpdateConcurrencyTokens()
    {
        foreach (var entry in ChangeTracker.Entries<ProductWarehouse>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.RowVersion = Guid.NewGuid().ToByteArray();
            }
            else if (entry.State == EntityState.Added && entry.Entity.RowVersion is not { Length: > 0 })
            {
                entry.Entity.RowVersion = Guid.NewGuid().ToByteArray();
            }
        }

        foreach (var entry in ChangeTracker.Entries<Basket>())
        {
            if (entry.State == EntityState.Modified)
            {
                var stampProp = entry.Property(x => x.ConcurrencyStamp);
                if (string.Equals(stampProp.CurrentValue, stampProp.OriginalValue, StringComparison.Ordinal))
                {
                    stampProp.CurrentValue = Guid.NewGuid().ToString();
                }
            }
            else if (entry.State == EntityState.Added && string.IsNullOrWhiteSpace(entry.Entity.ConcurrencyStamp))
            {
                entry.Entity.ConcurrencyStamp = Guid.NewGuid().ToString();
            }
        }

        foreach (var entry in ChangeTracker.Entries<ProtocolSession>())
        {
            if (entry.State == EntityState.Modified)
            {
                var stampProp = entry.Property(x => x.ConcurrencyStamp);
                if (string.Equals(stampProp.CurrentValue, stampProp.OriginalValue, StringComparison.Ordinal))
                {
                    stampProp.CurrentValue = Guid.NewGuid().ToString("N");
                }
            }
            else if (entry.State == EntityState.Added && string.IsNullOrWhiteSpace(entry.Entity.ConcurrencyStamp))
            {
                entry.Entity.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            }
        }

        foreach (var entry in ChangeTracker.Entries<Shipment>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.RowVersion = Guid.NewGuid().ToByteArray();
            }
            else if (entry.State == EntityState.Added && entry.Entity.RowVersion is not { Length: > 0 })
            {
                entry.Entity.RowVersion = Guid.NewGuid().ToByteArray();
            }
        }

        foreach (var entry in ChangeTracker.Entries<GiftCard>())
        {
            if (entry.State == EntityState.Modified)
            {
                var stampProp = entry.Property(x => x.ConcurrencyStamp);
                if (string.Equals(stampProp.CurrentValue, stampProp.OriginalValue, StringComparison.Ordinal))
                {
                    stampProp.CurrentValue = Guid.NewGuid().ToString("N");
                }
            }
            else if (entry.State == EntityState.Added && string.IsNullOrWhiteSpace(entry.Entity.ConcurrencyStamp))
            {
                entry.Entity.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            }
        }

        foreach (var entry in ChangeTracker.Entries<Return>())
        {
            if (entry.State == EntityState.Modified)
            {
                var stampProp = entry.Property(x => x.ConcurrencyStamp);
                if (string.Equals(stampProp.CurrentValue, stampProp.OriginalValue, StringComparison.Ordinal))
                {
                    stampProp.CurrentValue = Guid.NewGuid().ToString("N");
                }
            }
            else if (entry.State == EntityState.Added && string.IsNullOrWhiteSpace(entry.Entity.ConcurrencyStamp))
            {
                entry.Entity.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            }
        }
    }

    internal static DbContextOptions<MerchelloDbContext> ConfigureOptions(
        DbContextOptions<MerchelloDbContext> options,
        IServiceProvider? fallbackServiceProvider = null)
    {
        // If a provider is already configured (normal runtime and design-time factories), keep existing options.
        if (options.Extensions.Any(extension => extension.Info.IsDatabaseProvider))
        {
            return options;
        }

        var coreOptionsExtension = options.Extensions.OfType<CoreOptionsExtension>().FirstOrDefault();
        var serviceProvider = coreOptionsExtension?.ApplicationServiceProvider
            ?? fallbackServiceProvider
            ?? StaticServiceProvider.Instance;
        if (serviceProvider is null)
        {
            return options;
        }

        var connectionStrings = serviceProvider.GetService<IOptionsMonitor<ConnectionStrings>>()?.CurrentValue;
        if (connectionStrings is null ||
            string.IsNullOrWhiteSpace(connectionStrings.ProviderName) ||
            string.IsNullOrWhiteSpace(connectionStrings.ConnectionString))
        {
            return options;
        }

        var connectionString = ResolveDataDirectory(connectionStrings.ConnectionString);
        var providerName = connectionStrings.ProviderName;

        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>(options);
        var providerSetup = serviceProvider
            .GetServices<IMerchelloMigrationProviderSetup>()
            .FirstOrDefault(x => ProviderNameMatches(x.ProviderName, providerName));

        if (providerSetup is not null)
        {
            providerSetup.Setup(optionsBuilder, connectionString);
        }
        else
        {
            optionsBuilder.UseDatabaseProvider(providerName, connectionString);
        }

        return optionsBuilder.Options;
    }

    public static string ResolveDataDirectory(string connectionString)
    {
        var dataDirectory = AppDomain.CurrentDomain.GetData(Umbraco.Cms.Core.Constants.System.DataDirectoryName)?.ToString();
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return connectionString;
        }

        return connectionString.Replace(
            Umbraco.Cms.Core.Constants.System.DataDirectoryPlaceholder,
            dataDirectory,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProviderNameMatches(string configuredProviderName, string activeProviderName)
    {
        if (configuredProviderName.Equals(activeProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return configuredProviderName == "Microsoft.Data.Sqlite" &&
               activeProviderName is "Microsoft.Data.SQLite" or "Microsoft.Data.Sqlite";
    }
}
