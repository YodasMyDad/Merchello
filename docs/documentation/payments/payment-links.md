---
description: Generate shareable backoffice payment links across supported providers and automate due-soon and overdue invoice reminder emails.
---

# Payment Links and Invoice Reminders

Merchello provides two built-in tools for collecting unpaid invoices (such as phone orders, B2B Purchase Orders, or custom quotes): **payment links** (admin-generated shareable pay URLs) and **invoice reminders** (automated due-soon and overdue notifications).

## Payment Links

Staff generate shareable payment URLs directly from an order in **Merchello > Orders > [Order]**:

1. Select an enabled provider that supports payment links (`SupportsPaymentLinks = true`) and create a link for the invoice's remaining `BalanceDue` (rejected if already paid or zero balance).
2. Any existing active payment link on the invoice is automatically deactivated at the provider before creating the new one.
3. Link metadata is saved on `Invoice.ExtendedData` (`PaymentLink:Url`, `PaymentLink:ProviderId`, `PaymentLink:ProviderAlias`, `PaymentLink:ProviderDisplayName`, `PaymentLink:CreatedAt`, `PaymentLink:CreatedBy`).
4. Share the URL with the customer (or embed it in reminder emails). When the customer pays on the provider's hosted page, the provider's webhook notifies Merchello and marks the invoice **Paid**.

!!! warning "Webhooks are required for automatic reconciliation"
    Payment link checkouts happen entirely on the provider's hosted page; the customer does not have to return to your storefront. Your provider's webhook endpoint (`https://your-site.com/umbraco/merchello/webhooks/payments/{providerAlias}`) **must be configured, publicly reachable over HTTPS, and signed with a valid webhook secret**, otherwise paid links will remain **Unpaid** in Merchello until reconciled manually.

!!! tip "Test payment links before sending to customers"
    You can verify payment link creation safely in sandbox mode from **Merchello > Providers > Payments > [Provider] > Test**, using the **Payment Links** tab (and test webhook reconciliation on the **Webhooks** tab).

### Supported Providers

| Provider | Payment Links | Mechanism |
|----------|---------------|-----------|
| **Stripe** | Yes | Stripe Payment Links API |
| **PayPal** | Yes | PayPal Invoicing V2 API (`payer-view` URL) |
| **Mollie** | Yes | Mollie Payment Links API v2 |
| **Quickpay** | Yes | Quickpay Payment Window link (`POST /payments` + `PUT /payments/{id}/link`) |
| **Revolut** | Yes | Revolut Hosted Checkout order link |
| **Braintree** | No | Not supported |
| **WorldPay** | No | Not supported |
| **Amazon Pay** | No | Not supported |
| **Shop Pay** | No | Not supported |
| **Manual** | No | Not supported |

### Backoffice API

Payment links are admin-only (no storefront API), exposed by [`PaymentLinksApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentLinksApiController.cs) under `/umbraco/api/v1` and orchestrated by [`IPaymentLinkService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentLinkService.cs):

| Endpoint | Purpose |
|----------|---------|
| `POST /umbraco/api/v1/payment-links` | Create a link (`{ invoiceId, providerAlias }`) → `PaymentLinkInfoDto` |
| `GET /umbraco/api/v1/invoices/{invoiceId}/payment-link` | Get current link info (`hasActiveLink`, `isPaid`, `paymentUrl`) |
| `POST /umbraco/api/v1/invoices/{invoiceId}/payment-link/deactivate` | Deactivate link at provider and clear `ExtendedData` |
| `GET /umbraco/api/v1/payment-links/providers` | List enabled providers supporting payment links |

## Invoice Reminders

`InvoiceReminderJob` (`BackgroundService`, 5-minute startup delay, minimum 1-hour interval) invokes `IInvoiceReminderService.ProcessRemindersAsync()` to find non-cancelled unpaid invoices with a `DueDate` within the reminder window and publish notifications:

| Type | Trigger | Notification | Email Topic |
|------|---------|--------------|-------------|
| **Due Soon** | Within `ReminderDaysBeforeDue` before `DueDate` (sent once) | `InvoiceReminderNotification` (`Invoice`, `DaysUntilDue`) | `invoice.reminder` |
| **Overdue** | Past `DueDate`, every `OverdueReminderIntervalDays` up to `MaxOverdueReminders` | `InvoiceOverdueNotification` (`Invoice`, `DaysOverdue`, `ReminderNumber`) | `invoice.overdue` |

### Configuration

Invoice reminder timings are configured in **Umbraco Backoffice (`Merchello > Settings > Store`)** and read at runtime via `IMerchelloStoreSettingsService` ([`InvoiceReminderSettings.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/InvoiceReminderSettings.cs)). Any `Merchello:Invoices:Reminders` keys in `appsettings.json` are used only as initial pre-DB bootstrap defaults:

| Setting | Default | Notes |
|---------|---------|-------|
| `ReminderDaysBeforeDue` | `7` | Days before `DueDate` to send the due-soon alert |
| `OverdueReminderIntervalDays` | `7` | Days between overdue reminders (clamped `>= 1`) |
| `MaxOverdueReminders` | `3` | Maximum overdue reminders per invoice |
| `CheckIntervalHours` | `24` | Background job check cadence (minimum `1` hour) |

### Deduplication

Sent reminders are tracked on `Invoice.ExtendedData` so repeated job runs never resend duplicate emails:

- `InvoiceReminder:LastSent`: ISO-8601 UTC timestamp of the due-soon reminder
- `InvoiceReminder:OverdueCount`: number of overdue reminders sent
- `InvoiceReminder:LastOverdueSent`: ISO-8601 UTC timestamp of the last overdue reminder

### Handling Reminders

Configure templates for the **`invoice.reminder`** and **`invoice.overdue`** topics in the Email Builder, or implement custom notification handlers:

```csharp
public class MyDueSoonHandler : INotificationAsyncHandler<InvoiceReminderNotification>
{
    public Task HandleAsync(InvoiceReminderNotification notification, CancellationToken ct)
    {
        var invoice = notification.Invoice;
        var daysUntilDue = notification.DaysUntilDue;
        return Task.CompletedTask;
    }
}

public class MyOverdueHandler : INotificationAsyncHandler<InvoiceOverdueNotification>
{
    public Task HandleAsync(InvoiceOverdueNotification notification, CancellationToken ct)
    {
        var invoice = notification.Invoice;
        var daysOverdue = notification.DaysOverdue;
        var reminderNumber = notification.ReminderNumber;
        return Task.CompletedTask;
    }
}
```

!!! tip "Combine reminders with payment links"
    Include the invoice's payment link in your `invoice.reminder` and `invoice.overdue` email templates so customers can settle the balance in one click.

## Next Steps

- [Built-in Payment Providers](payment-providers.md): webhook setup for Stripe, PayPal, Mollie, Quickpay, and Revolut
- [Manual Orders](../orders/manual-orders.md): creating phone or B2B invoices in the backoffice
- [Email System](../email/email-overview.md): configuring `invoice.reminder` and `invoice.overdue` templates
- [Notification System](../notifications/notification-system.md): writing custom notification handlers
- [Background Jobs](../background-jobs/background-jobs.md): `InvoiceReminderJob` lifecycle
