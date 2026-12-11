---
title: Multi-Gateway Subscriptions
description: Sell recurring plans and mixed carts across Stripe Billing, PayPal Subscriptions, and Braintree Recurring Billing with trials, seat updates, pause/resume, self-service portal, checkout guardrails, and Automate triggers.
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

<figcaption><strong>Subscriptions Workspace:</strong> Monitor MRR, Active, Trialing, Past Due, and Paused subscriptions, edit seat quantities, inspect linked renewal invoices, or pause/resume/cancel plans.</figcaption>
</figure>

## Recurring Billing &amp; Renewal Lifecycle

```mermaid
flowchart LR
    Cart["Mixed or Subscription Cart<br/>(Member Auth + Recurring Consent)"] --> Initial["Checkout Creates Initial Invoice<br/>+ Provider Subscription<br/>(Stripe / PayPal / Braintree)"]
    Initial --> Active["Subscription: Active / Trialing<br/>Tracked in Sales &gt; Subscriptions"]
    Active --> Webhook["Provider Renewal Webhook<br/>(SubscriptionInvoice Deduplication)"]
    Webhook --> Renewal["New Renewal Invoice Created<br/>+ SubscriptionRenewedNotification"]
    Active --> Self["Account Portal &amp; Backoffice<br/>Pause / Resume / Cancel / Seat Qty"]
```

## Merchant Setup (Backoffice First)

1. Configure **Stripe**, **PayPal**, or **Braintree** under **Merchello &rarr; Configuration &amp; Developer &rarr; Providers &rarr; Payments** with **Payment Vaulting enabled** and webhook signing configured so renewal webhooks sync automatically.
2. Open any product under **Merchello &rarr; Catalog &amp; Marketing &rarr; Products**, enable **Sell as a recurring subscription product** on the **Details** tab, and configure:
   - **Billing Interval (`BillingInterval`):** `Daily`, `Weekly`, `Monthly`, or `Yearly`
   - **Interval Count:** e.g., `3` + `Monthly` for quarterly billing
   - **Trial Days:** optional free trial window
   - Optional external plan/price IDs (`Stripe:PriceId`, `PayPal:PlanId`, `Braintree:PlanId` in `ExtendedData` when mapping to pre-created gateway plans)
3. Manage live subscribers under **Merchello &rarr; Sales &rarr; Subscriptions** (`Trialing`, `Active`, `PastDue`, `Paused`, `Cancelled`, `Ended`, `Unpaid`).

## Checkout Guardrails (`ICheckoutPaymentGuardService`)

When a basket contains one or more subscription items, Merchello enforces six strict safety rules automatically:

1. **Authenticated Umbraco Member required:** Guest shoppers must sign in or create an account inline before paying.
2. **Explicit recurring consent required:** `acceptedRecurringBilling == true` must be submitted (showing *"Due Today"* separately from *"Recurring Schedule"*).
3. **Subscription-capable vaulted provider only:** Only enabled providers implementing `ISubscriptionPaymentProvider` with `SupportsVaultedPayments == true` and `IsVaultingEnabled == true` are returned in checkout payment options; non-supporting providers are rejected on submit.
4. **Forced payment vaulting:** `SavePaymentMethod` is enforced `true` so renewal charges have a valid payment method on file.
5. **Express Checkout disabled:** Express wallet submissions return `ErrorCode = "SUBSCRIPTION_NOT_SUPPORTED"`.
6. **Zero-dollar / 100%-gift-card checkout disabled:** Subscription checkouts reject `$0` completion (`"Subscription orders require a payment method on file for recurring billing."`).

!!! info "Renewal Tax Handling &amp; Deduplication"
    On net-priced stores (`PricesIncludeTax = false`), Merchello provisions the recurring gateway amount as **net + destination tax** (stamping `SubscriptionTaxIncludedInRenewal` in `Subscription.ExtendedData`) and splits each settled renewal webhook back into accurate `SubTotal`, `Tax`, and `Total` amounts. Tax-exempt authenticated B2B members are billed net with `Tax = 0`. Every renewal webhook is linked via `SubscriptionInvoice` so replayed webhooks never create duplicate renewal invoices.

## Self-Service Portal &amp; Backoffice REST APIs

| Surface | Endpoints |
| --- | --- |
| **Customer Portal (`/api/merchello/account`)** | `GET /subscriptions`, `GET /subscriptions/{id}`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/portal` *(hosted provider billing portal URL)* |
| **Backoffice (`/umbraco/api/v1/subscriptions`)** | `GET ""`, `GET /metrics`, `GET /{id}`, `POST /{id}/cancel`, `POST /{id}/pause`, `POST /{id}/resume`, `PUT /{id}/quantity` |

Drop `<merchello-account-portal>` (or `@await Component.InvokeAsync("MerchelloAccountPortal")`) onto `/account` to give subscribers full self-service controls automatically ([Customer Account Portal](../storefront/drop-in-widgets.md)).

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
        SupportsCancelAtPeriodEnd = true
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

### Automating Subscription Lifecycle Events

- **Triggers (`Umbraco.Automate`):** `Subscription Created`, `Subscription Renewed`, `Subscription Cancelled`.
- **Actions (`Umbraco.Automate`):** `Pause Subscription`, `Cancel Subscription`.
- **Umbraco.AI Copilot:** `SearchSubscriptionsTool` lets staff query active, past-due, and cancelled subscriptions directly in Copilot.

## Related Guides

- [Widgets Overview](../widgets/index.md) &middot; [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Payment Providers](../payments/payment-providers.md) &middot; [Webhook API](../api/webhook-api.md) &middot; [Automation Triggers](../automation/triggers.md)
