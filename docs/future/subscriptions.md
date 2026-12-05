# Subscriptions — Architectural Blueprint

Provider-managed recurring billing for Merchello. Billing, retries/dunning, and PCI scope are delegated to payment gateways (**Stripe Billing**, **PayPal Subscriptions**, **Braintree Recurring Billing**); Merchello persists subscription metadata, syncs state via webhooks, and creates renewal invoices when payment webhooks arrive (no internal billing cron job).

## Status & Existing Scaffolding

**Already Implemented (Verified in `src/`):**
- **Vaulted payments prerequisite** ([Saved Payment Methods](../documentation/payments/saved-payment-methods.md)): `SavedPaymentMethod` entity + `MerchelloDbContext.SavedPaymentMethods`, `ISavedPaymentMethodService` (query, vault setup/confirm, save from checkout, set default, delete, off-session `ChargeAsync`, `GetOrCreateProviderCustomerIdAsync`), `PaymentProviderMetadata` (`SupportsVaultedPayments`, `RequiresProviderCustomerId`), `PaymentProviderSetting` (`IsVaultingEnabled`, `IsTestMode`), `IPaymentProvider`/`PaymentProviderBase` vault methods (`CreateVaultSetupSessionAsync`, `ConfirmVaultSetupAsync`, `ChargeVaultedMethodAsync`, `DeleteVaultedMethodAsync`), `StorefrontSavedPaymentMethodsController` (`/api/merchello/storefront/payment-methods/*`), `SavedPaymentMethodsApiController`, and provider vault test endpoints.
- **Provider customer helpers**: private `StripePaymentProvider.GetOrCreateStripeCustomerAsync` (searches `metadata['merchelloCustomerId']`, falls back to email + updates metadata, creates if missing) and `BraintreePaymentProvider.GetOrCreateBraintreeCustomerAsync`.
- **Subscription entities, enums, mappings & migrations**: `src/Merchello.Core/Subscriptions/Models/` (`Subscription`, `SubscriptionInvoice`, `SubscriptionStatus`, `BillingInterval`), `Mapping/` (`SubscriptionDbMapping`, `SubscriptionInvoiceDbMapping`), `MerchelloDbContext.Subscriptions` & `SubscriptionInvoices`, plus `merchelloSubscriptions` / `merchelloSubscriptionInvoices` tables in both SQLite (`20260220140323_Initial`) and SQL Server (`20260220140327_Initial`) migrations.
- **ProductRoot schema**: `IsSubscriptionProduct` (default `false`), `SubscriptionBillingInterval`, `SubscriptionBillingIntervalCount`, and `SubscriptionTrialDays` already exist on `ProductRoot`, `ProductRootDbMapping`, and initial migrations.

**Remaining Unbuilt:**
- Provider subscription capabilities, `IPaymentProvider`/`PaymentProviderBase` methods, request/result models, and Stripe/PayPal/Braintree implementations.
- `SubscriptionFactory`, `ISubscriptionService`/`SubscriptionService`, parameter models, `SubscriptionMetrics`, and DTOs.
- Inbound webhook handling (`WebhookEventType`, `WebhookProcessingResult`, `PaymentWebhookController`), 9 internal notifications, and 8 outbound webhook topics.
- Product DTO exposure (`ProductRootDetailDto`, `ProductListItemDto`, create/update DTOs), product Admin UI, and basket isolation validation.
- Backoffice API (`SubscriptionsApiController`), storefront subscription endpoints, provider test-tab endpoints, and Admin Lit UI (`Client/src/subscriptions/`, customer tab, product badges/panel, test modal tab).

## Data Model & Schema

**Relationships:** `Customer (1) -> (*) Subscription`, `Product (1) -> (*) Subscription`, `Subscription (1) -> (*) SubscriptionInvoice -> (1) Invoice -> (*) Payment`.

