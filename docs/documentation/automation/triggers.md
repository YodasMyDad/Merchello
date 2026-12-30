---
title: Triggers Reference (45 Triggers)
description: Complete reference for all 45 store-aware Umbraco Automate triggers provided by Umbraco.Community.Merchello.Automate, including aliases, required permissions, StoreId filters, and output bindings.
---

# Triggers Reference

`Umbraco.Community.Merchello.Automate` ships **45 store-aware event-driven triggers** under the **`Merchello`** group. Every trigger exposes `storeId` & `storeKey` outputs and an optional **`Store`** (`StorePicker` / `StoreId`) filter (empty = match all stores).

All triggers share the following guarantees:

- **Section & RBAC Gated:** Require `Merchello.Section` and the granular read permission listed below.
- **Zero-Overhead When Unused:** `MerchelloAutomateNotificationBridgeHandler` checks `ITriggerSubscriptionRegistry.HasSubscribersAsync(alias)` before performing any database enrichment.
- **Seed Data Safe:** Silently skipped while `ISeedDataInstallationState.IsInstalling` is `true`.
- **Native Pickers Everywhere:** Store, warehouse, discount, custom order status, payment/fulfilment/exchange-rate provider, currency, and customer tag filters all render native searchable Backoffice pickers or live dropdowns (zero raw GUID or alias memorization).
- **Native Loop Protection:** Every trigger exposes `Advanced → When triggered by another automation` (`Skip if this would loop` by default via `SkipOnCycle`, `Skip always`, or `Run always`).
- **One Run per Event:** An event that is delivered twice starts your automation once. When the same thing really happens again (stock is low again, the exchange rate fetch fails again, an order returns to an earlier status), it starts again.
- **Empty configuration references:** a filter that you leave blank matches everything. A filter that refers to a value in `appsettings.json` that is empty matches nothing.
- **Dual-Currency Safe:** Monetary triggers expose both presentment totals (`total`, `currencyCode`) and canonical store-currency totals (`totalInStoreCurrency`, `storeCurrencyCode`), and threshold filters evaluate against **store currency** so rules behave consistently across international checkouts.

## Orders & Invoices (7 Triggers)

