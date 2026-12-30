---
description: Generate shareable backoffice payment links across supported providers and automate due-soon and overdue invoice reminder emails.
---

# Payment Links and Invoice Reminders

Collect unpaid invoices (phone orders, B2B Purchase Orders, custom quotes) with admin-generated **Payment Links** and automated **Invoice Reminders**.

## Payment Links

Generate shareable hosted pay URLs from **Merchello → Sales → Orders → [Order]**:

1. Pick an enabled provider with `SupportsPaymentLinks = true`; creates a link for remaining `BalanceDue` (rejected if `Paid`, `Refunded`, `ChargedBack`, `Authorized` with full coverage, cancelled, or `BalanceDue <= 0`).
2. A new link replaces the old one. If the provider does not close the old link, no new link is made, because the customer could then pay twice.
3. Metadata stores on `Invoice.ExtendedData`: `PaymentLink:Url`, `PaymentLink:ProviderId`, `PaymentLink:ProviderAlias`, `PaymentLink:ProviderDisplayName`, `PaymentLink:CreatedAt`, `PaymentLink:CreatedBy`, `PaymentLink:Amount`, `PaymentLink:Currency`, and `PaymentLink:StillLive` (links the provider did not close).
4. When paid on the provider's hosted page, the webhook reconciles the payment and marks the invoice **Paid**.
5. `PaymentLinkLifecycleHandler` closes the link at the provider when the invoice takes no payment any more: it is paid, cancelled, refunded in full or charged back. After a part refund the link stays, because the customer still has to pay.

!!! warning "Webhooks are required for reconciliation"
    Customers pay on the provider's hosted page. Mollie, Quickpay and Revolut then send them to `/checkout/return` of your storefront, which thanks them and shows nothing about the order, because their browser may never have seen your checkout. The webhook records the payment. Ensure `https://your-site.com/umbraco/merchello/webhooks/payments/{providerAlias}` is live over HTTPS with a valid signing secret, or paid links stay **Unpaid** until reconciled manually. Test safely in **Merchello → Configuration → Providers → Payments → [Provider] → Test → Payment Links / Webhooks**.

### When a link cannot be made or closed

- **An earlier payment is not clear.** The customer may already have paid, for example when the connection to the provider was lost. Merchello makes no link for 15 minutes. After that, check the payment provider. If the payment is not there, choose **Allow Another Payment**. If it still arrives later, the order shows that too much was paid, and you refund one payment.
- **The provider does not close a link.** The panel keeps showing it, because the customer can still pay with it. Close it at the provider, then choose **I Closed This Link**. A link that an earlier version left open on a cancelled or refunded order is shown there too.

Both actions need **Edit Orders** (`Merchello.Orders.Write`). They ask for confirmation and add your name to the timeline.

### After you gave unmatched money back

A provider sometimes takes money that does not fit the order. You then record that payment on the order and refund it. After a full refund you can make a new link, or use **Record Payment**, because the customer still has not paid. This does not apply to an order whose own payment was refunded: create a new order for that.

### Supported Providers (All 18 Providers)

| Provider | Payment Links | Mechanism |
|----------|---------------|-----------|
| **Stripe** | Yes | Stripe Payment Links API |
| **PayPal** | Yes | PayPal Invoicing V2 API (`payer-view` URL) |
| **Mollie** | Yes | Mollie Payment Links API v2 |
| **Quickpay** | Yes | Quickpay Payment Window (`POST /payments` + `PUT /payments/{id}/link`) |
| **Revolut** | Yes | Revolut Hosted Checkout order link |
| **Braintree, WorldPay, Amazon Pay, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, TrueLayer, Gift Card, Zero-Value, Manual** | **No** | Not supported *(for B2B quotes without gateway links, use [Draft Order Checkout Links](../orders/draft-orders-and-quotes.md))* |

### Backoffice API (`/umbraco/api/v1`)

Admin-only via [`PaymentLinksApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentLinksApiController.cs) and [`IPaymentLinkService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentLinkService.cs):

