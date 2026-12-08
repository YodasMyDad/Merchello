---
description: How Merchello renders Razor/MJML transactional emails securely in an isolated DefaultHttpContext, resolves tokens and PDF/CSV attachments, and retries queued deliveries.
---

# Email System

Merchello's transactional email pipeline connects internal [notifications](../notifications/notification-system.md) to Razor/MJML templates and a database-backed delivery queue with automatic retries.

!!! tip "Visual workflow orchestration with Umbraco Automate"
    Use Merchello Emails for standard transactional customer notifications (Order Confirmation, Shipping Updates, Abandoned Cart). Pair with [`Umbraco.Community.Merchello.Automate`](../automation/index.md) when you need multi-step conditional logic, human approvals, dynamic single-use coupon generation, or scheduled team digests.

## Pipeline

```text
Notification -> EmailNotificationHandler (priority 2100)
  -> Resolve enabled configs for topic -> Render Razor/MJML & attachments
  -> Queue OutboundDelivery (Pending) -> OutboundDeliveryJob -> Umbraco IEmailSender
```

- Multiple email configurations can subscribe to the same topic (e.g., customer order confirmation + warehouse alert on `order.created`).
- [`EmailNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Handlers/EmailNotificationHandler.cs#L194) catches and logs all errors without rethrowing so email failures never break the triggering business operation.
- Priority **2100** runs after business logic (`1000`), timeline logging (`2000`), and upsell email enrichment (`2050`), and before outbound webhooks (`2200`). See [Notification System; Priority Ranges](../notifications/notification-system.md#priority-ranges).

## Email Configurations & Tokens

Manage configurations in the backoffice under **Merchello > Emails**.

| Field | Description |
| --- | --- |
| `Name` | Display name (e.g., "Order Confirmation") |
| `Topic` | Triggering notification topic |
| `TemplatePath` | Relative `.cshtml` template path (e.g., `OrderConfirmation.cshtml`) |
| `ToExpression` | Recipient address(es), supports `{{token}}` syntax (`,` or `;` delimited) |
| `CcExpression` / `BccExpression` | Optional CC / BCC expressions |
| `FromExpression` | Optional sender expression (falls back to Backoffice `DefaultFromAddress` formatted with `DefaultFromName`, then `Store.Email`, then `null` so Umbraco's SMTP `From` setting applies) |
| `SubjectExpression` | Subject line with `{{token}}` syntax |
| `AttachmentAliases` | Attachment aliases to include (e.g., `["invoice-saved-pdf"]`) |
| `Enabled` | Toggle delivery without deleting |

`IEmailTokenResolver` resolves `{{path.to.property}}` expressions against the triggering notification and `EmailStoreContext` (`store.*`):

```text
# Topic: invoice.created (InvoiceSavedNotification)
Subject: "Order #{{invoice.invoiceNumber}} Confirmed"
To: "{{invoice.billingAddress.email}}"

# Topic: order.created (OrderCreatedNotification)
Subject: "Order #{{order.invoice.invoiceNumber}} Confirmed"
To: "{{order.invoice.billingAddress.email}}"
```

## Email Topics (29 Across 9 Categories)

Registered in [`IEmailTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/EmailTopicRegistry.cs) with constants in [`Constants.EmailTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L303). Always reference `Constants.EmailTopics` rather than raw strings.

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.status_changed`, `order.cancelled` *(from `InvoiceCancelledNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted`, `invoice.reminder` *(from `InvoiceReminderJob`)*, `invoice.overdue` *(from `InvoiceReminderJob`)* |
| **Payments** | `payment.created`, `payment.refunded` |
| **Shipping** | `shipment.created`, `shipment.preparing` *(both from `ShipmentCreatedNotification`)*, `shipment.updated`, `shipment.shipped`, `shipment.delivered`, `shipment.cancelled` *(status-routed from `ShipmentStatusChangedNotification`)* |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.password_reset` |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Inventory** | `inventory.low_stock` |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.supplier_order` *(Supplier Direct)* |

## MJML Templates

Templates are Razor (`.cshtml`) views strongly typed to `EmailModel<TNotification>` whose output is compiled to responsive HTML by [`IMjmlCompiler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/MjmlCompiler.cs). Mix `@Html.Mjml()` helpers (`Merchello.Email.Extensions`) with raw MJML elements. Theme colors and fonts come from [`EmailThemeSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailThemeSettings.cs); store name, contact email, phone, website URL, `LogoUrl`, and `Address` come from `Model.Store` (`EmailStoreContext`).

Sample templates live in [`src/Merchello.Site/Views/Emails/`](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site/Views/Emails) (`OrderConfirmation.cshtml`, `AbandonedCartFirst.cshtml`, `AbandonedCartReminder.cshtml`, `AbandonedCartFinal.cshtml`, `DigitalProductDelivered.cshtml`, `PasswordReset.cshtml`, `SupplierOrder.cshtml`).

Default template search order ([`EmailSettings.TemplateViewLocations`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailSettings.cs#L12)):

1. `/Views/Emails/{0}.cshtml` *(host overrides checked first)*
2. `/App_Plugins/Merchello/Views/Emails/{0}.cshtml` *(built-in RCL templates)*

!!! note "Template Path Containment & Isolated Rendering"
    [`EmailRazorViewRenderer`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Email/Services/EmailRazorViewRenderer.cs) enforces strict `.cshtml` path containment within configured `TemplateViewLocations` (blocking `..`/`.` traversal segments, backslashes, drive prefixes, and paths outside allowed folders), renders every email in an **isolated `DefaultHttpContext`** with a no-op in-memory `TempData` provider so live storefront/admin `RouteData`, `TempData`, and cookies are never mutated, and **fails closed** on MJML compilation errors so raw `<mjml>` markup is never emailed to customers.

## Attachments

Built-in `IEmailAttachment<TNotification>` implementations (auto-discovered via [`ExtensionManager`](../extending/extension-manager.md)):

| Alias | Notification | Output |
| --- | --- | --- |
| `invoice-saved-pdf` | `InvoiceSavedNotification` | PDF invoice (`Invoice-{number}.pdf`) |
| `order-invoice-pdf` | `OrderCreatedNotification` | Order confirmation PDF (`Order-{number}.pdf`) |
| `order-line-items-csv` | `OrderCreatedNotification` | Order line items CSV (`Order-{number}-Items.csv`) |

Limits default to **10 MB** per attachment (`MaxAttachmentSizeBytes`) and **25 MB** total per email (`MaxTotalAttachmentSizeBytes`); oversized attachments are logged and skipped without failing the email. Generated attachments are written to `AttachmentStoragePath` at queue time, deleted on completion or permanent failure, and orphaned folders are purged every 6 hours by `EmailAttachmentCleanupJob` after `AttachmentRetentionHours` (default `72`).

## Delivery Queue & Retries

Email and [webhook](../webhooks/webhooks-overview.md) deliveries share the [`OutboundDelivery`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Models/OutboundDelivery.cs) table (`DeliveryType`: `Webhook = 0`, `Email = 1`) and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs).

- **Queue-time rendering:** `EmailService.QueueDeliveryAsync` resolves tokens, renders the MJML template, and generates attachments when queueing. Template render errors create a terminal `Failed` delivery immediately; otherwise the row starts `Pending`.
- **Retries:** `OutboundDeliveryJob` sends pending/retrying emails in batches of 50 via Umbraco's `IEmailSender`. Send failures move to `Retrying` using `RetryDelaysSeconds` (`[60, 300, 900]`) while `AttemptNumber < MaxRetries` (default `3`), then transition to terminal **`Failed`** (note: webhooks use `Abandoned` on retry exhaustion, whereas emails use `Failed`).
- **Statuses:** `Pending`, `Sending`, `Succeeded`, `Failed`, `Retrying`, `Abandoned`.
- **Cleanup:** `OutboundDeliveryJob` deletes non-active email delivery rows (`Succeeded`/`Failed`/`Abandoned`) older than `DeliveryRetentionDays` (default `30`).

## Configuration

Sender details (`DefaultFromAddress`, `DefaultFromName`) and MJML theme colors/font are configured in **Merchello > Settings > Email**. Infrastructure delivery settings bind from `Merchello:Email` (`EmailSettings`) in `appsettings.json`:

```json
{
  "Merchello": {
    "Email": {
      "TemplateViewLocations": [
        "/Views/Emails/{0}.cshtml",
        "/App_Plugins/Merchello/Views/Emails/{0}.cshtml"
      ],
      "MaxRetries": 3,
      "RetryDelaysSeconds": [60, 300, 900],
      "DeliveryRetentionDays": 30,
      "MaxAttachmentSizeBytes": 10485760,
      "MaxTotalAttachmentSizeBytes": 26214400,
      "AttachmentStoragePath": "App_Data/Email_Attachments",
      "AttachmentRetentionHours": 72
    }
  }
}
```

!!! tip "Sender fallback, array replacement & template overrides"
    - **Sender precedence:** `EmailConfiguration.FromExpression` → Backoffice `DefaultFromAddress` (formatted as `"Display Name" <address>` when `DefaultFromName` is set) → Backoffice `Store.Email` → `null` (falling back to Umbraco's configured SMTP `From` address).
    - **Template overrides & array binding:** `/Views/Emails/{0}.cshtml` is checked before built-in `/App_Plugins/Merchello/Views/Emails/{0}.cshtml` by default, so placing a matching `.cshtml` file in `/Views/Emails/` overrides the built-in template automatically. Explicitly configuring `TemplateViewLocations` or `RetryDelaysSeconds` in `appsettings.json` cleanly replaces the C# defaults rather than appending to them.
    - **Logos & footer address:** Relative `/media/...` store logos are automatically resolved to absolute URLs using your Store `WebsiteUrl`, and `MjmlHelper.Footer()` renders `AddressOne`, `AddressTwo`, `TownCity`, `PostalCode`, and `Country` from your Store `Address`.

## Backoffice API

Requires an authenticated Umbraco backoffice session with **Merchello** section access (`MerchelloAuthorizationPolicies.SectionAccessMerchello`). Source: [EmailConfigurationApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailConfigurationApiController.cs), [EmailMetadataApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailMetadataApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/emails` | List configurations (paginated, filterable by `topic`, `category`, `enabled`, `searchTerm`) |
| `GET` | `/umbraco/api/v1/emails/{id}` | Get configuration detail |
| `POST` | `/umbraco/api/v1/emails` | Create configuration |
| `PUT` | `/umbraco/api/v1/emails/{id}` | Update configuration |
| `DELETE` | `/umbraco/api/v1/emails/{id}` | Delete configuration |
| `POST` | `/umbraco/api/v1/emails/{id}/toggle` | Toggle enabled state |
| `GET` | `/umbraco/api/v1/emails/{id}/preview` | Preview rendered email using sample notification |
| `POST` | `/umbraco/api/v1/emails/{id}/test` | Send test email (`[TEST]` subject prefix) |
| `GET` | `/umbraco/api/v1/emails/topics` | List topics with available tokens |
| `GET` | `/umbraco/api/v1/emails/topics/categories` | Topics grouped by category |
| `GET` | `/umbraco/api/v1/emails/topics/{topic}/tokens` | Available tokens for a topic |
| `GET` | `/umbraco/api/v1/emails/topics/{topic}/attachments` | Attachments compatible with a topic |
| `GET` | `/umbraco/api/v1/emails/templates` | Discover available `.cshtml` templates |
| `GET` | `/umbraco/api/v1/emails/templates/exists?path=...` | Check whether a template resolves |
| `GET` | `/umbraco/api/v1/emails/attachments` | List all registered attachment aliases |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Abandoned Cart Recovery](../checkout/abandoned-cart.md)
- [PDF Generation](../advanced/pdf-generation.md)
- [Internal Email & Digital Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/digital-email-actions-feeds.md)
