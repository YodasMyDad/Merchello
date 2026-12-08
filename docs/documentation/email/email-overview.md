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
  -> Resolve enabled configs for topic -> Validate tokens/addresses & render Razor/MJML & attachments
  -> Queue OutboundDelivery (Pending) -> Bounded inline dispatch (5s budget via Umbraco IEmailSender)
  -> Fallback / retries via OutboundDeliveryJob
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
| `ToExpression` | Recipient address(es), supports `{{token}}` and `{{token | fallback}}` syntax (`,` or `;` delimited) |
| `CcExpression` / `BccExpression` | Optional CC / BCC expressions |
| `ReplyToExpression` | Optional Reply-To expression (falls back to Backoffice `DefaultReplyToAddress` under **Merchello > Settings > Email**) |
| `FromExpression` | Optional sender expression (falls back to Backoffice `DefaultFromAddress` formatted with `DefaultFromName`, then `Store.Email`, then `null` so Umbraco's SMTP `From` setting applies) |
| `SubjectExpression` | Subject line with `{{token}}` and `{{token | fallback}}` syntax |
| `AttachmentAliases` | Attachment aliases to include (e.g., `["invoice-saved-pdf"]`) |
| `Enabled` | Toggle delivery without deleting |

`IEmailTokenResolver` resolves `{{path.to.property}}` (up to depth 4, e.g., `{{shipment.order.invoice.billingAddress.email}}`) and optional `{{path.to.property | fallback}}` expressions against the triggering notification and `EmailStoreContext` (`store.*`):

```text
# Topic: invoice.created (InvoiceSavedNotification — fires once per checkout/invoice)
Subject: "Order #{{invoice.invoiceNumber}} Confirmed"
To: "{{invoice.billingAddress.email}}"

# Topic: order.created (OrderCreatedNotification — fires per fulfillment warehouse order)
Subject: "Order #{{order.invoice.invoiceNumber}} Confirmed"
To: "{{order.invoice.billingAddress.email}}"

# Fallback example
Subject: "PO {{invoice.purchaseOrder | N/A}} — Invoice #{{invoice.invoiceNumber}}"
```

!!! tip "Choosing `invoice.created` vs `order.created` for customer order confirmations"
    Multi-warehouse checkouts create **one `Invoice`** and **one `Order` per warehouse**. Subscribe customer receipts to `order.created` (or `invoice.created` for single-email multi-warehouse receipts) depending on whether you want per-warehouse or per-checkout confirmations.

## Email Topics (30 Across 9 Categories)

Registered in [`IEmailTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/EmailTopicRegistry.cs) with constants in [`Constants.EmailTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L303). Always reference `Constants.EmailTopics` rather than raw strings.

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.status_changed`, `order.cancelled` *(from `InvoiceCancelledNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification` & `PaymentCapturedNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted`, `invoice.reminder` *(from `InvoiceReminderJob`)*, `invoice.overdue` *(from `InvoiceReminderJob`)* |
| **Payments** | `payment.created`, `payment.failed` *(from `PaymentFailedNotification`)*, `payment.refunded` |
| **Shipping** | `shipment.created`, `shipment.preparing` *(from `ShipmentCreatedNotification` when status is `Preparing`)*, `shipment.updated`, `shipment.shipped`, `shipment.delivered`, `shipment.cancelled` *(status-routed from `ShipmentStatusChangedNotification`)* |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.password_reset` |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Inventory** | `inventory.low_stock` |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.supplier_order` *(Supplier Direct)* |

## Built-In MJML Templates & Starter Setup

Merchello ships **20 compiled, responsive MJML `.cshtml` templates** directly inside the `Umbraco.Community.Merchello` NuGet Razor Class Library (`src/Merchello/App_Plugins/Merchello/Views/Emails/`), covering orders, payments (including `PaymentFailed.cshtml`), refunds, invoice reminders/overdue, shipments (preparing/shipped/delivered/cancelled), customer welcome & password reset, digital delivery, supplier orders, low-stock alerts, and all 3 abandoned-cart stages.

- **One-click Starter Emails:** In **Merchello > Emails**, click **Create Starter Emails** (`POST /umbraco/api/v1/emails/starter-configs`) to idempotently create pre-configured, **disabled-by-default** email rules mapped to all 20 built-in templates so merchants can preview, customize, and enable them safely (existing topics are skipped).
- **Template Discovery & Host Overrides:** `IEmailTemplateDiscoveryService` merges compiled RCL views (`BuiltIn`) with physical host views under `/Views/Emails/` (scanned recursively, excluding `_*.cshtml` partials and `Shared/`). Drop a file with the same name in `/Views/Emails/` to override any built-in template (`SiteOverride`) or add new templates (`SiteCustom`). Each template exposes its declared `ModelTypeName` and `CompatibleTopics` so the Backoffice template picker highlights compatible templates and warns on model mismatches.
- **Draft Preview & Live Theme:** Use **Preview** in the Email Editor (`POST /umbraco/api/v1/emails/preview-draft`) to render unsaved edits with realistic sample data from `ISampleNotificationFactory`. Customize colors and fonts with live preview under **Merchello > Settings > Email**.

Templates are Razor (`.cshtml`) views strongly typed to `EmailModel<TNotification>` whose output is compiled to responsive HTML by [`IMjmlCompiler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/MjmlCompiler.cs). Mix `@Html.Mjml()` helpers (`Merchello.Email.Extensions` — including `Header`, `Footer(store, unsubscribeUrl)`, `Button`, `OrderSummary`, `LineItemsTable`, `AbandonedCartItems`, and `UpsellSuggestions`) with raw MJML elements.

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

