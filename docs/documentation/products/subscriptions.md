---
title: Multi-Gateway Subscriptions
description: Sell recurring plans and mixed carts across Stripe Billing, PayPal Subscriptions, and Braintree Recurring Billing with trials, physical & digital renewal fulfilment, dunning emails, seat updates, pause/resume, provider sync, self-service portal, checkout guardrails, AI Copilot, and Automate workflows.
---

# Multi-Gateway Subscriptions

<p class="merch-lead">
  Sell recurring subscriptions—including <strong>mixed carts</strong> combining subscription plans with one-off products—across <strong>Stripe Billing</strong>, <strong>PayPal Subscriptions</strong>, and <strong>Braintree Recurring Billing</strong> via Merchello's <code>ISubscriptionPaymentProvider</code> companion interface.
</p>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-subscriptions</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Subscriptions Dashboard in Merchello Backoffice](../assets/screenshots/backoffice-subscriptions.png){ loading=lazy }

<figcaption><strong>Subscriptions Workspace:</strong> Monitor Active, Trialing, Past Due, Paused, Unpaid, Est. MRR, and Est. ARR metrics, filter by status or provider, inspect payment failure dunning details, sync state directly from gateways, edit seat quantities, follow linked renewal invoices, or pause/resume/cancel plans.</figcaption>
</figure>

## Recurring Billing &amp; Renewal Lifecycle

```mermaid
flowchart LR
    Cart["Mixed or Subscription Cart<br/>(Member Auth + Recurring Consent)"] --> Initial["Checkout Creates Initial Invoice<br/>+ Provider Subscription<br/>(Stripe / PayPal / Braintree)"]
    Initial --> Active["Subscription: Active / Trialing<br/>(or Unpaid pending PayPal approval)"]
    Active --> Webhook["Provider Renewal / Dunning / Trial Webhook<br/>(Idempotent Deduplication)"]
    Webhook --> Renewal["Renewal Invoice + Physical Fulfilment<br/>(Stock Reservation + 3PL) or Digital Delivery<br/>+ 8 Email &amp; Webhook Topics"]
    Active --> Self["Account Portal &amp; Backoffice<br/>Pause / Resume / Cancel / Seat Qty / Sync"]
```

## Merchant Setup (Backoffice First)

1. Configure **Stripe**, **PayPal**, or **Braintree** under **Merchello &rarr; Configuration &amp; Developer &rarr; Providers &rarr; Payments** with **Payment Vaulting enabled** and webhook signing configured so renewal, dunning, and trial-ending webhooks sync automatically.
2. Open any product under **Merchello &rarr; Catalog &amp; Marketing &rarr; Products**, enable **Sell as a recurring subscription product** on the **Details** tab, and configure:
   - **Billing Interval (`BillingInterval`):** `Daily`, `Weekly`, `Monthly`, or `Yearly`
   - **Interval Count:** e.g., `3` + `Monthly` for quarterly billing
   - **Free Trial Days:** optional free trial window
   - **Gateway Plan IDs (optional for Stripe &amp; PayPal, required for Braintree):** **Stripe Price ID** (`Stripe:PriceId`), **PayPal Plan ID** (`PayPal:PlanId`), and **Braintree Plan ID** (`Braintree:PlanId`), persisted cleanly in `ProductRoot.ExtendedData`. When omitted:
     - **Stripe** dynamically creates inline `price_data` for the product and resolves the customer's default vaulted payment method automatically (including Stripe Checkout redirect sessions).
     - **PayPal** automatically creates a PayPal Catalog Product and Billing Plan on demand using deterministic `PayPal-Request-Id` idempotency keys, returning a safe `https://` `ApprovalRedirectUrl` surfaced on Order Confirmation, the Customer Account Portal, and Backoffice until the subscriber activates recurring billing.
     - **Braintree** requires a pre-created Plan ID in the Braintree Control Panel; checkout automatically guards and hides Braintree whenever a subscription product lacks `Braintree:PlanId`.
3. Optionally create ready-to-enable **Subscription Emails** (`SubscriptionCreated`, `SubscriptionRenewed`, `SubscriptionPaymentFailed`, `SubscriptionTrialEnding`, `SubscriptionPaused`, `SubscriptionResumed`, `SubscriptionCancelled`, `SubscriptionEnded`) via **Merchello &rarr; Emails &rarr; Create Starter Emails**.
4. Manage live subscribers under **Merchello &rarr; Sales &rarr; Subscriptions** (`Trialing`, `Active`, `PastDue`, `Paused`, `Cancelled`, `Ended`, `Unpaid`), including one-click **Sync** from the payment provider, dunning failure counters/reasons, and clickable renewal invoice links.

## Checkout Guardrails (`ICheckoutPaymentGuardService`)

When a basket contains one or more subscription items, Merchello enforces seven strict safety rules automatically:

1. **Authenticated Umbraco Member required:** Guest shoppers must sign in or create an account inline before paying.
2. **Explicit recurring consent required:** `acceptedRecurringBilling == true` must be submitted (showing *"Due Today"* separately from *"Recurring Schedule"*).
3. **Subscription-capable vaulted provider only:** Only enabled providers implementing `ISubscriptionPaymentProvider` with `SupportsVaultedPayments == true` and `IsVaultingEnabled == true` are returned in checkout payment options; non-supporting providers are rejected on submit.
4. **Product-level gateway plan validation:** `ValidateSubscriptionProviderForProductsAsync` verifies provider-specific prerequisites (such as `Braintree:PlanId` on every subscription product in the basket) before charging.
5. **Forced payment vaulting:** `SavePaymentMethod` is enforced `true` so renewal charges have a valid payment method on file, and newly vaulted saved payment methods are linked back onto provisioned subscriptions automatically.
6. **Express Checkout disabled:** Express wallet submissions return `ErrorCode = "SUBSCRIPTION_NOT_SUPPORTED"`.
7. **Zero-dollar / 100%-gift-card checkout disabled:** Subscription checkouts reject `$0` completion (`"Subscription orders require a payment method on file for recurring billing."`).

