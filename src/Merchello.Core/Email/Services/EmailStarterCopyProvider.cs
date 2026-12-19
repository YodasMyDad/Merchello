using Merchello.Core.Email.Dtos;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Supplies sensible topic-specific starter copy for the Backoffice no-code email copy editor.
/// </summary>
public static class EmailStarterCopyProvider
{
    public static EmailStarterCopyDto GetStarterCopy(string topic)
    {
        var safeTopic = (topic ?? string.Empty).Trim();
        return safeTopic.ToLowerInvariant() switch
        {
            Constants.EmailTopics.OrderCreated => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Order #{{order.invoice.invoiceNumber}} Confirmed",
                BodyContent = "<p>Hi {{order.invoice.billingAddress.name | there}},</p><p>Thank you for your order! We have received it and will begin preparing your items shortly. You will receive another email as soon as your order ships.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "If you have any questions about your order, simply reply to this email or contact {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.InvoiceCreated => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Order #{{invoice.invoiceNumber}} Confirmed",
                BodyContent = "<p>Hi {{invoice.billingAddress.name | there}},</p><p>Thank you for your order! We have received it and will begin preparing your items shortly. You will receive another email as soon as your order ships.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "If you have any questions about your order, simply reply to this email or contact {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.InvoicePaid => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Invoice #{{payment.invoice.invoiceNumber}} Paid",
                BodyContent = "<p>Hi {{payment.invoice.billingAddress.name | there}},</p><p>Thank you! Your invoice <strong>#{{payment.invoice.invoiceNumber}}</strong> has been paid in full.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "Please keep this confirmation for your records.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.InvoiceReminder or Constants.EmailTopics.InvoiceOverdue => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Payment Reminder — Invoice #{{invoice.invoiceNumber}}",
                BodyContent = "<p>Hi {{invoice.billingAddress.name | there}},</p><p>This is a friendly reminder regarding invoice <strong>#{{invoice.invoiceNumber}}</strong> with a remaining balance due.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "If you have already sent payment, please disregard this notice or contact {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.OrderStatusChanged => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Update on Order #{{order.invoice.invoiceNumber}}",
                BodyContent = "<p>Hi {{order.invoice.billingAddress.name | there}},</p><p>The status of your order has been updated to <strong>{{newStatus}}</strong>.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "Questions about your order? Contact us at {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.OrderCustomStatusChanged => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Update on Order #{{order.invoice.invoiceNumber}}",
                BodyContent = "<p>Hi {{order.invoice.billingAddress.name | there}},</p><p>The stage of your order has been updated to <strong>{{newStatus.name | Updated}}</strong>.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "Questions about your order? Contact us at {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.OrderCancelled => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Order #{{invoice.invoiceNumber}} Cancelled",
                BodyContent = "<p>Hi {{invoice.billingAddress.name | there}},</p><p>Your order <strong>#{{invoice.invoiceNumber}}</strong> has been cancelled. If a payment was captured, any eligible refund will be processed to your original payment method.</p>",
                FooterCopyExpression = "If this cancellation was unexpected, please reach out to {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.PaymentCreated => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Payment Received",
                BodyContent = "<p>Hi {{payment.invoice.billingAddress.name | there}},</p><p>Thank you! We have received your payment for order <strong>#{{payment.invoice.invoiceNumber}}</strong>.</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "Please keep this receipt for your records.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.PaymentRefunded or Constants.EmailTopics.InvoiceRefunded => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Refund Processed",
                BodyContent = "<p>Hi {{originalPayment.invoice.billingAddress.name | there}},</p><p>We have processed a refund for order <strong>#{{originalPayment.invoice.invoiceNumber}}</strong>. Depending on your card issuer or bank, funds typically appear within 5–10 business days.</p>",
                FooterCopyExpression = "Need help? Contact us at {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.ShipmentShipped => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Your Order Is on the Way!",
                BodyContent = "<p>Hi {{shipment.address.name | there}},</p><p>Great news — your shipment for order <strong>#{{shipment.order.invoice.invoiceNumber}}</strong> has left our warehouse and is on its way to you.</p>",
                CtaLabelExpression = "Track Your Package",
                CtaUrlExpression = "{{shipment.trackingUrl}}",
                FooterCopyExpression = "Tracking updates may take up to 24 hours to appear with the carrier.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.ShipmentDelivered => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Your Order Has Been Delivered",
                BodyContent = "<p>Hi {{shipment.address.name | there}},</p><p>Your package for order <strong>#{{shipment.order.invoice.invoiceNumber}}</strong> has been delivered. We hope you love it!</p>",
                CtaLabelExpression = "View Order Status",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "If anything isn't quite right with your delivery, please reply to this email.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.ShipmentReadyForPickup => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Your Order Is Ready for Pickup!",
                BodyContent = "<p>Hi {{shipment.order.invoice.billingAddress.name | there}},</p><p>Great news — your order <strong>#{{shipment.order.invoice.invoiceNumber}}</strong> is packed and ready to collect from <strong>{{shipment.warehouse.name | our store}}</strong>.</p><p>Please bring your order confirmation email when you come to collect your items.</p>",
                CtaLabelExpression = "View Pickup Details",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "Have questions about collecting your order? Contact us at {{store.email}}.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.ShipmentPickedUp => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Your Order Has Been Picked Up",
                BodyContent = "<p>Hi {{shipment.order.invoice.billingAddress.name | there}},</p><p>Thank you for collecting your order <strong>#{{shipment.order.invoice.invoiceNumber}}</strong> from <strong>{{shipment.warehouse.name | our store}}</strong>. We hope you enjoy your purchase!</p>",
                CtaLabelExpression = "View Order Receipt",
                CtaUrlExpression = "{{orderStatusUrl}}",
                FooterCopyExpression = "If anything isn't quite right with your order, please reply to this email.",
                IncludeOrderSummary = true
            },
            Constants.EmailTopics.CustomerCreated => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Welcome to {{store.name}}!",
                BodyContent = "<p>Hi {{customer.firstName | there}},</p><p>Thank you for creating an account with us. You can now check out faster, track your orders, and manage your saved details anytime.</p>",
                CtaLabelExpression = "Start Shopping",
                CtaUrlExpression = "{{store.websiteUrl}}",
                FooterCopyExpression = "We're glad to have you with us!",
                IncludeOrderSummary = false
            },
            Constants.EmailTopics.CustomerMarketingConfirmation => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Confirm Your Subscription to {{store.name}}",
                BodyContent = "<p>Hi {{customer.firstName | there}},</p><p>Please confirm that you would like to receive marketing emails and updates from <strong>{{store.name}}</strong>.</p><p>If you did not request this subscription, you can safely ignore this email.</p>",
                CtaLabelExpression = "Confirm Subscription",
                CtaUrlExpression = "{{confirmationUrl}}",
                FooterCopyExpression = "This confirmation link expires in 7 days. Questions? Contact {{store.email}}.",
                IncludeOrderSummary = false
            },
            Constants.EmailTopics.CustomerAccountActivation => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "Activate Your {{store.name}} Account",
                BodyContent = "<p>Hi {{customer.firstName | there}},</p><p>We have moved to our new online store at <strong>{{store.name}}</strong>. Click the button below to choose a password and access your account and past order history.</p><p>If you didn't expect this invitation, you can safely ignore this email.</p>",
                CtaLabelExpression = "Activate Your Account",
                CtaUrlExpression = "{{activationUrl}}",
                FooterCopyExpression = "This activation link is single-use and expires automatically. Questions? Contact {{store.email}}.",
                IncludeOrderSummary = false
            },
            Constants.EmailTopics.InventoryBackInStock => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "{{productName}} Is Back in Stock!",
                BodyContent = "<p>Good news — <strong>{{productName}}</strong> ({{formattedPrice}}) is back in stock at <strong>{{store.name}}</strong>.</p><p>Stock can sell quickly, so grab yours before it sells out again.</p>",
                CtaLabelExpression = "Shop Now",
                CtaUrlExpression = "{{productUrl}}",
                FooterCopyExpression = "You received this alert because you asked to be notified when this item returned to stock.",
                IncludeOrderSummary = false
            },
            Constants.EmailTopics.CheckoutAbandonedFirst
                or Constants.EmailTopics.CheckoutAbandonedReminder
                or Constants.EmailTopics.CheckoutAbandonedFinal
                or Constants.EmailTopics.CheckoutAbandoned => new EmailStarterCopyDto
                {
                    Topic = safeTopic,
                    HeadingExpression = "You Left Something Behind",
                    BodyContent = "<p>Hi {{customerName | there}},</p><p>Your basket at <strong>{{store.name}}</strong> is still saved and ready whenever you are.</p>",
                    CtaLabelExpression = "Complete Your Order",
                    CtaUrlExpression = "{{recoveryLink}}",
                    FooterCopyExpression = "Availability and pricing are confirmed when you return to checkout.",
                    IncludeOrderSummary = true
                },
            Constants.EmailTopics.ReturnRequested
                or Constants.EmailTopics.ReturnApproved
                or Constants.EmailTopics.ReturnRejected
                or Constants.EmailTopics.ReturnReceived
                or Constants.EmailTopics.ReturnRefunded
                or Constants.EmailTopics.ReturnStatusChanged => new EmailStarterCopyDto
                {
                    Topic = safeTopic,
                    HeadingExpression = "Update on Return {{return.rmaNumber}}",
                    BodyContent = "<p>Hi {{return.invoice.billingAddress.name | there}},</p><p>We are writing with an update regarding your return request <strong>{{return.rmaNumber}}</strong>.</p>",
                    CtaLabelExpression = "View Return Status",
                    CtaUrlExpression = "{{store.websiteUrl}}/account",
                    FooterCopyExpression = "Please include your RMA number clearly on or inside your return package.",
                    IncludeOrderSummary = true
                },
            _ => new EmailStarterCopyDto
            {
                Topic = safeTopic,
                HeadingExpression = "{{store.name}} Update",
                BodyContent = "<p>Hello,</p><p>We have an update from <strong>{{store.name}}</strong>. Customize this message and insert dynamic tokens using the token picker.</p>",
                CtaLabelExpression = "Visit Store",
                CtaUrlExpression = "{{store.websiteUrl}}",
                FooterCopyExpression = "If you have any questions, contact us at {{store.email}}.",
                IncludeOrderSummary = true
            }
        };
    }
}