!!! warning "Order Status Changed also runs for shipments, expired checkouts, and imports"
    `merchello.orderStatusChanged` runs for every change of status. If your automation emails the customer, filter on `ToStatus` and check `${trigger.reason}`: it is `Expired unpaid checkout invoice` or `Replaced by a newer checkout attempt` for checkouts that were never paid. All reasons are listed under [Webhooks](../webhooks/webhooks-overview.md#orderstatus_changed-reasons).

| Alias | Display Name | Source Notification(s) | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.orderCreated` | **Order Created** | `OrderCreatedNotification` | `Merchello.Orders.Read` | `Warehouse` *(picker)*, `SourceType`, `MinTotalInStoreCurrency` | `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `warehouseName`, `status`, `customerId`, `customerEmail`, `memberKey`, `sourceType`, `total`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode`, `shippingCost`, `itemCount`, `dateCreatedUtc` |
| `merchello.orderStatusChanged` | **Order Status Changed** | `OrderStatusChangedNotification` | `Merchello.Orders.Read` | `FromStatus`, `ToStatus`, `Warehouse` *(picker)* | `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `warehouseName`, `oldStatus`, `newStatus`, `reason`, `customerId`, `customerEmail`, `totalInStoreCurrency`, `storeCurrencyCode`, `dateUpdatedUtc` |
| `merchello.invoiceCreated` | **Invoice Created** | `InvoiceSavedNotification` | `Merchello.Orders.Read` | `SourceType`, `CurrencyCode`, `MinTotalInStoreCurrency` | `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `memberKey`, `sourceType`, `channel`, `subTotal`, `tax`, `discount`, `total`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode`, `pricingExchangeRate`, `orderCount`, `purchaseOrder`, `dateCreatedUtc` |
| `merchello.invoicePaid` | **Invoice Paid** | `PaymentCreatedNotification` + `PaymentCapturedNotification` + `InvoicePaidByEditNotification` *(derived when `GetInvoicePaymentStatusAsync == Paid`)* | `Merchello.Orders.Read` | `PaymentProviderAlias`, `SourceType`, `MinTotalInStoreCurrency` | `invoiceId`, `invoiceNumber`, `paymentId`, `paymentProviderAlias`, `customerId`, `customerEmail`, `memberKey`, `sourceType`, `amountPaid`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode`, `isDigitalOnly`, `paidAtUtc` |
| `merchello.invoiceCancelled` | **Invoice Cancelled** | `InvoiceCancelledNotification` | `Merchello.Orders.Read` | `MinTotalInStoreCurrency` | `invoiceId`, `invoiceNumber`, `reason`, `cancelledOrderCount`, `customerId`, `customerEmail`, `total`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode` |
| `merchello.invoiceOverdue` | **Invoice Overdue** | `InvoiceOverdueNotification` | `Merchello.Orders.Read` | `MinDaysOverdue`, `ReminderNumber` | `invoiceId`, `invoiceNumber`, `daysOverdue`, `reminderNumber`, `dueDateUtc`, `balanceDue`, `currencyCode`, `balanceDueInStoreCurrency`, `storeCurrencyCode`, `customerId`, `customerEmail` |
| `merchello.invoiceDueSoon` | **Invoice Due Soon** | `InvoiceReminderNotification` | `Merchello.Orders.Read` | `MaxDaysUntilDue`, `MinBalanceDueInStoreCurrency` | `invoiceId`, `invoiceNumber`, `daysUntilDue`, `dueDateUtc`, `balanceDue`, `currencyCode`, `balanceDueInStoreCurrency`, `storeCurrencyCode`, `customerId`, `customerEmail` |

## Payments & Disputes (4 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.paymentRefunded` | **Payment Refunded** | `PaymentRefundedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias`, `MinRefundAmountInStoreCurrency` | `invoiceId`, `invoiceNumber`, `originalPaymentId`, `refundPaymentId`, `paymentProviderAlias`, `refundAmount`, `currencyCode`, `refundAmountInStoreCurrency`, `storeCurrencyCode`, `refundReason`, `customerId`, `customerEmail` |
| `merchello.paymentFailed` | **Payment Failed** | `PaymentFailedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias`, `ExcludeCancelled` | `invoiceId`, `invoiceNumber`, `providerAlias`, `transactionId`, `isCancelled`, `reason`, `amount`, `currencyCode`, `customerId`, `customerEmail` |
| `merchello.paymentDisputeOpened` | **Payment Dispute Opened** | `PaymentDisputeOpenedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias`, `MinAmountInStoreCurrency` | `invoiceId`, `invoiceNumber`, `paymentId`, `disputeId`, `paymentProviderAlias`, `reason`, `amount`, `currencyCode`, `amountInStoreCurrency`, `storeCurrencyCode`, `customerId`, `customerEmail` |
| `merchello.paymentDisputeResolved` | **Payment Dispute Resolved** | `PaymentDisputeResolvedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias`, `Outcome` *(e.g. `won`, `lost`)* | `invoiceId`, `invoiceNumber`, `paymentId`, `paymentProviderAlias`, `disputeId`, `outcome`, `amount`, `currencyCode`, `customerId`, `customerEmail`, `resolvedAtUtc` |

**Disputed amounts:** `amount` is what the shopper disputes, which can be a part of the payment, and `currencyCode` is the currency that the gateway reported it in. `amountInStoreCurrency` is that part at the rate of the payment, and **Minimum Disputed Amount** compares with it. When the gateway names no amount, or a currency without a known rate, it is the whole payment.

## Shipments & Fulfilment (3 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.shipmentStatusChanged` | **Shipment Status Changed** | `ShipmentStatusChangedNotification` | `Merchello.Orders.Read` | `FromStatus`, `ToStatus`, `Carrier` | `shipmentId`, `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `oldStatus`, `newStatus`, `carrier`, `trackingNumber`, `trackingUrl`, `customerEmail` |
| `merchello.fulfilmentSubmitted` | **Fulfilment Submitted** | `FulfilmentSubmittedNotification` | `Merchello.Orders.Read` | `ProviderKey`, `Warehouse` *(picker)* | `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `warehouseName`, `providerKey`, `providerName`, `providerReference`, `customerEmail`, `totalInStoreCurrency`, `storeCurrencyCode`, `submittedAtUtc` |
| `merchello.fulfilmentSubmissionFailed` | **Fulfilment Submission Failed** | `FulfilmentSubmissionFailedNotification` | `Merchello.Orders.Read` | `ProviderKey` | `orderId`, `invoiceId`, `invoiceNumber`, `providerKey`, `providerName`, `errorMessage`, `retryCount` |

## Inventory & Catalog (4 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.lowStock` | **Low Stock Detected** | `LowStockNotification` | `Merchello.Catalog.Read` | `Warehouse` *(picker)*, `MaxStock` | `productId`, `productRootId`, `sku`, `productName`, `warehouseId`, `warehouseName`, `currentStock`, `threshold` |
| `merchello.stockAdjusted` | **Stock Adjusted** | `StockAdjustedNotification` | `Merchello.Catalog.Read` | `Warehouse` *(picker)*, `Direction` (`Increased`/`Decreased`/`OutOfStock`), `MinAbsoluteChange` | `productId`, `productRootId`, `sku`, `productName`, `warehouseId`, `warehouseName`, `previousStock`, `newStock`, `change`, `direction`, `reason`, `adjustedAtUtc` |
| `merchello.productCreated` | **Product Created** | `ProductCreatedNotification` | `Merchello.Catalog.Read` | `IsDigitalProduct` | `productRootId`, `rootName`, `rootUrl`, `isDigitalProduct`, `allowExternalCarrierShipping`, `variantCount`, `primarySku`, `minPrice`, `maxPrice`, `occurredAtUtc` |
| `merchello.productSaved` | **Product Updated** | `ProductSavedNotification` | `Merchello.Catalog.Read` | `IsDigitalProduct` | `productRootId`, `rootName`, `rootUrl`, `isDigitalProduct`, `allowExternalCarrierShipping`, `variantCount`, `primarySku`, `minPrice`, `maxPrice`, `occurredAtUtc` |

## Customers & GDPR (3 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.customerCreated` | **Customer Created** | `CustomerCreatedNotification` | `Merchello.Customers.Read` | `AcceptsMarketing`, `HasMemberAccount` | `customerId`, `email`, `firstName`, `lastName`, `phone`, `memberKey`, `acceptsMarketing`, `hasAccountTerms`, `tags`, `dateCreatedUtc` |
| `merchello.customerUpdated` | **Customer Updated** | `CustomerSavedNotification` *(skips anonymized customers)* | `Merchello.Customers.Read` | `IsFlagged`, `AcceptsMarketing`, `RequiredTag` | `customerId`, `email`, `firstName`, `lastName`, `phone`, `memberKey`, `acceptsMarketing`, `isFlagged`, `hasAccountTerms`, `taxExempt`, `tags`, `dateUpdatedUtc` |
| `merchello.customerErased` | **Customer Erased (GDPR)** | `CustomerErasedNotification` | `Merchello.Customers.Read` | `LinkedMemberDeleted` | **Zero PII:** `customerId`, `anonymizedAtUtc`, `anonymizedBy`, `linkedMemberDeleted`, `invoicesPreservedAndScrubbed` |

## Checkout & Recovery (3 Triggers)

| Alias | Display Name | Source Notification(s) | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.checkoutAbandoned` | **Checkout Abandoned** | `CheckoutAbandoned*Notification` (`Detected`, `First`, `Reminder`, `Final`) | `Merchello.Orders.Read` | `Stage`, `CurrencyCode`, `MinBasketTotalInStoreCurrency` | `abandonedCheckoutId`, `basketId`, `stage`, `emailSequenceNumber`, `customerEmail`, `customerName`, `basketTotal`, `currencyCode`, `basketTotalInStoreCurrency`, `storeCurrencyCode`, `formattedTotal`, `itemCount`, `recoveryLink` |
| `merchello.checkoutRecovered` | **Checkout Recovered** | `CheckoutRecoveredNotification` | `Merchello.Orders.Read` | `CurrencyCode`, `MinBasketTotal` | `abandonedCheckoutId`, `basketId`, `customerEmail`, `basketTotal`, `currencyCode`, `originalAbandonmentDateUtc`, `recoveredDateUtc`, `hoursToRecovery` |
| `merchello.checkoutRecoveryConverted` | **Abandoned Checkout Converted** | `CheckoutRecoveryConvertedNotification` | `Merchello.Orders.Read` | `CurrencyCode`, `MinOrderTotalInStoreCurrency` | `abandonedCheckoutId`, `invoiceId`, `invoiceNumber`, `customerEmail`, `orderTotal`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode`, `originalAbandonmentDateUtc`, `recoveredDateUtc`, `convertedDateUtc`, `hoursToConversion` |

## Discounts & Platform (4 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.discountCodeApplied` | **Discount Code Applied** | `DiscountCodeAppliedNotification` | `Merchello.Discounts.Read` | `DiscountCode`, `DiscountId` | `basketId`, `discountId`, `discountName`, `discountCode`, `valueType`, `value`, `customerId`, `basketTotal`, `currencyCode`, `appliedAtUtc` |
| `merchello.discountStatusChanged` | **Discount Status Changed** | `DiscountStatusChangedNotification` | `Merchello.Discounts.Read` | `FromStatus`, `ToStatus` | `discountId`, `discountName`, `discountCode`, `oldStatus`, `newStatus`, `startsAtUtc`, `endsAtUtc`, `changedAtUtc` |
| `merchello.digitalProductDelivered` | **Digital Product Delivered** | `DigitalProductDeliveredNotification` | `Merchello.Orders.Read` | `MinLinkCount` | **Zero Secret Tokens:** `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `linkCount`, `fileNames`, `earliestExpiryUtc`, `deliveredAtUtc` |
| `merchello.exchangeRateFetchFailed` | **Exchange Rate Fetch Failed** | `ExchangeRateFetchFailedNotification` | `Merchello.Settings.Read` | `ProviderAlias`, `MinConsecutiveFailures` | `providerAlias`, `baseCurrency`, `errorMessage`, `consecutiveFailureCount`, `occurredAtUtc` |

## Returns (4 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.returnRequested` | **Return Requested** | `ReturnRequestedNotification` | `Merchello.Orders.Read` | `ReturnType` (`Refund`/`Exchange`/`StoreCredit`) | `returnId`, `rmaNumber`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `returnType`, `status`, `refundAmount`, `currencyCode`, `itemCount`, `dateRequestedUtc` |
| `merchello.returnApproved` | **Return Approved** | `ReturnApprovedNotification` | `Merchello.Orders.Read` | `ReturnType` | `returnId`, `rmaNumber`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `returnType`, `approvedBy`, `carrier`, `trackingNumber`, `dateApprovedUtc` |
| `merchello.returnReceived` | **Return Received** | `ReturnReceivedNotification` | `Merchello.Orders.Read` | `ReturnType` | `returnId`, `rmaNumber`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `returnType`, `receivedQuantity`, `refundAmount`, `currencyCode`, `dateReceivedUtc` |
| `merchello.returnRefunded` | **Return Refunded** | `ReturnRefundedNotification` | `Merchello.Orders.Read` | `ReturnType` | `returnId`, `rmaNumber`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `returnType`, `refundAmount`, `restockingFee`, `currencyCode`, `refundAmountInStoreCurrency`, `refundPaymentId`, `giftCardId`, `exchangeInvoiceId`, `dateCompletedUtc` |

## Custom Statuses, Gift Cards, Draft Orders & Subscriptions (13 Triggers)

| Alias | Display Name | Source Notification | Required Permission | Key Filter Settings | Key `${trigger.*}` Output Fields |
| --- | --- | --- | --- | --- | --- |
| `merchello.orderCustomStatusChanged` | **Order Custom Status Changed** | `OrderCustomStatusChangedNotification` | `Merchello.Orders.Read` | `FromCustomStatusAlias`, `ToCustomStatusAlias`, `Warehouse` *(picker)* | `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `warehouseName`, `coreOrderStatus`, `previousCustomStatusId`, `previousCustomStatusAlias`, `previousCustomStatusName`, `newCustomStatusId`, `newCustomStatusAlias`, `newCustomStatusName`, `reason`, `customerId`, `customerEmail`, `totalInStoreCurrency`, `storeCurrencyCode`, `dateUpdatedUtc` |
| `merchello.giftCardCreated` | **Gift Card Created** | `GiftCardCreatedNotification` | `Merchello.Discounts.Read` | `MinimumInitialBalance`, `CurrencyCode` | `giftCardId`, `maskedCode` *(never raw code)*, `cardType`, `status`, `initialBalance`, `currentBalance`, `currencyCode`, `purchasedByCustomerId`, `issuedToCustomerId`, `recipientEmail`, `recipientName`, `expirationDateUtc`, `dateCreatedUtc` |
| `merchello.giftCardRedeemed` | **Gift Card Redeemed** | `GiftCardRedeemedNotification` | `Merchello.Discounts.Read` | `MinimumAmount`, `OnlyWhenDepleted` | `giftCardId`, `transactionId`, `maskedCode` *(never raw code)*, `amountRedeemed`, `balanceAfter`, `currencyCode`, `status`, `invoiceId`, `issuedToCustomerId`, `dateCreatedUtc` |
| `merchello.draftOrderCreated` | **Draft Order Created** | `DraftOrderCreatedNotification` | `Merchello.Orders.Read` | `MinimumTotal`, `CurrencyCode` | `draftOrderId`, `draftNumber`, `status`, `customerId`, `customerEmail`, `total`, `currencyCode`, `itemCount`, `reserveInventory`, `dateCreatedUtc` |
| `merchello.draftOrderConverted` | **Draft Order Converted** | `DraftOrderConvertedNotification` | `Merchello.Orders.Read` | `MinimumTotal` | `draftOrderId`, `draftNumber`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `total`, `currencyCode`, `dateUpdatedUtc` |
| `merchello.subscriptionCreated` | **Subscription Created** | `SubscriptionCreatedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias`, `CurrencyCode` | `subscriptionId`, `customerId`, `productId`, `planName`, `paymentProviderAlias`, `status`, `billingInterval`, `billingIntervalCount`, `amount`, `currencyCode`, `quantity`, `nextBillingDateUtc`, `dateCreatedUtc` |
| `merchello.subscriptionRenewed` | **Subscription Renewed** | `SubscriptionRenewedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `renewalInvoiceId`, `renewalInvoiceNumber`, `planName`, `paymentProviderAlias`, `amount`, `currencyCode`, `nextBillingDateUtc`, `dateUpdatedUtc` |
| `merchello.subscriptionPaymentFailed` | **Subscription Payment Failed** | `SubscriptionPaymentFailedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `status`, `failureReason`, `dateUpdatedUtc` |
| `merchello.subscriptionTrialEnding` | **Subscription Trial Ending** | `SubscriptionTrialEndingNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `trialEndsAtUtc`, `dateUpdatedUtc` |
| `merchello.subscriptionPaused` | **Subscription Paused** | `SubscriptionPausedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `resumeAtUtc`, `dateUpdatedUtc` |
| `merchello.subscriptionResumed` | **Subscription Resumed** | `SubscriptionResumedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `nextBillingDateUtc`, `dateUpdatedUtc` |
| `merchello.subscriptionCancelled` | **Subscription Cancelled** | `SubscriptionCancelledNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `cancelAtPeriodEnd`, `reason`, `dateUpdatedUtc` |
| `merchello.subscriptionEnded` | **Subscription Ended** | `SubscriptionEndedNotification` | `Merchello.Orders.Read` | `PaymentProviderAlias` | `subscriptionId`, `customerId`, `planName`, `paymentProviderAlias`, `endedAtUtc`, `dateUpdatedUtc` |