**Enums (existing in `Merchello.Core/Subscriptions/Models/`):**
- `SubscriptionStatus`: `Trialing = 10`, `Active = 20`, `PastDue = 30` (retry/grace), `Paused = 40`, `Cancelled = 50` (active until period end), `Ended = 60`, `Unpaid = 70` (permanently failed).
- `BillingInterval`: `Daily = 1`, `Weekly = 7`, `Monthly = 30`, `Yearly = 365`.

### `merchelloSubscriptions` (existing mapping & table)

| Column | Type / Constraint | Notes |
| --- | --- | --- |
| `Id` | `Guid` PK | Sequential GUID |
| `CustomerId`, `ProductId` | `Guid` FK (Restrict) | Indexed; nav to `Customer`, `Product` |
| `PlanName` | `nvarchar(200)` req | Display name |
| `PaymentProviderAlias` | `nvarchar(100)` req | `"stripe"`, `"paypal"`, etc. (indexed) |
| `ProviderSubscriptionId` | `nvarchar(200)` req | Unique composite `(PaymentProviderAlias, ProviderSubscriptionId)` |
| `ProviderCustomerId`, `ProviderPlanId` | `nvarchar(200)`? | Gateway customer & price/plan IDs |
| `Status`, `BillingInterval`, `BillingIntervalCount` | `int` | `Status` indexed; count e.g. `3` = quarterly |
| `Amount`, `AmountInStoreCurrency` | `decimal(18,4)` / nullable | Snapshot at signup; store currency for MRR/ARR |
| `CurrencyCode` | `nvarchar(3)` req | Default `"USD"` |
| `Quantity` | `int` (default `1`) | Seat-based subscriptions |
| `HasTrial`, `TrialEndsAt` | `bit`, `datetime2`? | Trial metadata |
| `CurrentPeriodStart`, `CurrentPeriodEnd`, `NextBillingDate` | `datetime2`? | `NextBillingDate` indexed |
| `CancelledAt`, `EndedAt`, `CancellationReason` | `datetime2`?, `nvarchar(1000)`? | Cancellation/end audit |
| `IsPaused`, `PausedAt`, `ResumeAt` | `bit`, `datetime2`? | Pause/scheduled resume |
| `DateCreated`, `DateUpdated` | `datetime2` | UTC timestamps |
| `ExtendedData` | JSON (`Dictionary<string, object>`) | Unconstrained JSON (`ToJsonConversion(null)`); e.g. `IsTestSubscription` |

### `merchelloSubscriptionInvoices` (existing mapping & table)

| Column | Type / Constraint | Notes |
| --- | --- | --- |
| `Id` | `Guid` PK | Sequential GUID |
| `SubscriptionId` | `Guid` FK (Cascade), indexed | Parent subscription |
| `InvoiceId` | `Guid` FK (Restrict), indexed | Renewal invoice |
| `PeriodStart`, `PeriodEnd`, `DateCreated` | `datetime2` | Covered billing period + creation UTC |
| `ProviderInvoiceId` | `nvarchar(200)`? | Gateway invoice reference (use for renewal deduplication) |

## Payment Provider Contract

Extends `IPaymentProvider` / `PaymentProviderBase` following the existing express-checkout and vaulted-payment pattern ([Payment Providers](../documentation/payments/payment-providers.md)).

**`PaymentProviderMetadata` (`src/Merchello.Core/Payments/Providers/PaymentProviderMetadata.cs`) additions:**
- `SupportsSubscriptions` (`bool`)
- `SupportsPause` (`bool` — provider-dependent)
- `SupportsQuantityChange` (`bool` — seat-based support)