!!! info "Physical &amp; Digital Renewals, Tax Handling &amp; Entitlement Revocation"
    - **Physical product renewals:** `SubscriptionService.ProcessRenewalWebhookAsync` creates a `LineItemType.Product` renewal order assigned to the subscription's saved/priority warehouse with `OrderStatus.ReadyToFulfill`, reserves warehouse stock via `IInventoryService` (transitioning to `OrderStatus.AwaitingStock` and skipping 3PL submission on shortage), and submits eligible orders to `IFulfilmentSubmissionService` post-commit.
    - **Digital product renewals &amp; revocation:** Digital renewals mark the order `Completed`, issue fresh download links via `IDigitalProductService.CreateDownloadLinksWithStatusAsync`, and publish `DigitalProductDeliveredNotification`. `DigitalProductService` automatically revokes subscription download access when a subscription enters `Cancelled`, `Ended`, `Paused`, or `Unpaid` while keeping access active during `Active` (including `CancelAtPeriodEnd`), `Trialing`, and `PastDue`, and never revoking one-time digital items purchased in mixed carts.
    - **Tax &amp; deduplication:** On net-priced stores (`PricesIncludeTax = false`), Merchello provisions the recurring gateway amount as **net + destination tax** (stamping `SubscriptionTaxIncludedInRenewal` in `Subscription.ExtendedData`) and splits each settled renewal webhook back into accurate `SubTotal`, `Tax`, and `Total` amounts. Tax-exempt authenticated B2B members are billed net with `Tax = 0`. Every renewal webhook deduplicates on `ProviderInvoiceId` and fallback `transactionId` so replayed webhooks never create duplicate renewal invoices.

## Self-Service Portal &amp; Backoffice REST APIs

| Surface | Endpoints |
| --- | --- |
| **Customer Portal (`/api/merchello/account`)** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/portal` *(hosted provider billing portal URL)* |
| **Backoffice (`/umbraco/api/v1/subscriptions`)** | `GET ""`, `GET /metrics`, `GET /{id}`, `POST /{id}/cancel`, `POST /{id}/pause`, `POST /{id}/resume`, `PUT /{id}/quantity`, `POST /{id}/sync` *(pull latest state from payment provider)* |

Drop `<merchello-account-portal>` (or `@await Component.InvokeAsync("MerchelloAccountPortal")`) onto `/account` to give subscribers capability-aware Pause/Resume/Cancel/Manage Billing controls, dunning alerts, PayPal recurring approval CTAs, and expandable billing invoice history automatically ([Customer Account Portal](../storefront/drop-in-widgets.md)).

## Developer Customization (`ISubscriptionPaymentProvider`)

Because `ISubscriptionPaymentProvider` is a companion interface (zero breaking changes to `IPaymentProvider`), any custom gateway can opt into subscriptions cleanly:

```csharp
using Merchello.Core.Payments.Providers;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;

public class MyGatewayPaymentProvider : PaymentProviderBase, ISubscriptionPaymentProvider
{
    public SubscriptionProviderCapabilities SubscriptionCapabilities => new()
    {
        SupportsPause = true,
        SupportsQuantityUpdate = true,
        SupportsCancelAtPeriodEnd = true,
        SupportsTrialPeriods = true
    };

    public Task<ProviderSubscriptionResult> CreateSubscriptionAsync(
        CreateProviderSubscriptionRequest request, CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId, bool cancelAtPeriodEnd = true, string? reason = null,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId, DateTime? resumeAtUtc = null, CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId, CancellationToken ct = default) { /* ... */ }

    // Preferred overload — passes unitAmount for gateways like Braintree that bill total recurring price
    public Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId, int quantity, decimal? unitAmount, CancellationToken ct = default) { /* ... */ }
}
```

!!! note "Braintree seat quantity updates require `unitAmount`"
    Braintree stores total recurring price rather than a separate seat-count field. `ISubscriptionService.UpdateQuantityAsync` calls the 3-argument `UpdateSubscriptionQuantityAsync(providerSubscriptionId, quantity, unitAmount)` overload automatically (`Price = Round(unitAmount * Math.Max(1, quantity))`).

### Emails, Webhooks, Automation &amp; AI Copilot

- **Transactional Emails (8 Topics &amp; Built-In MJML Templates):** `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended`.
- **Outbound Webhooks (8 Topics):** `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.paused`, `subscription.resumed`, `subscription.cancelled`, `subscription.ended`.
- **Triggers (`Umbraco.Automate` — 8 Triggers):** `Subscription Created`, `Subscription Renewed`, `Subscription Payment Failed`, `Subscription Trial Ending`, `Subscription Paused`, `Subscription Resumed`, `Subscription Cancelled`, `Subscription Ended`.
- **Actions (`Umbraco.Automate` — 4 Actions):** `Pause Subscription`, `Resume Subscription`, `Update Subscription Quantity`, `Cancel Subscription`.
- **Umbraco.AI Copilot &amp; Built-in MCP:** `SearchSubscriptionsTool`, `GetSubscriptionTool`, `MerchelloSubscriptionEntityAdapter`, plus MCP tools `search_subscriptions`, `get_subscription`, and `get_subscription_metrics`.

## Related Guides

- [Widgets Overview](../widgets/index.md) &middot; [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Payment Providers](../payments/payment-providers.md) &middot; [Email System](../email/email-overview.md) &middot; [Webhook API](../api/webhook-api.md) &middot; [Automation Triggers](../automation/triggers.md)
