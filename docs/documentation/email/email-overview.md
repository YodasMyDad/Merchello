---
description: How Merchello renders Razor/MJML transactional emails securely in an isolated DefaultHttpContext, resolves tokens and PDF/CSV attachments, and retries queued deliveries.
---

# Email System

Merchello's transactional email pipeline connects internal [notifications](../notifications/notification-system.md) to Razor/MJML templates and a database-backed delivery queue with automatic retries.

!!! tip "Visual workflow orchestration with Umbraco Automate"
    Use Merchello Emails for transactional customer notifications (Order Confirmation, Shipping Updates, Abandoned Cart). Pair with [`Umbraco.Community.Merchello.Automate`](../automation/index.md) for multi-step conditional logic, human approvals, dynamic single-use coupons, or scheduled digests.

## Pipeline

```text
Notification -> EmailNotificationHandler (priority 2100; 46 notifications)
  -> Resolve enabled configs for topic -> Validate tokens/addresses & render Razor/MJML & attachments
  -> Queue OutboundDelivery (Pending) -> Bounded inline dispatch (5s budget via Umbraco IEmailSender)
  -> Fallback / retries via OutboundDeliveryJob
```

- Multiple email configurations can subscribe to one topic (e.g., customer receipt + warehouse alert).
- [`EmailNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Handlers/EmailNotificationHandler.cs#L194) catches and logs all errors without rethrowing so email failures never break the triggering operation.
- Priority **2100** runs after business logic (`1000`), timeline logging (`2000`), and upsell email enrichment (`2050`), and before outbound webhooks (`2200`). See [Notification System](../notifications/notification-system.md).

## Email Configurations & Tokens

Manage configurations under **Merchello > Emails**:

| Field | Description |
| --- | --- |
| `Name` / `Topic` / `Enabled` | Display name, triggering topic, toggle without deleting |
| `TemplatePath` | Relative `.cshtml` path (e.g., `OrderConfirmation.cshtml`) |
| `ToExpression` / `CcExpression` / `BccExpression` | `,` or `;` delimited addresses supporting `{{token}}` and `{{token | fallback}}` |
| `ReplyToExpression` | Optional Reply-To (falls back to Backoffice `DefaultReplyToAddress` under **Merchello > Store Settings > Email**) |
| `FromExpression` | Optional sender (precedence: `FromExpression` → Backoffice `DefaultFromAddress` + `DefaultFromName` → `Store.Email` → `null` / Umbraco SMTP `From`) |
| `SubjectExpression` | Subject line with `{{token}}` and `{{token | fallback}}` |
| `UseCustomCopy` | Toggle no-code Backoffice copy customization (`false` = render `.cshtml` Razor template; `true` = render sanitized Backoffice copy through store theme MJML) |
| `HeadingExpression` / `BodyContent` / `CtaLabelExpression` / `CtaUrlExpression` / `FooterCopyExpression` / `IncludeOrderSummary` | Editable no-code email copy fields with `{{token}}` resolution, strict HTML allowlist sanitization, optional primary CTA button, and automatic Order/Shipment/AbandonedCart/Return summary blocks |
| `AttachmentAliases` | Attachment aliases to include (e.g., `["invoice-saved-pdf"]`) |

`IEmailTokenResolver` resolves `{{path.to.property}}` (depth up to 4, e.g., `{{shipment.order.invoice.billingAddress.email}}`) and `{{path | fallback}}` against the triggering notification and `EmailStoreContext` (`store.*`):

```text
# invoice.created (InvoiceSavedNotification — once per checkout/invoice)
Subject: "Order #{{invoice.invoiceNumber}} Confirmed"   To: "{{invoice.billingAddress.email}}"

# order.created (OrderCreatedNotification — once per warehouse fulfilment order)
Subject: "Order #{{order.invoice.invoiceNumber}} Confirmed"   To: "{{order.invoice.billingAddress.email}}"

# Fallback syntax
Subject: "PO {{invoice.purchaseOrder | N/A}} — Invoice #{{invoice.invoiceNumber}}"
```

!!! tip "Choosing `invoice.created` vs `order.created`"
    Multi-warehouse checkouts create **one `Invoice`** and **one `Order` per warehouse**. Use `invoice.created` for single-email customer confirmations or `order.created` for per-warehouse fulfilment alerts.

## Email Topics (51 Across 13 Categories)

Registered in [`IEmailTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/EmailTopicRegistry.cs) across **46** handled notifications with constants in [`Constants.EmailTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L303) (always reference constants rather than raw strings):

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.status_changed`, `order.custom_status_changed` *(from `OrderCustomStatusChangedNotification`)*, `order.cancelled` *(from `InvoiceCancelledNotification`)*, `draft_order.payment_link` *(from `DraftOrderLinkSentNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification` & `PaymentCapturedNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted`, `invoice.reminder` *(from `InvoiceReminderJob`)*, `invoice.overdue` *(from `InvoiceReminderJob`)* |
| **Payments** | `payment.created`, `payment.failed` *(from `PaymentFailedNotification`)*, `payment.refunded` |
| **Shipping** | `shipment.created`, `shipment.preparing` *(from `ShipmentCreatedNotification` when `Preparing`)*, `shipment.updated`, `shipment.shipped`, `shipment.delivered`, `shipment.cancelled` *(status-routed from `ShipmentStatusChangedNotification`)* |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.password_reset`, `customer.marketing_confirmation` *(optional GDPR double opt-in via `CustomerMarketingConfirmationRequestedNotification`)* |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Inventory** | `inventory.low_stock` |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.supplier_order` *(Supplier Direct)* |
| **Gift Cards** | `gift_card.delivered` *(from `GiftCardActivatedNotification`)*, `gift_card.expiring` *(from `GiftCardExpiringNotification`)* |
| **Reviews** | `review.request`, `review.reminder` *(from `ReviewInvitationEmailNotification`)* |
| **Returns** | `return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.cancelled` |
| **Subscriptions** | `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended` |

## No-Code Email Copy &amp; Store Branding

Non-developer merchants can customize transactional email copy and branding directly in Backoffice without touching `.cshtml` files:

- **Store-wide Email Branding (**Merchello > Store Settings > Email**):** Configure **Header Logo** (falls back to Store Logo), **Email Header Background Colour**, **Logo Max Width** (`40–400 px`), **Default Footer Copy**, and up to 10 **Social Links** alongside the Email Theme colours/font. These branding settings apply automatically to *both* no-code custom copy emails and all 37 built-in MJML Razor templates (via `@Html.Mjml().Header()` and `@Html.Mjml().Footer()`).
- **Per-Email Content &amp; Preview (**Merchello > Emails > [Email] > Content &amp; Preview**):** Toggle **Use Custom No-Code Copy** on to edit **Subject**, **Heading**, **Body Content** (formatting toolbar + clickable `{{token}}` cursor insertion + one-click **Load Starter Copy**), **Include Dynamic Order / Activity Summary**, **Call-to-Action Label &amp; URL**, and **Per-Email Footer Copy** alongside a debounced Desktop/Mobile sandboxed **Live Preview**.
- **Seamless Host Override Coexistence:** Leaving **Use Custom No-Code Copy** off keeps rendering built-in or host `/Views/Emails/*.cshtml` overrides with zero changes; when a host override exists, Backoffice shows an advisory notice before switching.
- **Security &amp; Sanitization:** `IEmailContentSanitizer` strips scripts, event handlers, `<mj-*>` injection tags, and unsafe URL schemes (allowing only `http://`, `https://`, and `mailto:` in links), HTML-encodes resolved customer/order tokens, and compiles via `IMjmlCompiler` (failing closed on compilation errors).

## Built-In MJML Templates & Rendering

Merchello ships **37 compiled, responsive MJML `.cshtml` templates** in the NuGet RCL (`src/Merchello/App_Plugins/Merchello/Views/Emails/`), covering orders, payments (including `PaymentFailed.cshtml`), refunds, returns, subscriptions (`SubscriptionCreated` through `SubscriptionEnded`), invoice reminders/overdue, shipments (preparing/shipped/delivered/cancelled), customer welcome, password reset, marketing double opt-in confirmation (`CustomerMarketingConfirmation.cshtml`), product review requests, digital delivery, supplier orders, low-stock alerts, and all 3 abandoned-cart stages.

- **One-click Starter Emails:** **Merchello > Emails → Create Starter Emails** (`POST /umbraco/api/v1/emails/starter-configs`) idempotently creates **disabled-by-default** configs for all 36 starter presets (existing topics skipped).
- **Discovery & Host Overrides:** `IEmailTemplateDiscoveryService` merges RCL views (`BuiltIn`) with host `/Views/Emails/` (recursive, excluding `_*.cshtml` partials and `Shared/`). Default [`EmailSettings.TemplateViewLocations`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailSettings.cs#L12) searches `/Views/Emails/{0}.cshtml` first (`SiteOverride` / `SiteCustom`), then `/App_Plugins/Merchello/Views/Emails/{0}.cshtml`. Templates expose `ModelTypeName` and `CompatibleTopics` so the picker warns on mismatches.
- **Razor + MJML & Preview:** Strongly typed to `EmailModel<TNotification>` and compiled by [`IMjmlCompiler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/MjmlCompiler.cs). Mix `@Html.Mjml()` helpers (`Merchello.Email.Extensions`: `Header`, `Footer(store, unsubscribeUrl)`, `Button`, `OrderSummary`, `LineItemsTable`, `AbandonedCartItems`, `UpsellSuggestions`) with raw MJML. Relative `/media/...` store logos resolve against Store `WebsiteUrl`, and `Footer()` renders Store `Address` (`AddressOne`, `AddressTwo`, `TownCity`, `PostalCode`, `Country`). Preview unsaved drafts via `POST /umbraco/api/v1/emails/preview-draft` (`ISampleNotificationFactory`) and theme colors/fonts under **Merchello > Store Settings > Email**.

!!! note "Path containment & isolated rendering"
    [`EmailRazorViewRenderer`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Email/Services/EmailRazorViewRenderer.cs) enforces strict `.cshtml` containment inside `TemplateViewLocations` (blocking `..`/`.` traversal, backslashes, and drive prefixes), renders in an **isolated `DefaultHttpContext`** with a no-op in-memory `TempData` provider so live `RouteData`/`TempData`/cookies are untouched, and **fails closed** on MJML errors so raw `<mjml>` markup is never sent.

## Attachments

Auto-discovered `IEmailAttachment<TNotification>` implementations via [`ExtensionManager`](../extending/extension-manager.md):

| Alias | Notification | Output |
| --- | --- | --- |
| `invoice-saved-pdf` | `InvoiceSavedNotification` | `Invoice-{number}.pdf` |
| `order-invoice-pdf` | `OrderCreatedNotification` | `Order-{number}.pdf` |
| `order-line-items-csv` | `OrderCreatedNotification` | `Order-{number}-Items.csv` |

Defaults: **10 MB** per attachment (`MaxAttachmentSizeBytes`), **25 MB** total per email (`MaxTotalAttachmentSizeBytes`); oversized attachments are logged and skipped without failing delivery. Files are persisted to `AttachmentStoragePath` (`App_Data/Email_Attachments`) at queue time, deleted on completion/permanent failure, and orphaned folders are purged every 6h by `EmailAttachmentCleanupJob` after `AttachmentRetentionHours` (`72`).

## Delivery Queue, Retries & Configuration

Email and [webhooks](../webhooks/webhooks-overview.md) share [`OutboundDelivery`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Models/OutboundDelivery.cs) (`DeliveryType`: `Webhook = 0`, `Email = 1`) and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs):

- **Queue-time validation:** `EmailService.QueueDeliveryAsync` resolves tokens, validates all addresses (failing fast on unresolved `{{tokens}}` or malformed addresses, incrementing `TotalFailed`), renders MJML, and generates attachments at queue time.
- **Inline dispatch & retries:** `EmailNotificationHandler` attempts `TryDeliverInlineAsync` within a 5s budget; transient failures retry via `OutboundDeliveryJob` in batches of 50 using `RetryDelaysSeconds` (`[60, 300, 900]`) up to `MaxRetries` (`3`) and recover stale `Sending` rows older than 10 minutes.
- **Statuses & cleanup:** `Pending`, `Sending`, `Succeeded`, `Failed`, `Retrying`, `Abandoned`. Non-active rows (`Succeeded`/`Failed`/`Abandoned`) are purged after `DeliveryRetentionDays` (`30`).
- **Sensitive body redaction:** `OutboundDelivery.EmailBody` is encrypted at rest while queued and redacted after delivery completes for token-bearing topics (`customer.password_reset`, `customer.marketing_confirmation`, `digital.delivered`, abandoned-cart recovery, gift-card delivery, draft-order payment links, and review invitations) so signed tokens cannot be persisted or replayed via manual retry.
- **Diagnostics:** View rendered HTML, headers, errors, and manual retries in **Merchello > Emails > Deliveries**; check live Umbraco SMTP/pickup-directory readiness via `GET /umbraco/api/v1/emails/smtp-status`.

**Settings split:** Sender addresses/name and MJML theme live in **Merchello > Store Settings > Email**. Infrastructure settings bind from `Merchello:Email` (`EmailSettings`: `TemplateViewLocations`, `MaxRetries`, `RetryDelaysSeconds`, `DeliveryRetentionDays`, `MaxAttachmentSizeBytes`, `MaxTotalAttachmentSizeBytes`, `AttachmentStoragePath`, `AttachmentRetentionHours`; configured arrays replace defaults rather than appending). See [Configuration Reference](../getting-started/configuration-reference.md).

## Backoffice API

Requires `MerchelloAuthorizationPolicies.SectionAccessMerchello`. Source: [EmailConfigurationApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailConfigurationApiController.cs), [EmailMetadataApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailMetadataApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` / `POST` | `/umbraco/api/v1/emails` | List configs (`topic`, `category`, `enabled`, `searchTerm`) / create config |
| `GET` / `PUT` / `DELETE` | `/umbraco/api/v1/emails/{id}` | Get, update, or delete configuration |
| `POST` | `/umbraco/api/v1/emails/{id}/toggle` | Toggle enabled state |
| `GET` / `POST` | `/umbraco/api/v1/emails/{id}/preview`, `/preview-draft` | Preview saved config or unsaved draft with sample data |
| `POST` | `/umbraco/api/v1/emails/{id}/test` | Send test email (`[TEST]` subject prefix) |
| `GET` | `/umbraco/api/v1/emails/deliveries`, `/{id}/deliveries`, `/deliveries/{deliveryId}` | List deliveries (`configurationId`, `topic`, `status`, `statuses`) or inspect body/headers/error |
| `POST` | `/umbraco/api/v1/emails/deliveries/{deliveryId}/retry` | Retry failed/abandoned delivery (blocked for redacted bodies) |
| `GET` / `POST` | `/umbraco/api/v1/emails/smtp-status`, `/starter-configs` | Check SMTP status / idempotently create 23 disabled starter configs |
| `GET` | `/umbraco/api/v1/emails/topics`, `/topics/categories`, `/topics/{topic}/tokens`, `/topics/{topic}/attachments`, `/topics/{topic}/starter-copy` | Topic catalog, tokens, compatible attachments, and suggested starter copy |
| `GET` | `/umbraco/api/v1/emails/templates`, `/templates/exists?path=...`, `/attachments` | Discover `.cshtml` templates (`source`, `isHostOverride`, `modelTypeName`, `compatibleTopics`) and attachment aliases |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Abandoned Cart Recovery](../checkout/abandoned-cart.md)
- [Custom Statuses & PDF Documents](../orders/custom-statuses-and-documents.md)
- [Internal Email & Digital Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/digital-email-and-actions.md)