**`IPaymentProvider` optional methods** (virtual defaults in `PaymentProviderBase` return failed/unsupported results rather than throwing):
- `CreateSubscriptionAsync(CreateSubscriptionRequest request, CancellationToken ct) -> Task<CreateSubscriptionResult>`
- `CancelSubscriptionAsync(string providerSubscriptionId, bool cancelImmediately = false, string? reason = null, CancellationToken ct) -> Task<SubscriptionActionResult>`
- `PauseSubscriptionAsync(string providerSubscriptionId, DateTime? resumeAt = null, CancellationToken ct) -> Task<SubscriptionActionResult>` (guard with `Metadata.SupportsPause`)
- `ResumeSubscriptionAsync(string providerSubscriptionId, CancellationToken ct) -> Task<SubscriptionActionResult>`
- `UpdateSubscriptionQuantityAsync(string providerSubscriptionId, int newQuantity, CancellationToken ct) -> Task<SubscriptionActionResult>` (guard with `Metadata.SupportsQuantityChange`)
- `ChangeSubscriptionPlanAsync(string providerSubscriptionId, string newProviderPriceId, ProrationBehavior proration = ProrationBehavior.CreateProrations, CancellationToken ct) -> Task<SubscriptionActionResult>`
- `GetSubscriptionStatusAsync(string providerSubscriptionId, CancellationToken ct) -> Task<ProviderSubscriptionStatus?>`
- `CreateCustomerPortalSessionAsync(string providerCustomerId, string returnUrl, CancellationToken ct) -> Task<CustomerPortalResult>`

**Provider Request/Result Models (`src/Merchello.Core/Subscriptions/Models/`):**
- `CreateSubscriptionRequest`: `CustomerId`, `CustomerEmail`, `CustomerName?`, `ProductId`, `PlanName`, `ProviderPriceId?`, `Amount`, `CurrencyCode`, `BillingInterval`, `BillingIntervalCount`, `Quantity`, `TrialDays?`, `PaymentMethodToken?` (raw SDK token) **or** `SavedPaymentMethodId?` (existing vaulted method), `SuccessUrl?`, `CancelUrl?`, `Metadata?` (`Dictionary<string, string>`).
- `CreateSubscriptionResult`: `Success`, `ProviderSubscriptionId?`, `ProviderCustomerId?`, `Status`, `CurrentPeriodStart?`, `CurrentPeriodEnd?`, `TrialEnd?`, `ErrorMessage?`, `RedirectUrl?` (hosted checkout), `SessionId?`; factories: `Successful(...)`, `Redirect(url, sessionId)`, `Failed(message, code?)`.
- `SubscriptionActionResult`: `Success`, `NewStatus?`, `ErrorMessage?`.
- `CustomerPortalResult`: `Success`, `PortalUrl?`, `ErrorMessage?`.
- `ProrationBehavior` (enum including `CreateProrations`), `ProviderSubscriptionStatus` (status/period sync snapshot), `SubscriptionWebhookData` (`ProviderSubscriptionId`, `ProviderInvoiceId`, `PeriodStart`, `PeriodEnd`).

## Service Layer & Factory

- **`SubscriptionFactory`** (`src/Merchello.Core/Subscriptions/Factories/SubscriptionFactory.cs`): creates `Subscription` and `SubscriptionInvoice` entities (never `new` in services/controllers).
- **`ISubscriptionService` / `SubscriptionService`** (`src/Merchello.Core/Subscriptions/Services/`):
  - **Query:** `GetSubscriptionAsync(Guid id, ct)`, `GetByProviderIdAsync(string providerAlias, string providerSubscriptionId, ct)`, `QuerySubscriptionsAsync(SubscriptionQueryParameters p, ct) -> PagedResult<Subscription>`, `GetCustomerSubscriptionsAsync(Guid customerId, ct)`.
  - **Lifecycle:** `CreateSubscriptionAsync(CreateSubscriptionParameters p, ct) -> CrudResult<Subscription>`, `CancelSubscriptionAsync(CancelSubscriptionParameters p, ct) -> CrudResult<Subscription>`, `PauseSubscriptionAsync(Guid subscriptionId, DateTime? resumeAt, ct) -> CrudResult<Subscription>`, `ResumeSubscriptionAsync(Guid subscriptionId, ct) -> CrudResult<Subscription>`.
  - **Webhook ingestion:** `ProcessRenewalAsync(ProcessRenewalParameters p, ct) -> CrudResult<Subscription>`, `UpdateStatusFromProviderAsync(UpdateSubscriptionStatusParameters p, ct) -> CrudResult<Subscription>`.
  - **Invoices, sync & metrics:** `CreateSubscriptionInvoiceAsync(CreateSubscriptionInvoiceParameters p, ct) -> SubscriptionInvoice`, `GetSubscriptionInvoicesAsync(Guid subscriptionId, ct)`, `SyncSubscriptionWithProviderAsync(Guid subscriptionId, ct)`, `GetMetricsAsync(ct) -> SubscriptionMetrics`.