| Endpoint | Purpose |
|----------|---------|
| `POST /umbraco/api/v1/payment-links` | Create link (`{ invoiceId, providerAlias }`) → `PaymentLinkInfoDto` |
| `GET /umbraco/api/v1/invoices/{invoiceId}/payment-link` | Current link info (`hasActiveLink`, `paymentUrl`, `amount`, `currencyCode`, `isAmountStale`, `isPaid`, `isCancelled`, `isRefunded`, `canBePaidAgain`, `isChargedBack`, `paymentHold`, `stillLiveLinks`) |
| `POST /umbraco/api/v1/invoices/{invoiceId}/payment-link/deactivate` | Close at the provider and forget the link. Returns `400` and keeps the link when the provider does not close it |
| `POST /umbraco/api/v1/invoices/{invoiceId}/payment-link/allow-another-payment` | Allow a payment although an earlier one was never confirmed (`{ holdId }` from `paymentHold`) |
| `POST /umbraco/api/v1/invoices/{invoiceId}/payment-link/confirm-closed` | Confirm that a link was closed at the provider (`{ linkId }` from `stillLiveLinks`) |
| `GET /umbraco/api/v1/payment-links/providers` | List enabled providers supporting payment links |

## Invoice Reminders

`InvoiceReminderJob` (`BackgroundService`, 5-min startup delay, min 1-hr cadence) invokes `IInvoiceReminderService.ProcessRemindersAsync()` for non-cancelled unpaid invoices with a `DueDate`:

| Type | Trigger | Notification | Email Topic |
|------|---------|--------------|-------------|
| **Due Soon** | Within `ReminderDaysBeforeDue` before `DueDate` (once) | `InvoiceReminderNotification` (`Invoice`, `DaysUntilDue`) | `invoice.reminder` |
| **Overdue** | Past `DueDate`, every `OverdueReminderIntervalDays` up to `MaxOverdueReminders` | `InvoiceOverdueNotification` (`Invoice`, `DaysOverdue`, `ReminderNumber`) | `invoice.overdue` |

### Settings & Deduplication

Configured in **Merchello → Configuration → Store Settings → General & Policies → Store & Currency** via `IMerchelloStoreSettingsService` ([`InvoiceReminderSettings.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/InvoiceReminderSettings.cs); `Merchello:Invoices:Reminders` in `appsettings.json` is pre-DB bootstrap only):

- `ReminderDaysBeforeDue`: **`7`** · `OverdueReminderIntervalDays`: **`7`** (min `1`) · `MaxOverdueReminders`: **`3`** · `CheckIntervalHours`: **`24`** (min `1`)
- Deduplicated via `Invoice.ExtendedData`: `InvoiceReminder:LastSent` (ISO-8601 UTC), `InvoiceReminder:OverdueCount`, `InvoiceReminder:LastOverdueSent`.
- An invoice gets at most one overdue reminder per check, and the interval counts from the last one that was sent.
- **Late reminders:** when a second or later reminder is overdue itself, for example because the site was switched off or after an upgrade (2.x, 3.x and 4.x releases until 2.14.2, 3.14.2 and 4.14.1 never sent one), the late ones are spread: at most one a day per customer and about 50 a day per store, the oldest invoice first. Reminders that are on time do not wait. To send no more reminders for old invoices, lower `MaxOverdueReminders`.

Configure **`invoice.reminder`** / **`invoice.overdue`** templates in Email Builder (embed the invoice's payment link for one-click settlement) or implement `INotificationAsyncHandler<InvoiceReminderNotification>` / `INotificationAsyncHandler<InvoiceOverdueNotification>`.

## Next Steps

- [Built-in Payment Providers](payment-providers.md) · [Manual Orders](../orders/manual-orders.md) · [Draft Orders & Quotes](../orders/draft-orders-and-quotes.md) · [Email System](../email/email-overview.md) · [Notification System](../notifications/notification-system.md) · [Background Jobs](../background-jobs/background-jobs.md)