- **Queue-time validation & rendering:** `EmailService.QueueDeliveryAsync` resolves tokens, validates recipient/CC/BCC/From/Reply-To addresses (failing fast with clear diagnostics on unresolved `{{tokens}}` or malformed addresses and incrementing `TotalFailed`), renders the MJML template, and generates attachments when queueing.
- **Immediate inline dispatch + retries:** `EmailNotificationHandler` attempts immediate delivery (`TryDeliverInlineAsync`) within a bounded timeout budget so transactional emails arrive within seconds. Timeouts or transient SMTP failures stay in the queue for `OutboundDeliveryJob`, which retries batches of 50 via `RetryDelaysSeconds` (`[60, 300, 900]`) up to `MaxRetries` (default `3`) and automatically recovers stale `Sending` rows older than 10 minutes.
- **Sensitive body redaction:** After `customer.password_reset` or `digital.delivered` deliveries complete, `OutboundDelivery.EmailBody` is redacted at rest so reset/download tokens are never persisted long-term (and cannot be replayed via manual retry).
- **Delivery logs, manual retry & SMTP diagnostics:** Inspect delivery history per configuration or globally in **Merchello > Emails > Deliveries** (view rendered HTML, headers, and error messages, and retry failed deliveries). **Merchello > Emails** and **Merchello > Settings > Email** also surface live Umbraco SMTP / pickup-directory readiness via `GET /umbraco/api/v1/emails/smtp-status`.
- **Statuses:** `Pending`, `Sending`, `Succeeded`, `Failed`, `Retrying`, `Abandoned`.
- **Cleanup:** `OutboundDeliveryJob` deletes non-active email delivery rows (`Succeeded`/`Failed`/`Abandoned`) older than `DeliveryRetentionDays` (default `30`).

## Configuration

Sender details (`DefaultFromAddress`, `DefaultFromName`, `DefaultReplyToAddress`) and MJML theme colors/font are configured in **Merchello > Settings > Email**. Infrastructure delivery settings bind from `Merchello:Email` (`EmailSettings`) in `appsettings.json`:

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
| `POST` | `/umbraco/api/v1/emails/preview-draft` | Preview unsaved draft configuration edits with sample data |
| `POST` | `/umbraco/api/v1/emails/{id}/test` | Send test email (`[TEST]` subject prefix) |
| `GET` | `/umbraco/api/v1/emails/deliveries` | List email deliveries (filterable by `configurationId`, `topic`, `status`, `statuses`) |
| `GET` | `/umbraco/api/v1/emails/{id}/deliveries` | List deliveries for a specific email configuration |
| `GET` | `/umbraco/api/v1/emails/deliveries/{deliveryId}` | Get delivery detail including rendered body, headers, and error message |
| `POST` | `/umbraco/api/v1/emails/deliveries/{deliveryId}/retry` | Manually retry a failed/abandoned delivery (blocked for redacted bodies) |
| `GET` | `/umbraco/api/v1/emails/smtp-status` | Check Umbraco SMTP / pickup-directory configuration status |
| `POST` | `/umbraco/api/v1/emails/starter-configs` | Idempotently create disabled starter email configurations for all 20 built-in templates |
| `GET` | `/umbraco/api/v1/emails/topics` | List topics with available tokens |
| `GET` | `/umbraco/api/v1/emails/topics/categories` | Topics grouped by category |
| `GET` | `/umbraco/api/v1/emails/topics/{topic}/tokens` | Available tokens for a topic |
| `GET` | `/umbraco/api/v1/emails/topics/{topic}/attachments` | Attachments compatible with a topic |
| `GET` | `/umbraco/api/v1/emails/templates` | Discover available `.cshtml` templates with `source`, `isHostOverride`, `modelTypeName`, and `compatibleTopics` |
| `GET` | `/umbraco/api/v1/emails/templates/exists?path=...` | Check whether a template resolves |
| `GET` | `/umbraco/api/v1/emails/attachments` | List all registered attachment aliases |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Abandoned Cart Recovery](../checkout/abandoned-cart.md)
- [PDF Generation](../advanced/pdf-generation.md)
- [Internal Email & Digital Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/digital-email-actions-feeds.md)