- **`SubscriptionMetrics`:** `TotalActive`, `TotalTrialing`, `TotalPastDue`, `TotalCancelled`, `MonthlyRecurringRevenue`, `AnnualRecurringRevenue`, `NewThisMonth`, `ChurnedThisMonth`.

## Webhooks & Notifications

**Flow:** Provider webhook → `PaymentWebhookController` (`/umbraco/merchello/webhooks/payments/{providerAlias}`) → `IPaymentProvider.ProcessWebhookAsync()` → `WebhookProcessingResult` (add `SubscriptionWebhookData?`) → controller routes `Subscription*` events to `ISubscriptionService.UpdateStatusFromProviderAsync()` or `ProcessRenewalAsync()` → publishes internal notification → `WebhookNotificationHandler` dispatches outbound webhook ([Webhooks Overview](../documentation/webhooks/webhooks-overview.md), [Notification System](../documentation/notifications/notification-system.md)).

**`WebhookEventType` additions** (existing payment values preserved; `Unknown = 999`): `SubscriptionCreated = 100`, `SubscriptionUpdated = 101`, `SubscriptionCancelled = 102`, `SubscriptionPaused = 103`, `SubscriptionResumed = 104`, `SubscriptionTrialEnding = 105`, `SubscriptionTrialEnded = 106`, `SubscriptionRenewed = 110`, `SubscriptionPaymentFailed = 111`, `SubscriptionPaymentSucceeded = 112`, `SubscriptionEnded = 120`.

**Stripe Webhook Mapping:** `customer.subscription.created` → `SubscriptionCreated`; `.updated` → `SubscriptionUpdated`; `.deleted` → `SubscriptionEnded`; `.paused` → `SubscriptionPaused`; `.resumed` → `SubscriptionResumed`; `.trial_will_end` → `SubscriptionTrialEnding`; `invoice.paid` (with `invoice.Subscription != null`) → `SubscriptionRenewed`; `invoice.payment_failed` (subscription) → `SubscriptionPaymentFailed`.

**Internal Notifications (`src/Merchello.Core/Subscriptions/Notifications/`):**
- **Before (cancelable, `MerchelloCancelableNotification<Subscription>`):** `SubscriptionCreatingNotification`, `SubscriptionCancellingNotification(subscription, reason?)`, `SubscriptionPausingNotification`.
- **After (`MerchelloNotification`):** `SubscriptionCreatedNotification`, `SubscriptionCancelledNotification(subscription, reason?)`, `SubscriptionRenewedNotification(subscription, invoice, payment)`, `SubscriptionPaymentFailedNotification(subscription, errorMessage?)` (`FailureCount`), `SubscriptionStatusChangedNotification(subscription, oldStatus, newStatus)`, `SubscriptionTrialEndingNotification(subscription, daysRemaining)`.

**Outbound Webhook Topics (`WebhookTopicRegistry` + `Constants.WebhookTopics`):**
`subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.cancelled`, `subscription.paused`, `subscription.resumed`, `subscription.ended` (cancelled period completed or unpaid), `subscription.trial_ending` (3-day warning).
- Envelope: `{ id, topic, timestamp, api_version, data: { subscriptionId, customerId, productId, status, amount, currencyCode, periodStart, periodEnd, invoiceId } }`.

## Product Configuration & Basket Validation

