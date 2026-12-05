# Payment Links and Invoice Reminders

Merchello provides two features for collecting unpaid invoices: **payment links** (admin-generated shareable pay URLs) and **invoice reminders** (automated due-soon and overdue notifications).

## Payment Links

Staff generate shareable payment URLs from the backoffice order detail view for phone orders, custom quotes, or offline invoices:

1. Staff selects a supported provider (`SupportsPaymentLinks = true`) and creates a link for the invoice's remaining `BalanceDue` (rejected if already paid or zero balance).
2. Any existing active payment link on the invoice is deactivated automatically before creating the new one.
3. Link metadata is stored on `Invoice.ExtendedData` (`PaymentLink:Url`, `PaymentLink:ProviderId`, `PaymentLink:ProviderAlias`, `PaymentLink:ProviderDisplayName`, `PaymentLink:CreatedAt`, `PaymentLink:CreatedBy`).
4. Customer pays via the hosted provider page; the payment is recorded against the invoice via webhook.

### Supported Providers

| Provider | Payment Links | Mechanism |
|----------|---------------|-----------|
| Stripe | Yes | Stripe Payment Links API |
| PayPal | Yes | PayPal Invoicing V2 API (`payer-view` URL) |
| Amazon Pay, Braintree, WorldPay, Manual | No | Not supported |

### Backoffice API

Payment links are admin-only (no storefront API), exposed by [`PaymentLinksApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentLinksApiController.cs) under `/umbraco/api/v1` and orchestrated by [`IPaymentLinkService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentLinkService.cs):

| Endpoint | Purpose |
|----------|---------|
| `POST /umbraco/api/v1/payment-links` | Create a link (`{ invoiceId, providerAlias }`) -> `PaymentLinkInfoDto` |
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

`InvoiceReminderJob` reads DB-backed store settings first and falls back to `Merchello:Invoices:Reminders` in `appsettings.json` ([`InvoiceReminderSettings.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/InvoiceReminderSettings.cs)):

```json
{
  "Merchello": {
    "Invoices": {
      "Reminders": {
        "ReminderDaysBeforeDue": 7,
        "OverdueReminderIntervalDays": 7,
        "MaxOverdueReminders": 3,
        "CheckIntervalHours": 24
      }
    }
  }
}
```

### Deduplication

Sent reminders are tracked on `Invoice.ExtendedData` so repeated job runs do not resend emails:

- `InvoiceReminder:LastSent` — ISO-8601 UTC timestamp of the due-soon reminder
- `InvoiceReminder:OverdueCount` — number of overdue reminders sent
- `InvoiceReminder:LastOverdueSent` — ISO-8601 UTC timestamp of the last overdue reminder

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
        var daysOverdue = notification.DaysOverdue;
        var reminderNumber = notification.ReminderNumber;
        return Task.CompletedTask;
    }
}
```

!!! tip "Combine reminders with payment links"
    Include the invoice's payment link in your `invoice.reminder` and `invoice.overdue` email templates so customers can pay in one click.

## Related

- [Built-in Payment Providers](payment-providers.md) — provider payment link support
- [Email System](../email/email-overview.md) — configuring `invoice.reminder` and `invoice.overdue` templates
- [Notification System](../notifications/notification-system.md) — custom notification handlers
- [Background Jobs](../background-jobs/background-jobs.md) — `InvoiceReminderJob` lifecycle
