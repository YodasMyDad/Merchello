using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Creates out-of-the-box starter email configurations mapped to Merchello's built-in RCL MJML templates.
/// </summary>
public class EmailStarterPresetsService(
    IEmailConfigurationService configurationService,
    IEmailTopicRegistry topicRegistry,
    ILogger<EmailStarterPresetsService> logger) : IEmailStarterPresetsService
{
    private static readonly IReadOnlyList<EmailStarterPresetDefinition> Presets =
    [
        new(
            Name: "Order Confirmation",
            Topic: Constants.EmailTopics.InvoiceCreated,
            TemplatePath: "OrderConfirmation.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Order #{{invoice.invoiceNumber}} Confirmed",
            Description: "Sent to the customer when an order/invoice is placed."),
        new(
            Name: "Order Status Update",
            Topic: Constants.EmailTopics.OrderStatusChanged,
            TemplatePath: "OrderStatusChanged.cshtml",
            ToExpression: "{{order.invoice.billingAddress.email}}",
            SubjectExpression: "Order #{{order.invoice.invoiceNumber}} Status: {{newStatus}}",
            Description: "Notifies the customer when an order's fulfilment status changes."),
        new(
            Name: "Order Cancelled",
            Topic: Constants.EmailTopics.OrderCancelled,
            TemplatePath: "OrderCancelled.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Order #{{invoice.invoiceNumber}} Cancelled",
            Description: "Notifies the customer when an order/invoice is cancelled."),
        new(
            Name: "Payment Receipt",
            Topic: Constants.EmailTopics.PaymentCreated,
            TemplatePath: "PaymentReceived.cshtml",
            ToExpression: "{{payment.invoice.billingAddress.email}}",
            SubjectExpression: "Payment Received for Order #{{payment.invoice.invoiceNumber}}",
            Description: "Sends a payment receipt when a payment is recorded or captured."),
        new(
            Name: "Payment Failed Notice",
            Topic: Constants.EmailTopics.PaymentFailed,
            TemplatePath: "PaymentFailed.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Action Required: Payment Issue on Order #{{invoice.invoiceNumber}}",
            Description: "Notifies the customer if an asynchronous payment fails or is declined."),
        new(
            Name: "Refund Confirmation",
            Topic: Constants.EmailTopics.PaymentRefunded,
            TemplatePath: "RefundConfirmation.cshtml",
            ToExpression: "{{originalPayment.invoice.billingAddress.email}}",
            SubjectExpression: "Refund Processed for Order #{{originalPayment.invoice.invoiceNumber}}",
            Description: "Confirms a full or partial refund issued to the customer."),
        new(
            Name: "Invoice Payment Reminder",
            Topic: Constants.EmailTopics.InvoiceReminder,
            TemplatePath: "InvoiceReminder.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Payment Reminder: Invoice #{{invoice.invoiceNumber}}",
            Description: "Reminds account customers before an invoice due date."),
        new(
            Name: "Invoice Overdue Notice",
            Topic: Constants.EmailTopics.InvoiceOverdue,
            TemplatePath: "InvoiceOverdue.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Overdue Notice: Invoice #{{invoice.invoiceNumber}}",
            Description: "Notifies account customers when an invoice becomes past due."),
        new(
            Name: "Shipment Preparing",
            Topic: Constants.EmailTopics.ShipmentPreparing,
            TemplatePath: "ShipmentPreparing.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Preparing Your Order #{{shipment.order.invoice.invoiceNumber}}",
            Description: "Lets the customer know their shipment is being packed."),
        new(
            Name: "Shipment Shipped",
            Topic: Constants.EmailTopics.ShipmentShipped,
            TemplatePath: "ShipmentShipped.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Your Order #{{shipment.order.invoice.invoiceNumber}} Has Shipped",
            Description: "Sends carrier and tracking information when a shipment is dispatched."),
        new(
            Name: "Shipment Delivered",
            Topic: Constants.EmailTopics.ShipmentDelivered,
            TemplatePath: "ShipmentDelivered.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Your Order #{{shipment.order.invoice.invoiceNumber}} Has Been Delivered",
            Description: "Confirms delivery when a shipment is marked delivered."),
        new(
            Name: "Ready for Pickup",
            Topic: Constants.EmailTopics.ShipmentReadyForPickup,
            TemplatePath: "ShipmentReadyForPickup.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Your Order #{{shipment.order.invoice.invoiceNumber}} Is Ready for Pickup",
            Description: "Notifies the customer when a Click & Collect order is ready to collect in store."),
        new(
            Name: "Order Picked Up",
            Topic: Constants.EmailTopics.ShipmentPickedUp,
            TemplatePath: "ShipmentPickedUp.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Thanks for Picking Up Your Order #{{shipment.order.invoice.invoiceNumber}}",
            Description: "Confirms that a Click & Collect order has been collected."),
        new(
            Name: "Shipment Cancelled",
            Topic: Constants.EmailTopics.ShipmentCancelled,
            TemplatePath: "ShipmentCancelled.cshtml",
            ToExpression: "{{shipment.order.invoice.billingAddress.email}}",
            SubjectExpression: "Shipment Update for Order #{{shipment.order.invoice.invoiceNumber}}",
            Description: "Informs the customer if a shipment is cancelled."),
        new(
            Name: "Customer Welcome",
            Topic: Constants.EmailTopics.CustomerCreated,
            TemplatePath: "CustomerWelcome.cshtml",
            ToExpression: "{{customer.email}}",
            SubjectExpression: "Welcome to {{store.name}}!",
            Description: "Welcomes newly registered customers to the store."),
        new(
            Name: "Password Reset",
            Topic: Constants.EmailTopics.CustomerPasswordReset,
            TemplatePath: "PasswordReset.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Reset Your Password - {{store.name}}",
            Description: "Sends a secure time-limited password reset link."),
        new(
            Name: "Marketing Opt-In Confirmation",
            Topic: Constants.EmailTopics.CustomerMarketingConfirmation,
            TemplatePath: "CustomerMarketingConfirmation.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Confirm your subscription to {{store.name}}",
            Description: "Sends a confirmation link when double opt-in is enabled in Store Settings."),
        new(
            Name: "Customer Account Activation",
            Topic: Constants.EmailTopics.CustomerAccountActivation,
            TemplatePath: "CustomerAccountActivation.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Activate Your Account at {{store.name}}",
            Description: "Invites migrated or unlinked customers to set a password and claim their account and order history."),
        new(
            Name: "Digital Product Delivery",
            Topic: Constants.EmailTopics.DigitalProductDelivered,
            TemplatePath: "DigitalProductDelivered.cshtml",
            ToExpression: "{{invoice.billingAddress.email}}",
            SubjectExpression: "Your Digital Downloads Are Ready - Order #{{invoice.invoiceNumber}}",
            Description: "Delivers signed download links for digital products."),
        new(
            Name: "Supplier Fulfilment Order",
            Topic: Constants.EmailTopics.FulfilmentSupplierOrder,
            TemplatePath: "SupplierOrder.cshtml",
            ToExpression: "{{supplierEmail}}",
            SubjectExpression: "New Supplier Order #{{orderNumber}}",
            Description: "Dispatches fulfilment instructions to Supplier Direct suppliers."),
        new(
            Name: "Low Stock Admin Alert",
            Topic: Constants.EmailTopics.InventoryLowStock,
            TemplatePath: "LowStockAlert.cshtml",
            ToExpression: "{{store.email}}",
            SubjectExpression: "Low Stock Alert: {{productName}} ({{currentStock}} left)",
            Description: "Alerts the store team when product stock falls below its threshold."),
        new(
            Name: "Back in Stock Notification",
            Topic: Constants.EmailTopics.InventoryBackInStock,
            TemplatePath: "BackInStock.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Back in Stock: {{productName}} at {{store.name}}",
            Description: "Notifies waitlisted shoppers when an out-of-stock product returns to stock."),
        new(
            Name: "Abandoned Cart - First Reminder",
            Topic: Constants.EmailTopics.CheckoutAbandonedFirst,
            TemplatePath: "AbandonedCartFirst.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "You left something in your cart at {{store.name}}",
            Description: "First friendly recovery email sent after checkout abandonment."),
        new(
            Name: "Abandoned Cart - Follow-Up Reminder",
            Topic: Constants.EmailTopics.CheckoutAbandonedReminder,
            TemplatePath: "AbandonedCartReminder.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Still thinking it over? Your cart is waiting",
            Description: "Second recovery email sent after the configured reminder delay."),
        new(
            Name: "Abandoned Cart - Final Notice",
            Topic: Constants.EmailTopics.CheckoutAbandonedFinal,
            TemplatePath: "AbandonedCartFinal.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Final reminder: Your saved cart expires soon",
            Description: "Final recovery email sent before the recovery link expires."),
        new(
            Name: "Product Review Request",
            Topic: Constants.EmailTopics.ReviewRequest,
            TemplatePath: "ReviewRequest.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "How are you enjoying your order from {{store.name}}?",
            Description: "Invites verified buyers to rate and review items from their recent order."),
        new(
            Name: "Product Review Reminder",
            Topic: Constants.EmailTopics.ReviewReminder,
            TemplatePath: "ReviewRequest.cshtml",
            ToExpression: "{{customerEmail}}",
            SubjectExpression: "Quick reminder: share a review of your {{store.name}} order",
            Description: "Follow-up reminder email sent once if the buyer has not yet reviewed their order."),
        new(
            Name: "Return Requested",
            Topic: Constants.EmailTopics.ReturnRequested,
            TemplatePath: "ReturnRequested.cshtml",
            ToExpression: "{{return.invoice.billingAddress.email}}",
            SubjectExpression: "Return Request {{return.rmaNumber}} Received",
            Description: "Confirms receipt of a customer's return request (RMA)."),
        new(
            Name: "Return Approved",
            Topic: Constants.EmailTopics.ReturnApproved,
            TemplatePath: "ReturnApproved.cshtml",
            ToExpression: "{{return.invoice.billingAddress.email}}",
            SubjectExpression: "Return {{return.rmaNumber}} Approved",
            Description: "Notifies the customer that their return request has been approved with shipping details."),
        new(
            Name: "Return Rejected",
            Topic: Constants.EmailTopics.ReturnRejected,
            TemplatePath: "ReturnRejected.cshtml",
            ToExpression: "{{return.invoice.billingAddress.email}}",
            SubjectExpression: "Update on Return Request {{return.rmaNumber}}",
            Description: "Informs the customer if their return request could not be approved."),
        new(
            Name: "Return Received",
            Topic: Constants.EmailTopics.ReturnReceived,
            TemplatePath: "ReturnReceived.cshtml",
            ToExpression: "{{return.invoice.billingAddress.email}}",
            SubjectExpression: "We Received Your Return {{return.rmaNumber}}",
            Description: "Confirms that returned items have arrived and been inspected."),
        new(
            Name: "Return Settled / Refunded",
            Topic: Constants.EmailTopics.ReturnRefunded,
            TemplatePath: "ReturnRefunded.cshtml",
            ToExpression: "{{return.invoice.billingAddress.email}}",
            SubjectExpression: "Return {{return.rmaNumber}} Completed",
            Description: "Confirms refund, store credit, or exchange settlement for a completed return."),
        new(
            Name: "Subscription Started",
            Topic: Constants.EmailTopics.SubscriptionCreated,
            TemplatePath: "SubscriptionCreated.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Is Active",
            Description: "Welcomes a customer when a recurring subscription is created."),
        new(
            Name: "Subscription Renewed",
            Topic: Constants.EmailTopics.SubscriptionRenewed,
            TemplatePath: "SubscriptionRenewed.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Has Renewed",
            Description: "Confirms a recurring renewal payment and upcoming billing date."),
        new(
            Name: "Subscription Payment Failed",
            Topic: Constants.EmailTopics.SubscriptionPaymentFailed,
            TemplatePath: "SubscriptionPaymentFailed.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Action Required: Payment Failed for {{subscription.planName}}",
            Description: "Notifies the customer when a recurring subscription payment fails so they can update their payment method."),
        new(
            Name: "Subscription Trial Ending Soon",
            Topic: Constants.EmailTopics.SubscriptionTrialEnding,
            TemplatePath: "SubscriptionTrialEnding.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your Free Trial for {{subscription.planName}} Is Ending Soon",
            Description: "Reminds the customer before their free trial converts to paid recurring billing."),
        new(
            Name: "Subscription Paused",
            Topic: Constants.EmailTopics.SubscriptionPaused,
            TemplatePath: "SubscriptionPaused.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Is Paused",
            Description: "Confirms that recurring billing for a subscription has been paused."),
        new(
            Name: "Subscription Resumed",
            Topic: Constants.EmailTopics.SubscriptionResumed,
            TemplatePath: "SubscriptionResumed.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Has Resumed",
            Description: "Confirms that a paused or scheduled-cancel subscription is active again."),
        new(
            Name: "Subscription Cancelled",
            Topic: Constants.EmailTopics.SubscriptionCancelled,
            TemplatePath: "SubscriptionCancelled.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Has Been Cancelled",
            Description: "Confirms immediate or end-of-period cancellation of a recurring subscription."),
        new(
            Name: "Subscription Ended",
            Topic: Constants.EmailTopics.SubscriptionEnded,
            TemplatePath: "SubscriptionEnded.cshtml",
            ToExpression: "{{subscription.customer.email}}",
            SubjectExpression: "Your {{subscription.planName}} Subscription Has Ended",
            Description: "Confirms that a recurring subscription has reached the end of its final billing period.")
    ];

    public IReadOnlyList<EmailStarterPresetDefinition> GetStarterPresets() => Presets;

    public async Task<CreateStarterEmailsResultDto> CreateStarterConfigurationsAsync(
        bool enableByDefault = false,
        IReadOnlyCollection<string>? topics = null,
        CancellationToken ct = default)
    {
        var topicFilter = topics is { Count: > 0 }
            ? new HashSet<string>(topics, StringComparer.OrdinalIgnoreCase)
            : null;

        var selectedPresets = topicFilter == null
            ? Presets
            : Presets.Where(p => topicFilter.Contains(p.Topic)).ToList();

        var existingByTopic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in selectedPresets)
        {
            var existing = await configurationService.GetByTopicAsync(preset.Topic, ct);
            if (existing.Count > 0)
            {
                existingByTopic.Add(preset.Topic);
            }
        }

        var created = new List<EmailConfigurationDto>();
        var skipped = 0;

        foreach (var preset in selectedPresets)
        {
            if (existingByTopic.Contains(preset.Topic))
            {
                skipped++;
                continue;
            }

            var createResult = await configurationService.CreateAsync(new CreateEmailConfigurationParameters
            {
                Name = preset.Name,
                Topic = preset.Topic,
                TemplatePath = preset.TemplatePath,
                ToExpression = preset.ToExpression,
                SubjectExpression = preset.SubjectExpression,
                Description = preset.Description,
                Enabled = enableByDefault,
                AttachmentAliases = preset.AttachmentAliases?.ToList() ?? []
            }, ct);

            if (createResult.Success && createResult.ResultObject != null)
            {
                var config = createResult.ResultObject;
                var topicInfo = topicRegistry.GetTopic(config.Topic);
                created.Add(new EmailConfigurationDto
                {
                    Id = config.Id,
                    Name = config.Name,
                    Topic = config.Topic,
                    TopicDisplayName = topicInfo?.DisplayName,
                    TopicCategory = topicInfo?.Category,
                    Enabled = config.Enabled,
                    TemplatePath = config.TemplatePath,
                    ToExpression = config.ToExpression,
                    SubjectExpression = config.SubjectExpression,
                    Description = config.Description,
                    DateCreated = config.DateCreated,
                    DateModified = config.DateModified,
                    TotalSent = config.TotalSent,
                    TotalFailed = config.TotalFailed,
                    LastSentUtc = config.LastSentUtc,
                    AttachmentAliases = config.AttachmentAliases
                });
            }
            else
            {
                logger.LogWarning(
                    "Failed to create starter email preset '{Name}' ({Topic}): {Error}",
                    preset.Name,
                    preset.Topic,
                    createResult.Messages.FirstOrDefault()?.Message);
            }
        }

        var message = created.Count > 0
            ? $"Created {created.Count} starter email configuration(s)" + (skipped > 0 ? $" ({skipped} already configured)." : ".")
            : $"All {skipped} starter email topic(s) are already configured.";

        logger.LogInformation("Starter email presets run complete: {Message}", message);

        return new CreateStarterEmailsResultDto
        {
            CreatedCount = created.Count,
            SkippedExistingCount = skipped,
            CreatedConfigurations = created,
            Message = message
        };
    }
}