- **First-class `ProductRoot` fields** (already in entity/DB): expose `IsSubscriptionProduct`, `SubscriptionBillingInterval`, `SubscriptionBillingIntervalCount`, `SubscriptionTrialDays` on `ProductRootDetailDto` (and create/update DTOs), and `IsSubscriptionProduct` on `ProductListItemDto`.
- **Provider price/plan IDs in `Product.ExtendedData`:** `"Stripe:PriceId"` (e.g. `"price_..."`), `"PayPal:PlanId"` (e.g. `"P-..."`).
- **Basket isolation (`AddToBasketAsync`):**
  1. Adding a subscription product to a non-empty basket fails (`"Subscription products must be purchased alone"`); otherwise mark line item `ExtendedData["IsSubscription"] = "true"`.
  2. Adding a non-subscription item to a basket containing any line item with `ExtendedData.ContainsKey("IsSubscription")` fails (`"Cannot add items to basket containing subscription"`).

## API Endpoints & DTOs

**Backoffice (`SubscriptionsApiController` via `MerchelloApiControllerBase` → `/umbraco/api/v1`):**
- `GET /subscriptions` (filter: status, customer, date range), `GET /subscriptions/{id}`, `GET /subscriptions/{id}/invoices`, `GET /subscriptions/metrics`, `GET /customers/{id}/subscriptions`.
- `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/sync`.
- DTOs (`src/Merchello.Core/Subscriptions/Dtos/`): `SubscriptionDto`, `SubscriptionListItemDto`, `SubscriptionDetailDto`, `CancelSubscriptionDto`, `PauseSubscriptionDto`.

**Storefront:**
- `POST /api/merchello/checkout/subscription` — accepts `savedPaymentMethodId` (resolves `ProviderMethodId` + `ProviderCustomerId` via `ISavedPaymentMethodService` for one-click signup) **or** raw `paymentMethodToken`. Lists saved methods from existing `/api/merchello/storefront/payment-methods/*`.
- `GET /api/merchello/my/subscriptions`, `POST /api/merchello/my/subscriptions/{id}/cancel`, `GET /api/merchello/my/subscriptions/portal`.

**Provider Testing (`PaymentProvidersApiController`):**
- `POST /payment-providers/{id}/test/subscription` (`TestSubscriptionRequestDto`: `ProductId`, `Amount?`, `TestEmail?` → `TestSubscriptionResultDto`: `Success`, `SubscriptionId?`, `ProviderSubscriptionId?`, `Status?`, `ErrorMessage?`, `CustomerPortalUrl?`).
- `GET /payment-providers/{id}/test/subscriptions`, `POST /payment-providers/{id}/test/subscription/{subId}/cancel`.
- `POST /payment-providers/{id}/test/simulate-subscription-webhook` (`SimulateSubscriptionWebhookDto`: `EventType`, `SubscriptionId?`, `CustomPayload?`).

## Stripe Integration & Customer Portal

