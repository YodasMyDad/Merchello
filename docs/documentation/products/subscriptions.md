---
title: Multi-Gateway Subscriptions
description: Sell recurring plans and mixed carts across Stripe Billing, PayPal Subscriptions, and Braintree Recurring Billing with trials, pause/resume, self-service portal, and Automate triggers.
---

# Multi-Gateway Subscriptions

Most Umbraco ecommerce plugins lock recurring billing to Stripe alone—forcing merchants who rely on PayPal or Braintree to choose between switching gateways or giving up recurring revenue.

Merchello implements a clean companion capability interface (`ISubscriptionPaymentProvider`) across **Stripe Billing**, **PayPal Subscriptions**, and **Braintree Recurring Billing**, supporting **mixed carts** (recurring plans + one-off items in one checkout), free trials, seat quantities, pause/resume, cancel-at-period-end, webhook-driven renewal invoices, Customer Account Portal self-service, GDPR compliance, and `Umbraco.AI` / `Umbraco.Automate` workflows.

## Recurring Billing &amp; Renewal Lifecycle

```mermaid
flowchart LR
    Cart["Mixed or Subscription Cart\n(Member Auth + Recurring Consent)"] --> Initial["Checkout Creates Initial Invoice\n+ Provider Subscription\n(Stripe / PayPal / Braintree)"]
    Initial --> Active["Subscription: Active / Trialing\nTracked in Merchello &gt; Subscriptions"]
    Active --> Webhook["Provider Renewal Webhook\n(Idempotent Event Deduplication)"]
    Webhook --> Renewal["New Renewal Invoice Created\n+ SubscriptionInvoice Link\n+ SubscriptionRenewedNotification"]
    Active --> Self["Customer Portal &amp; Backoffice\nPause / Resume / Cancel / Seat Qty"]
```

## Merchant Setup (Backoffice First)

1. Configure **Stripe**, **PayPal**, or **Braintree** under **Merchello &gt; Settings &gt; Providers &gt; Payments** (with webhook signing configured so renewal invoices sync automatically).
2. Open any product under **Catalog &amp; Marketing &gt; Products**, switch to the **Subscription** settings panel, enable **Subscription Product**, and configure:
   - **Billing Interval:** `Daily`, `Weekly`, `Monthly`, or `Yearly`
   - **Interval Count:** e.g., `3` + `Monthly` for quarterly billing
   - **Trial Days:** optional free trial window
   - Optional external plan/price IDs (`Stripe:PriceId`, `PayPal:PlanId`, `Braintree:PlanId` in `ExtendedData` if you map to pre-created gateway plans)
3. Manage live subscribers under **Sales &gt; Subscriptions** (MRR, Active, Trialing, Past Due KPIs, pause/resume/cancel, seat quantity changes, and linked renewal invoices).

!!! warning "Member Login &amp; Recurring Consent Required"
    Just like digital downloads, baskets containing subscription items require a signed-in Umbraco Member account and explicit recurring-billing consent at checkout (showing *"Due Today"* separately from *"Recurring Schedule"*).

!!! info "Renewal Tax Handling (Net &amp; Gross Stores)"
    On net-priced stores (`PricesIncludeTax = false`), Merchello provisions the recurring gateway amount as **net + destination tax** (stamping `SubscriptionTaxIncludedInRenewal` in `Subscription.ExtendedData`) and splits each settled renewal webhook back into accurate `SubTotal`, `Tax`, and `Total` amounts. Existing pre-fix net subscriptions without that flag remain untouched so historical gateway charges are never retroactively mis-booked. Tax-exempt authenticated B2B members are billed net with `Tax = 0`.

## Developer Customization (C#)

### Implementing Subscriptions on a Custom Payment Provider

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
        CreateProviderSubscriptionRequest request,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> CancelSubscriptionAsync(
        string providerSubscriptionId,
        bool cancelAtPeriodEnd = true,
        string? reason = null,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> PauseSubscriptionAsync(
        string providerSubscriptionId,
        DateTime? resumeAtUtc = null,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> ResumeSubscriptionAsync(
        string providerSubscriptionId,
        CancellationToken ct = default) { /* ... */ }

    public Task<ProviderSubscriptionResult> UpdateSubscriptionQuantityAsync(
        string providerSubscriptionId,
        int quantity,
        CancellationToken ct = default) { /* ... */ }
}
```

### Automating Subscription Lifecycle Events

- **Triggers (`Umbraco.Automate`):** `Subscription Created`, `Subscription Renewed`, `Subscription Cancelled`.
- **Actions (`Umbraco.Automate`):** `Pause Subscription`, `Cancel Subscription`.
- **Umbraco.AI Copilot:** `SearchSubscriptionsTool` lets staff query active, past-due, and cancelled subscriptions directly in Copilot.

## Related Guides

- [Drop-In Widgets &amp; Customer Account Portal](../storefront/drop-in-widgets.md)
- [Payment Providers](../payments/payment-providers.md)
- [GDPR, Privacy &amp; Merging](../customers/gdpr-and-privacy.md)
- [Automation Triggers](../automation/triggers.md)
