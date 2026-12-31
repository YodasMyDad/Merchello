using Merchello.Core.Accounting.Services;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Data.Handlers;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Discounts.Services;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.Email.Services;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Mcp.Services;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Webhooks.Services;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloBackgroundJobs(this IUmbracoBuilder builder)
    {
        builder.Services.AddHostedService<StartupRecoveryJob>();
        builder.Services.AddHostedService<ExchangeRateRefreshJob>();
        builder.Services.AddHostedService<Core.Tax.Services.TaxTransactionRetryJob>();
        builder.Services.AddHostedService<DiscountStatusJob>();
        builder.Services.AddHostedService<UpsellStatusJob>();
        builder.Services.AddHostedService<OutboundDeliveryJob>();
        builder.Services.AddHostedService<UcpSigningKeyRotationJob>();
        builder.Services.AddHostedService<InvoiceReminderJob>();
        builder.Services.AddHostedService<UnpaidInvoiceExpirationJob>();
        builder.Services.AddHostedService<UnfinishedOrderJob>();
        builder.Services.AddHostedService<AbandonedCheckoutDetectionJob>();
        builder.Services.AddHostedService<BasketCleanupJob>();
        builder.Services.AddHostedService<FulfilmentRetryJob>();
        builder.Services.AddHostedService<FulfilmentPollingJob>();
        builder.Services.AddHostedService<FulfilmentCleanupJob>();
        builder.Services.AddHostedService<EmailAttachmentCleanupJob>();
        builder.Services.AddHostedService<CustomUploadCleanupJob>();
        builder.Services.AddHostedService<ProductFeedRefreshJob>();
        builder.Services.AddHostedService<ProductSyncWorkerJob>();
        builder.Services.AddHostedService<ProductSyncCleanupJob>();
        builder.Services.AddHostedService<DataSyncWorkerJob>();
        builder.Services.AddHostedService<DataSyncCleanupJob>();
        builder.Services.AddHostedService<McpMaintenanceJob>();
        builder.Services.AddHostedService<GiftCardExpirationJob>();
        builder.Services.AddHostedService<DraftOrderExpiryJob>();
        builder.Services.AddHostedService<Core.Products.Services.ProductPublishingScheduleJob>();
        builder.Services.AddHostedService<Core.Products.Services.SmartCollectionReconciliationJob>();
        builder.Services.AddHostedService<Core.BackInStock.Services.BackInStockNotificationJob>();
        builder.Services.AddHostedService<ReviewInvitationJob>();
        builder.Services.AddHostedService<ReviewPhotoCleanupJob>();
        builder.Services.AddHostedService<AuditTrailCleanupJob>();
        builder.Services.AddHostedService<Presence.Services.PresenceCleanupHostedService>();

        return builder;
    }
}