- **Customer resolution:** reuse existing `StripePaymentProvider.GetOrCreateStripeCustomerAsync` (and `BraintreePaymentProvider.GetOrCreateBraintreeCustomerAsync`) — no duplication.
- **Create subscription:** `SubscriptionCreateOptions` with `Customer`, `Items = [{ Price = ProviderPriceId, Quantity }]`, `PaymentBehavior = "default_incomplete"`, `PaymentSettings.SaveDefaultPaymentMethod = "on_subscription"`, `Metadata` (`merchello_customer_id`, `merchello_product_id`), `DefaultPaymentMethod` (from token or vaulted `ProviderMethodId`), and `TrialPeriodDays` when `TrialDays > 0`.
- **Renewal webhook (`invoice.paid`):** when `invoice.Subscription != null`, return `WebhookProcessingResult.Successful(WebhookEventType.SubscriptionRenewed, invoice.PaymentIntent, invoiceId: null, amount: invoice.AmountPaid / 100m, subscriptionData: ...)` so `SubscriptionService.ProcessRenewalAsync` creates the renewal `Invoice`, `Payment`, and `SubscriptionInvoice`. (Handle zero-decimal currencies via provider's currency minor-unit helper.)
- **Customer Portal:** `BillingPortal.SessionCreateOptions { Customer, ReturnUrl }` → `CustomerPortalResult { Success = true, PortalUrl = session.Url }`. Coexists with Merchello's cross-provider saved methods UI (`StorefrontSavedPaymentMethodsController`). Payment method updates made inside Stripe's portal must sync back to `SavedPaymentMethod` via webhook (e.g. `subscription.payment_method_updated` / customer payment-method webhook) or on next access.

## Admin UI & Testing Tab

- **Subscriptions workspace (`src/Merchello/Client/src/subscriptions/`):** `manifest.ts`, `contexts/subscriptions-workspace.context.ts`, `types/subscription.types.ts`, `components/` (`subscriptions-workspace`, `subscriptions-list`, `subscription-detail`, `subscription-timeline`, `subscription-actions`), `modals/` (`cancel-subscription-modal.{element,token}.ts`, `pause-subscription-modal.{element,token}.ts`).
  - **List:** filter by status, customer, date range; columns: Customer, Plan, Status (color-coded badge), Amount, Next Billing, Created.
  - **Detail:** header (customer link, status badge, Cancel / Pause / Resume / Sync actions) + tabs (**Details**: plan/billing/dates/provider IDs; **Invoices**: linked invoices + payment status; **Timeline**: lifecycle event history).
  - **Customer integration:** add **Subscriptions** tab to customer detail view (active count, subscriptions table, quick actions).
- **Product UI updates:** add `"Subscription"` badge (`.badge-subscription` in `shared/styles/badge.styles.ts`) to `product-table.element.ts` and `product-detail.element.ts` header, add subscription settings panel in `product-detail.element.ts`, and update `products/types/product.types.ts`.
- **Provider Test Modal (`payment-providers/modals/test-provider-modal.element.ts`):** show **Subscriptions** tab when `Metadata.SupportsSubscriptions == true`:
  1. Connection test for subscription API credentials.
  2. Create real sandbox subscription (pick subscription product, test card e.g. Stripe `4242...`, tags `ExtendedData["IsTestSubscription"] = "true"`).
  3. Simulate webhooks (`subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.cancelled`).
  4. List/filter test subscriptions with quick cancel/cleanup.
  - **Sandbox detection:** `PaymentProviderSetting.IsTestMode` plus provider checks (Stripe `sk_test_` key prefix, PayPal sandbox toggle, Braintree environment).

## Security, Idempotency & Verification Constraints

- **Ownership & auth:** storefront `/my/subscriptions/*` and `/checkout/subscription` must require authenticated customer and verify `SavedPaymentMethod.CustomerId == customer.Id` and `Subscription.CustomerId == customer.Id`.
- **Idempotency:** enforce unique `(PaymentProviderAlias, ProviderSubscriptionId)` on creation; deduplicate renewal webhooks by `ProviderInvoiceId` and `Payment.WebhookEventId` before creating renewal invoices/payments.
- **Multi-currency & `ExtendedData`:** lock `Amount`, `CurrencyCode`, and `AmountInStoreCurrency` (for reporting/MRR/ARR); unwrap `ExtendedData` entries via `.UnwrapJsonElement()`.
- **Capability & test guards:** check `SupportsSubscriptions`, `SupportsPause`, `SupportsQuantityChange` before provider calls; restrict test endpoints to sandbox/test mode and isolate test records via `ExtendedData["IsTestSubscription"] = "true"`.
- **Verification scope:** cover provider lifecycle (Stripe Checkout, raw token, vaulted `SavedPaymentMethodId`, trials, cancel immediate vs period-end, pause/resume, customer portal), inbound/outbound webhooks + renewal invoice creation, Admin UI (list/detail/modals/customer tab/metrics), product badges/settings + basket isolation, and provider test tab simulation.
