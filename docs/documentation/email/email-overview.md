---
description: How Merchello renders Razor/MJML transactional emails securely in an isolated DefaultHttpContext, resolves tokens and PDF/CSV attachments, and retries queued deliveries.
---

# Email System

Merchello's transactional email pipeline connects internal [notifications](../notifications/notification-system.md) to Razor/MJML templates and a database-backed delivery queue with automatic retries.

!!! tip "Visual workflow orchestration with Umbraco Automate"
    Use Merchello Emails for transactional customer notifications (Order Confirmation, Shipping Updates, Abandoned Cart). Pair with [`Umbraco.Community.Merchello.Automate`](../automation/index.md) for multi-step conditional logic, human approvals, dynamic single-use coupons, or scheduled digests.

## Pipeline

```text
Notification -> EmailNotificationHandler (priority 2100; 49 notifications)
  -> Resolve enabled configs for topic -> Validate tokens/addresses & render Razor/MJML & attachments
  -> Queue OutboundDelivery (Pending) -> Inline dispatch after the event (at most 5s per request, via Umbraco IEmailSender / MerchelloHeaderAwareEmailSender)
  -> Fallback / retries via OutboundDeliveryJob
```

- Multiple email configurations can subscribe to one topic (e.g., customer receipt + warehouse alert).
- [`EmailNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Handlers/EmailNotificationHandler.cs) catches and logs all errors without rethrowing so email failures never break the triggering operation.
- Priority **2100** runs after business logic (`1000`), timeline logging (`2000`), and upsell email enrichment (`2050`), and before outbound webhooks (`2200`). See [Notification System](../notifications/notification-system.md).
- **Custom SMTP headers (`MerchelloHeaderAwareEmailSender`):** Merchello decorates Umbraco's `IEmailSender` with [`MerchelloHeaderAwareEmailSender`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Email/Services/MerchelloHeaderAwareEmailSender.cs) so emails carrying ambient headers via `MerchelloEmailHeadersContext` (such as RFC 8058 `List-Unsubscribe` and `List-Unsubscribe-Post` on abandoned-cart recovery emails) emit those headers directly on the outbound `MimeMessage` for both network SMTP and pickup-directory delivery. When no custom headers are present (or a custom non-SMTP `IEmailSender` is configured), it delegates transparently to the inner `IEmailSender`.

## Email Configurations & Tokens

Manage configurations under **Merchello → Configuration → Emails**:

| Field | Description |
| --- | --- |
| `Name` / `Topic` / `Enabled` | Display name, triggering topic, toggle without deleting |
| `TemplatePath` | Relative `.cshtml` path (e.g., `OrderConfirmation.cshtml`) |
| `ToExpression` / `CcExpression` / `BccExpression` | `,` or `;` delimited addresses supporting `{{token}}` and `{{token | fallback}}` |
| `ReplyToExpression` | Optional Reply-To (falls back to Backoffice `DefaultReplyToAddress` under **Merchello → Configuration → Store Settings → Email Branding**) |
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

## Email Topics (55 Across 13 Categories)

Registered in [`IEmailTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/EmailTopicRegistry.cs) across **48** handled notifications with constants in [`Constants.EmailTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs) (always reference constants rather than raw strings):

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.status_changed`, `order.custom_status_changed` *(from `OrderCustomStatusChangedNotification`)*, `order.cancelled` *(from `InvoiceCancelledNotification`)*, `draft_order.payment_link` *(from `DraftOrderLinkSentNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification`, `PaymentCapturedNotification` & `InvoicePaidByEditNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted`, `invoice.reminder` *(from `InvoiceReminderJob`)*, `invoice.overdue` *(from `InvoiceReminderJob`)* |
| **Payments** | `payment.created`, `payment.failed` *(from `PaymentFailedNotification`)*, `payment.refunded` |
| **Shipping** | `shipment.created`, `shipment.preparing` *(from `ShipmentCreatedNotification` when `Preparing`)*, `shipment.updated`, `shipment.shipped`, `shipment.delivered`, `shipment.ready_for_pickup`, `shipment.picked_up`, `shipment.cancelled` *(status-routed from `ShipmentStatusChangedNotification`)* |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.password_reset`, `customer.marketing_confirmation` *(optional GDPR double opt-in via `CustomerMarketingConfirmationRequestedNotification`)*, `customer.account_activation` *(migrated/unlinked account activation invite via `CustomerAccountActivationRequestedNotification`)* |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Inventory** | `inventory.low_stock`, `inventory.back_in_stock` *(waitlist restock alert via `BackInStockNotification`)* |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.supplier_order` *(Supplier Direct)* |
| **Gift Cards** | `gift_card.delivered` *(from `GiftCardActivatedNotification`)*, `gift_card.expiring` *(from `GiftCardExpiringNotification`)* |
| **Reviews** | `review.request`, `review.reminder` *(from `ReviewInvitationEmailNotification`)* |
| **Returns** | `return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed` |
| **Subscriptions** | `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended` |

### Order status changes that do not send `order.status_changed`

`order.status_changed` is sent when staff, the API, or a fulfilment provider sets the status of an order. It is **not** sent when the status only follows from something else, even though the change is announced to webhooks, automations, and the timeline:

| What happened | Email the customer gets instead |
| --- | --- |
| A shipment was created, updated, cancelled, or deleted | `shipment.created` when the shipment is made (also for shipments a fulfilment provider reports), then `shipment.shipped`, `shipment.delivered`, or `shipment.cancelled` when its status changes |
| The order was sent to the fulfilment provider, or the provider did not accept it | None |
| An unpaid checkout expired, or was replaced because the shopper changed something or tried again | None, and no `order.cancelled` either |
| An imported order was updated by a new import | `digital.delivered`, if a paid order was on hold and has digital items |

An email is sent only if you have an enabled email for its topic. A shipment that is already on its way when it is recorded, such as one a fulfilment provider reports, sends `shipment.created` and `shipment.shipped` at once, so enable only one of them if you do not want two emails. A fulfilment provider's shipment sends no email when it is already delivered by the time it is first reported, when the order was sent by an earlier version that did not record its shipments, or when the provider cancels it ([details](../fulfilment/shipbob.md#shipment-emails)). There is one exception to this table: when one of these changes ends a hold, `order.status_changed` is sent for shipments and for orders sent to the provider.

In code, these changes have `OrderStatusChangedNotification.SuppressCustomerMessages` set. `ShipmentCreatedNotification` and `ShipmentStatusChangedNotification` have the same property. Check it in your own handlers before you message a customer.

## No-Code Email Copy & Store Branding

Non-developer merchants can customize transactional email copy and branding directly in Backoffice without touching `.cshtml` files:

- **Store-wide Email Branding (Merchello → Configuration → Store Settings → Email Branding):** Configure **Header Logo** (falls back to Store Logo), **Email Header Background Colour**, **Logo Max Width** (`150` px default, `40–400` px), **Default Footer Copy**, and up to 10 **Social Links** alongside the Email Theme colours/font. These branding settings apply automatically to *both* no-code custom copy emails and all 39 built-in MJML Razor templates (via `@Html.Mjml().Header()` and `@Html.Mjml().Footer()`).
- **Per-Email Content & Preview (Merchello → Configuration → Emails → [Email] → Content & Preview):** Toggle **Use Custom No-Code Copy** on to edit **Subject**, **Heading**, **Body Content** (formatting toolbar + clickable `{{token}}` cursor insertion + one-click **Load Starter Copy**), **Include Dynamic Order / Activity Summary**, **Call-to-Action Label & URL**, and **Per-Email Footer Copy** alongside a debounced Desktop/Mobile sandboxed **Live Preview**.
- **Seamless Host Override Coexistence:** Leaving **Use Custom No-Code Copy** off keeps rendering built-in or host `/Views/Emails/*.cshtml` overrides with zero changes; when a host override exists, Backoffice shows an advisory notice before switching.
- **Security & Sanitization:** `IEmailContentSanitizer` strips scripts, event handlers, `<mj-*>` injection tags, and unsafe URL schemes (allowing only `http://`, `https://`, and `mailto:` in links), HTML-encodes resolved customer/order tokens, and compiles via `IMjmlCompiler` (failing closed on compilation errors).

## Built-In MJML Templates & Rendering

Merchello ships **39 selectable, responsive MJML `.cshtml` templates** in the NuGet RCL (`src/Merchello/App_Plugins/Merchello/Views/Emails/`), covering orders, payments (including `PaymentFailed.cshtml`), refunds, returns, subscriptions (`SubscriptionCreated` through `SubscriptionEnded`), invoice reminders/overdue, shipments (preparing/shipped/delivered/ready-for-pickup/picked-up/cancelled), customer welcome, password reset, marketing double opt-in confirmation (`CustomerMarketingConfirmation.cshtml`), migrated customer account activation (`CustomerAccountActivation.cshtml`), product review requests, digital delivery, supplier orders, low-stock alerts, back-in-stock waitlist alerts (`BackInStock.cshtml`), and all 3 abandoned-cart stages.

- **One-click Starter Emails:** **Merchello → Configuration → Emails → Create Starter Emails** (`POST /umbraco/api/v1/emails/starter-configs`) idempotently creates **disabled-by-default** configs for all **40** starter presets (`ReviewRequest.cshtml` is shared by `review.request` and `review.reminder`; existing topics are skipped).
- **Discovery & Host Overrides:** `IEmailTemplateDiscoveryService` merges RCL views (`BuiltIn`) with host `/Views/Emails/` (recursive, excluding `_*.cshtml` partials and `Shared/`). Default [`EmailSettings.TemplateViewLocations`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/EmailSettings.cs) searches `/Views/Emails/{0}.cshtml` first (`SiteOverride` / `SiteCustom`), then `/App_Plugins/Merchello/Views/Emails/{0}.cshtml`. Templates expose `ModelTypeName` and `CompatibleTopics` so the picker warns on mismatches.
- **Razor + MJML & Preview:** Strongly typed to `EmailModel<TNotification>` and compiled by [`IMjmlCompiler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Services/MjmlCompiler.cs). Mix `@Html.Mjml()` helpers (`Merchello.Email.Extensions`: `Header`, `Footer(store, unsubscribeUrl)`, `Button`, `OrderSummary`, `InvoiceLineItemsTable`, `LineItemsTable`, `AbandonedCartItems`, `UpsellSuggestions`) with raw MJML. Use `InvoiceLineItemsTable(items, invoice)` for the lines of an order or shipment: it shows each price the way the invoice totals do, also when the invoice holds prices with and without tax. `LineItemsTable` shows the prices as they are stored. In a template about a subscription, show `sub.GetRenewalTotal()` (`Merchello.Core.Subscriptions.Extensions`), which is what a renewal charges with quantity and delivery; `Amount` is the price of one unit. Relative `/media/...` store logos resolve against Store `WebsiteUrl`, and `Footer()` renders Store `Address` (`AddressOne`, `AddressTwo`, `TownCity`, `PostalCode`, `Country`). Preview unsaved drafts via `POST /umbraco/api/v1/emails/preview-draft` (`ISampleNotificationFactory`) and configure theme colors/fonts under **Merchello → Configuration → Store Settings → Email Branding**.

!!! warning "Code directly after a word is printed, not run"
    Razor takes `word@word` for an email address. `contact us@if (…) { … }` therefore reaches the customer as text. Put the code in `@{ … }`, or a value in `@( … )`:

    ```cshtml
    contact us@{ if (!string.IsNullOrEmpty(Model.Store.Email)) { <text> at @Model.Store.Email</text> } }.
    Order@(Model.Notification.Invoice.InvoiceNumber)
    ```

    The templates that Merchello shipped before this was fixed have this fault. If you copied one to `/Views/Emails/`, search your copies for `[a-z]@if` and make the same change.

!!! note "Path containment & isolated rendering"
    [`EmailRazorViewRenderer`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Email/Services/EmailRazorViewRenderer.cs) enforces strict `.cshtml` containment inside `TemplateViewLocations` (blocking `..`/`.` traversal, backslashes, and drive prefixes), renders in an **isolated `DefaultHttpContext`** with a no-op in-memory `TempData` provider so live `RouteData`/`TempData`/cookies are untouched, and **fails closed** on MJML errors so raw `<mjml>` markup is never sent.

## Attachments

Auto-discovered `IEmailAttachment<TNotification>` implementations via [`ExtensionManager`](../extending/extension-manager.md):

| Alias | Notification | Output |
| --- | --- | --- |
| `invoice-saved-pdf` | `InvoiceSavedNotification` | `Invoice-{number}.pdf` |
| `order-invoice-pdf` | `OrderCreatedNotification` | `Order-{number}.pdf` |
| `order-line-items-csv` | `OrderCreatedNotification` | `Order-{number}-Items.csv` |

Defaults: **10 MB** per attachment (`MaxAttachmentSizeBytes`), **25 MB** total per email (`MaxTotalAttachmentSizeBytes`); oversized attachments are logged and skipped without failing delivery. Files are persisted to `AttachmentStoragePath` (`App_Data/Email_Attachments`) at queue time and deleted when the email has been sent. The files of a failed email are kept, so that a retry sends the same attachments. `EmailAttachmentCleanupJob` removes them after `AttachmentRetentionHours` (`72`), but never while the email is still waiting to be sent.

## Delivery Queue, Retries & Configuration

Email and [webhooks](../webhooks/webhooks-overview.md) share [`OutboundDelivery`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Models/OutboundDelivery.cs) (`DeliveryType`: `Webhook = 0`, `Email = 1`, `UcpWebhook = 2`) and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs):

- **Queue-time validation:** `EmailService.QueueDeliveryAsync` resolves tokens, validates all addresses (failing fast on unresolved `{{tokens}}` or malformed addresses, incrementing `TotalFailed`), renders MJML, and generates attachments at queue time.
- **Inline dispatch & retries:** All emails and webhooks of an event are stored first and then sent. One request waits at most 5 seconds for all of them together, so a slow mail server cannot hold up checkout. A send that takes longer carries on by itself, and what was not started is sent by the background job. Transient failures retry via `OutboundDeliveryJob` in batches of 50 using `RetryDelaysSeconds` (`[60, 300, 900]`) up to `MaxRetries` (`3`) and recover stale `Sending` rows older than 10 minutes.
- **No mail server yet:** Umbraco sends nothing without SMTP settings (`Umbraco:CMS:Global:Smtp`) or a pickup directory. Emails then wait, with the reason in the delivery log and a banner on the Emails page. They go out within about 5 minutes after you add the settings. An email that has waited 7 days fails.
- **Statuses & cleanup:** `Pending`, `Sending`, `Succeeded`, `Failed`, `Retrying`, `Abandoned`. Non-active rows (`Succeeded`/`Failed`/`Abandoned`) are purged after `DeliveryRetentionDays` (`30`).
- **Retrying a failed email:** A manual retry sends the same attachments. It is refused, with the reason, when an attachment file is no longer stored or the body was removed for security. When an attachment could not be created, was too large, or is missing when the background job sends the email, the email goes out without it and the delivery shows "Sent without attachment(s)" with its name.
- **Sensitive body redaction:** `OutboundDelivery.EmailBody` is encrypted at rest while queued and redacted after delivery completes for token- and code-bearing topics (`customer.password_reset`, `customer.marketing_confirmation`, `customer.account_activation`, `digital.delivered`, `checkout.abandoned` / `.first` / `.reminder` / `.final`, `gift_card.delivered`, `gift_card.expiring`, `return.refunded`, `draft_order.payment_link`, `review.request`, `review.reminder`, and `inventory.back_in_stock`) so signed tokens, redemption codes, and one-click unsubscribe links cannot be persisted or replayed via manual retry. A secret token in a subject line, such as `{{giftCard.code}}`, is stored and shown as `[hidden]`; the shopper gets the real value. To send such an email again, use the order, gift card or customer page.
- **Diagnostics:** View rendered HTML, headers, errors, and manual retries in **Merchello → Configuration → Emails** (per-email **Deliveries** tab); check live Umbraco SMTP/pickup-directory readiness via `GET /umbraco/api/v1/emails/smtp-status`.
- **Customer data:** Recipients, CC, BCC, reply address, subject and body are hidden from staff and API keys without `Merchello.Customers.Read` ([details](../store-configuration/permissions-and-rbac.md#customer-data-on-other-pages)). Status, error and times stay visible.

**Settings split:** Sender addresses/name, branding, and MJML theme live in **Merchello → Configuration → Store Settings → Email Branding**. Infrastructure settings bind from `Merchello:Email` (`EmailSettings`: `TemplateViewLocations`, `MaxRetries`, `RetryDelaysSeconds`, `DeliveryRetentionDays`, `MaxAttachmentSizeBytes`, `MaxTotalAttachmentSizeBytes`, `AttachmentStoragePath`, `AttachmentRetentionHours`; configured arrays replace defaults rather than appending). See [Configuration Reference](../getting-started/configuration-reference.md).

## Backoffice API

Requires `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus `MerchelloAuthorizationPolicies.SettingsRead` (`Merchello.Settings.Read`) or `MerchelloAuthorizationPolicies.SettingsWrite` (`Merchello.Settings.Write`). Source: [EmailConfigurationApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailConfigurationApiController.cs), [EmailMetadataApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/EmailMetadataApiController.cs).

| Method | Endpoint | Policy | Description |
| --- | --- | --- | --- |
| `GET` / `POST` | `/umbraco/api/v1/emails` | `SettingsRead` / `SettingsWrite` | List configs (`topic`, `category`, `enabled`, `searchTerm`) / create config |
| `GET` / `PUT` / `DELETE` | `/umbraco/api/v1/emails/{id}` | `SettingsRead` / `SettingsWrite` | Get, update, or delete configuration |
| `POST` | `/umbraco/api/v1/emails/{id}/toggle` | `SettingsWrite` | Toggle enabled state |
| `GET` / `POST` | `/umbraco/api/v1/emails/{id}/preview`, `/preview-draft` | `SettingsRead` | Preview saved config or unsaved draft with sample data |
| `POST` | `/umbraco/api/v1/emails/{id}/test` | `SettingsWrite` | Send test email (`[TEST]` subject prefix) |
| `GET` | `/umbraco/api/v1/emails/{id}/deliveries`, `/deliveries/{deliveryId}` | `SettingsRead` | List deliveries for a configuration (`status`, `statuses`, `page`, `pageSize`) or inspect body/headers/error (customer data needs `Customers.Read`) |
| `POST` | `/umbraco/api/v1/emails/deliveries/{deliveryId}/retry` | `SettingsWrite` | Retry failed/abandoned delivery (blocked for redacted bodies and missing attachments) |
| `GET` / `POST` | `/umbraco/api/v1/emails/smtp-status`, `/starter-configs` | `SettingsRead` / `SettingsWrite` | Check SMTP status / idempotently create 40 disabled starter configs |
| `GET` | `/umbraco/api/v1/emails/topics`, `/topics/categories`, `/topics/{topic}/tokens`, `/topics/{topic}/attachments`, `/topics/{topic}/starter-copy` | `SettingsRead` | Topic catalog, tokens, compatible attachments, and suggested starter copy |
| `GET` | `/umbraco/api/v1/emails/templates`, `/templates/exists?path=...`, `/attachments` | `SettingsRead` | Discover `.cshtml` templates (`source`, `isHostOverride`, `modelTypeName`, `compatibleTopics`) and attachment aliases |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Abandoned Cart Recovery](../checkout/abandoned-cart.md)
- [Custom Statuses & PDF Documents](../orders/custom-statuses-and-documents.md)
- [Internal Email & Digital Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/digital-email-and-actions.md)
