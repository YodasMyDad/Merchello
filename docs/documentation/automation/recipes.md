---
title: Workflow Recipes & Cookbook
description: "Step-by-step merchant automation recipes for Merchello + Umbraco Automate: high-value order approval holds, abandoned-cart single-use coupons, low-stock alerts, overdue B2B payment links, daily digests, and GDPR erasure propagation."
---

# Workflow Recipes & Cookbook

These six production-ready recipes show how to combine Merchello's triggers and actions with Umbraco Automate's native approvals, branching, delays, schedules, and HTTP/Slack/Email actions.

---

## Recipe 1: High-Value Order Fraud Review & Human Approval

Pause fulfillment on orders above a store-currency threshold, record an audit note, tag the customer, wait for a store manager to approve or reject in **Automation → Approvals**, and release or cancel automatically.

```mermaid
flowchart LR
    T["Trigger: Order Created\n(MinTotalInStoreCurrency = 500)"] --> S1["Add Invoice Note\n'Held for high-value review'"]
    S1 --> S2["Update Order Status\n→ OnHold"]
    S2 --> S3["Request Approval\n'Approve order ${trigger.invoiceNumber}'"]
    S3 -->|Approved| A1["Update Order Status\n→ ReadyToFulfill"]
    A1 --> A2["Submit / Retry Fulfilment\n(Mode = Submit)"]
    S3 -->|Rejected| R1["Cancel Invoice\n'Rejected during fraud review'"]
    R1 --> R2["Update Customer Flags\n(IsFlagged = true)"]
```

**Key Bindings:**

- **Add Invoice Note:** `InvoiceId = ${trigger.invoiceId}`, `Text = Held for manual high-value review (${trigger.totalInStoreCurrency} ${trigger.storeCurrencyCode}).`
- **Update Order Status:** `OrderId = ${trigger.orderId}`, `NewStatus = OnHold` (keep `SuppressReTrigger = true`).
- **Approved Branch:** `Update Order Status` (`OrderId = ${trigger.orderId}`, `NewStatus = ReadyToFulfill`), then `Submit / Retry Fulfilment` (`OrderId = ${trigger.orderId}`).
- **Rejected Branch:** `Cancel Invoice` (`InvoiceId = ${trigger.invoiceId}`), then `Update Customer Flags` (`CustomerId = ${trigger.customerId}`, `IsFlagged = true`).

---

## Recipe 2: VIP Abandoned Checkout Win-Back with Single-Use Coupon

Reward returning VIP customers who abandon a high-value basket with a personal, time-limited discount code tied exclusively to their customer record.

1. **Trigger:** `Merchello → Checkout Abandoned` (`Stage = Reminder`, `MinBasketTotalInStoreCurrency = 100`).
2. **Step 1:** `Merchello → Get Customer` (`Email = ${trigger.customerEmail}`).
3. **On `Found` Branch:**
   - **Step 2:** `Merchello → Check Customer Segment` (`CustomerId = ${steps.getCustomer.customerId}`, select your **VIP** segment in the Customer Segment Picker).
   - **On `In Segment` Branch:**
     - **Step 3:** `Merchello → Generate Single-Use Discount Code` (`Name = VIP Recovery ${trigger.abandonedCheckoutId}`, `CodePrefix = VIP-`, `ValueType = Percentage`, `Value = 15`, `ExpiresInHours = 48`, `CustomerId = ${steps.getCustomer.customerId}`, `TotalUsageLimit = 1`).
     - **Step 4:** Send email or CRM message containing `${steps.generateCode.code}` and `${trigger.recoveryLink}`.

---

## Recipe 3: Overdue B2B Invoice Payment Link Follow-Up

Automatically generate a fresh payment link when an account-terms B2B invoice becomes overdue and notify your accounts receivable team or customer.

1. **Trigger:** `Merchello → Invoice Overdue` (`MinDaysOverdue = 7`, `ReminderNumber = 1`).
2. **Step 1:** `Merchello → Create Payment Link` (`InvoiceId = ${trigger.invoiceId}` — leave `ProviderAlias` blank to auto-select your enabled payment-link provider).
3. **Step 2:** `Merchello → Add Invoice Note` (`InvoiceId = ${trigger.invoiceId}`, `Text = Automated 7-day overdue payment link generated: ${steps.createLink.paymentUrl}`).
4. **Step 3:** Send email / Slack / Teams notification with `${trigger.invoiceNumber}`, `${trigger.balanceDue} ${trigger.currencyCode}`, and `${steps.createLink.paymentUrl}`.

---

## Recipe 4: Daily Executive Sales Digest + Low-Stock Reorder Alert

Run a scheduled morning report summarizing yesterday's revenue, overdue balances, and low-stock SKUs, and rebuild your shopping feed.

1. **Trigger:** `Schedule` (Cron: `0 8 * * *` — daily at 08:00 UTC).
2. **Step 1:** `Merchello → Get Sales Summary` (`Period = Yesterday`).
3. **Step 2:** `Merchello → Get Low Stock Products` (optionally scope to a warehouse via the **Warehouse Picker**).
4. **Step 3:** `Merchello → Rebuild Product Feed` (select your Google Shopping feed via the **Product Feed Picker**).
5. **Step 4:** Post summary to Slack/Teams/Email using `${steps.sales.grossSales} ${steps.sales.storeCurrencyCode}`, `${steps.sales.totalOrders}`, `${steps.sales.overdueInvoiceCount}`, and `${steps.lowStock.totalCount} low-stock SKU(s)`.

---

## Recipe 5: Automated Low-Value Courtesy Refund (Within Refund Cap)

When `Merchello:Automate:AllowFinancialMutations` is enabled, allow a dedicated Support workspace with a strict **$25 per-invoice cumulative refund cap** to issue instant small courtesy refunds after approval.

1. Bind the workspace to a Service Account group holding `Merchello.Orders.Read`, `Merchello.Payments.Refund`, and a **$25 cumulative refund cap**.
2. **Trigger:** `Manual` (with input `paymentId`, `amount`, `reason`) or `Shipment Status Changed`.
3. **Step 1:** `Merchello → Process Refund` (`PaymentId = ...`, `Amount = ...`, `Reason = ...`).
   - Any request above `$25` (or split across runs exceeding `$25` cumulatively on the same invoice) is automatically blocked by `IRefundAuthorizationService`.

---

## Recipe 6: Zero-PII GDPR Erasure Propagation to External CRM / ESP

Automatically propagate customer deletion requests to external marketing or CRM platforms without ever logging personal data in Automate Run History.

1. **Trigger:** `Merchello → Customer Erased (GDPR)`.
2. **Step 1:** HTTP Request (`DELETE https://crm.example.com/api/contacts/by-external-id/${trigger.customerId}`) passing `anonymizedAtUtc = ${trigger.anonymizedAtUtc}`.
3. Run History stores only the anonymized `customerId` GUID and audit counts—never the erased customer's email, name, or phone number.
