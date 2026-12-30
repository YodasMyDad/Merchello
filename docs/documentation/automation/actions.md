---
title: Actions Reference (32 Actions)
description: Complete reference for all 32 Umbraco Automate actions provided by Umbraco.Community.Merchello.Automate, including multi-store scoping, permissions, custom Backoffice pickers, branching outcomes, and outputs.
---

# Actions Reference

`Umbraco.Community.Merchello.Automate` provides **32 commerce actions** under the **`Merchello`** group. Every action enforces `Merchello.Section`, per-store User Group access, and its granular `Merchello.*` permission verb via `MerchelloAutomateAuthorizationMiddleware` (with optional **`Store`** picker scoping on actions and entity-resolved scoping on order/invoice/customer actions), delegates directly to Merchello's single-source-of-truth domain services, and pairs every entity ID, provider, custom status, currency, tag, Umbraco Member, and date setting with a native searchable Backoffice picker that toggles cleanly to `${...}` dynamic bindings (`ua-bindable-editor`).

## Rules for All Actions

- **Numbers:** every amount, quantity, and number of days that you can bind takes a number or a `${...}` binding, for example `Amount = ${trigger.amount}`. Use a point for decimals (`12.50`). If the binding gives no value or no number, the step fails and nothing is changed.
- **Configuration references:** a setting can also refer to a value in `appsettings.json`, for example `$Umbraco:Automate:Variables:CourtesyRefund`. If that value is empty, the step fails. Only a setting that you leave blank yourself means *everything*, for example a refund of the whole payment. To use a reference or a binding as the amount of a refund or capture, turn on **Use a binding expression** first. The number field shows a stored reference as blank until you do. Texts that may be empty, such as a note or a tracking number, stay empty.
- **Statuses, modes, and filters:** an unknown name fails the step with the names you can use. `Search Invoices` never ignores a filter it does not know.
- **Orders on hold:** `Update Order Status` ends a hold only if the [Backoffice would show nothing to check](../orders/order-holds.md#release-a-hold). With a warning, for example an open dispute or a missing payment, the step fails, names the warning, and the order stays on hold. To release such orders on purpose, tick **Advanced → Release Holds Despite Warnings**. Changing the status to `Cancelled` is always possible and does the same as cancelling the order in the Backoffice: its stock and prepared shipments are released, and the invoice is cancelled with its last order. A held order whose invoice is cancelled also stays on hold.
- **Reasons that customers can read:** the `Reason` of `Update Order Status`, `Cancel Invoice`, `Process Refund`, and `Cancel Subscription` can appear in emails, webhooks, and at the payment provider. Leave it blank if there is nothing to tell the customer: no text is sent, and an internal note names the automation that changed the order status. For your team, use `Add Invoice Note`.

## Orders & Invoices (6 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.getOrder` | **Get Order** | `Merchello.Orders.Read` | `found` *(default)*, `notFound` | `OrderId` `${...}` | `found`, `orderId`, `invoiceId`, `invoiceNumber`, `warehouseId`, `warehouseName`, `status`, `shippingCost`, `shippingProviderKey`, `shippingServiceName`, `fulfilmentProviderReference`, `lineItems` |
| `merchello.getInvoice` | **Get Invoice** | `Merchello.Orders.Read` | `found` *(default)*, `notFound` | `InvoiceId` `${...}` | `found`, `invoiceId`, `invoiceNumber`, `customerId`, `customerEmail`, `sourceType`, `channel`, `purchaseOrder`, `isCancelled`, `dueDateUtc`, `subTotal`, `discount`, `tax`, `total`, `currencyCode`, `totalInStoreCurrency`, `storeCurrencyCode`, `pricingExchangeRate`, `paymentStatus`, `totalPaid`, `totalRefunded`, `balanceDue`, `balanceDueInStoreCurrency`, `hasActiveDispute`, `maxRiskScore`, `riskLevel`, `orderCount`, `orders`, `dateCreatedUtc` |
| `merchello.searchInvoices` | **Search Invoices** | `Merchello.Orders.Read` | Default | `Search`, `CustomerId`, `PaymentStatus`, `FulfillmentStatus`, `CancellationStatus`, `SourceType`, `DateFromUtc`, `DateToUtc`, `MaxResults` *(clamped to `MaxSearchResults`)* | `totalCount`, `returnedCount`, `hasMore`, `invoices[]` *(ready for Automate `For Each`)* |
| `merchello.updateOrderStatus` | **Update Order Status** | `Merchello.Orders.Write` | Default | `OrderId` `${...}`, `NewStatus` *(dropdown)*, optional `Reason` *(customers can read it, except for `OnHold`: that reason stays with the hold, for staff)*, `AcceptHoldWarnings` *(default `false`, see below)*, `SuppressReTrigger` *(default `true`)* | `orderId`, `previousStatus`, `newStatus`, `changed` *(no-op when already in target status, except that `OnHold` turns a post-purchase or 3PL hold into one that stays until you release it. A shipped or completed order cannot be put on hold. The step fails when Merchello refuses the change)* |
| `merchello.addInvoiceNote` | **Add Invoice Note** | `Merchello.Orders.Write` | Default | `InvoiceId` `${...}`, `Text` `${...}`, `VisibleToCustomer` | `invoiceId`, `text`, `visibleToCustomer`, `authorName`, `dateCreatedUtc` |
| `merchello.cancelInvoice` | **Cancel Invoice** | `Merchello.Orders.Write` | Default | `InvoiceId` `${...}`, `Reason` `${...}`, `SuppressReTrigger` *(default `true`)* | `invoiceId`, `cancelledOrderCount`, `reason` |

## Fulfilment & Shipments (2 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.submitOrderToFulfilment` | **Submit / Retry Fulfilment** | `Merchello.Orders.Fulfil` | `submitted` *(default)*, `failed` | `OrderId` `${...}`, `Mode` (`Submit` / `Retry`), `RequirePaidInvoice` | `orderId`, `submitted`, `mode`, `providerReference`, `orderStatus`, `errorMessage` |
| `merchello.updateShipmentStatus` | **Update Shipment Status** | `Merchello.Orders.Fulfil` | Default | `ShipmentId` `${...}`, `NewStatus` *(dropdown)*, `Carrier`, `TrackingNumber`, `TrackingUrl`, `SuppressReTrigger` *(default `true`)* | `shipmentId`, `orderId`, `status`, `carrier`, `trackingNumber`, `trackingUrl` |

## Customers & Segments (5 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.getCustomer` | **Get Customer** | `Merchello.Customers.Read` | `found` *(default)*, `notFound` | `LookupBy` (`CustomerId`, `Email`, or Umbraco `MemberKey` `${...}`), optional `StoreId` | `found`, `customerId`, `email`, `firstName`, `lastName`, `phone`, `memberKey`, `isFlagged`, `acceptsMarketing`, `taxExempt`, `hasAccountTerms`, `paymentTermsDays`, `creditLimit`, `tags`, `totalOrderCount`, `totalSpendInStoreCurrency`, `dateCreatedUtc` |
| `merchello.checkCustomerSegment` | **Check Customer Segment** | `Merchello.Customers.Read` | `inSegment` *(default)*, `notInSegment` | `CustomerId` `${...}`, `Segment` *(Customer Segment Picker — manual & automated)*, optional `StoreId` | `customerId`, `segmentId`, `segmentName`, `isMember` |
| `merchello.addCustomerTag` | **Add / Remove Customer Tag** | `Merchello.Customers.Write` | Default | `CustomerId` `${...}`, `Tag` `${...}`, `Mode` (`Add`/`Remove`), optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `customerId`, `tag`, `mode`, `changed`, `tags` |
| `merchello.updateCustomerFlags` | **Update Customer Flags** | `Merchello.Customers.Write` | Default | `CustomerId` `${...}`, tri-state `IsFlagged`, `AcceptsMarketing`, `TaxExempt`, `AppendNote`, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `customerId`, `isFlagged`, `acceptsMarketing`, `taxExempt`, `changed` |
| `merchello.manageCustomerSegment` | **Add / Remove Customer Segment Member** | `Merchello.Customers.Write` | Default | `CustomerId` `${...}`, `Manual Customer Segment` *(Manual-Only Segment Picker)*, `Mode` (`Add`/`Remove`), `Notes`, optional `StoreId` | `customerId`, `segmentId`, `segmentName`, `mode` *(validates manual segment)* |

## Inventory & Catalog (5 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.getProductStock` | **Get Product Stock** | `Merchello.Catalog.Read` | `inStock` *(default)*, `lowStock`, `outOfStock` | `ProductId` `${...}`, optional `Warehouse` *(Warehouse Picker)* | `productId`, `warehouseId`, `trackStock`, `totalStock`, `totalReserved`, `totalAvailable`, `effectiveLowStockThreshold`, `stockState`, `warehouses[]` |
| `merchello.adjustStock` | **Adjust / Set Warehouse Stock** | `Merchello.Catalog.Write` | Default | `ProductId` `${...}`, `Warehouse` *(Warehouse Picker)*, `Mode` (`AdjustDelta` / `SetAbsolute`), `Quantity` `${...}`, `Reason`, `SuppressReTrigger` *(default `true`)* | `productId`, `warehouseId`, `mode`, `quantity`, `availableStock` *(preserves `InventoryMovement` audit ledger)* |
| `merchello.getLowStockProducts` | **Get Low Stock Products** | `Merchello.Catalog.Read` | Default | Optional `Warehouse` *(Warehouse Picker)*, `MaxResults` *(clamped to `MaxSearchResults`)* | `warehouseId`, `totalCount`, `returnedCount`, `hasMore`, `products[]` |
| `merchello.rebuildProductFeed` | **Rebuild Product Feed** | `Merchello.Catalog.Write` | `rebuilt` *(default)*, `failed` | `Product Feed` *(Product Feed Picker)* `${...}` | `feedId`, `success`, `productItemCount`, `promotionCount`, `warningCount`, `warnings`, `generatedAtUtc`, `error` |
| `merchello.regenerateDownloadLinks` | **Regenerate Download Links** | `Merchello.Orders.Write` | Default | `InvoiceId` `${...}`, optional `NewExpiryDays` `${...}` | **Zero Secret Tokens:** `invoiceId`, `linkCount`, `fileNames`, `earliestExpiryUtc` |

## Payments & Financial Operations (4 Actions)

!!! warning "Financial Safety Switch"
    `Capture Payment`, `Void Authorization`, and `Process Refund` require **`Merchello:Automate:AllowFinancialMutations = true`** in `appsettings.json`. `Create Payment Link` does not move funds directly and is enabled by default.

| Alias | Display Name | Required Permission & Guardrails | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.capturePayment` | **Capture Payment** | `Merchello.Orders.Write` + **`AllowFinancialMutations = true`** | Default | `PaymentId` `${...}`, optional `Amount` `${...}` (blank: the authorized amount, but no more than the order owes), `IsManualCapture`, optional [`IdempotencyKey`](extending-and-loops.md#payments-inside-a-loop) | `paymentId`, `invoiceId`, `amount`, `currencyCode`, `amountInStoreCurrency`, `storeCurrencyCode`, `transactionId`, `paymentSuccess`, `dateCreatedUtc` |
| `merchello.voidAuthorization` | **Void Authorization** | `Merchello.Orders.Write` + **`AllowFinancialMutations = true`** | Default | `PaymentId` `${...}`, optional `Reason`, `IsManualVoid` | `paymentId`, `invoiceId`, `transactionId`, `reason`, `voidedAtUtc` |
| `merchello.processRefund` | **Process Refund** | `Merchello.Payments.Refund` + **`AllowFinancialMutations = true`** + **`IRefundAuthorizationService` Refund Cap** | Default | `PaymentId` `${...}`, optional `Amount` `${...}`, `Reason` `${...}`, `IsManualRefund`, optional [`IdempotencyKey`](extending-and-loops.md#payments-inside-a-loop) | `refundPaymentId`, `originalPaymentId`, `invoiceId`, `refundAmount`, `currencyCode`, `refundAmountInStoreCurrency`, `storeCurrencyCode`, `reason`, `transactionId`, `isManualRefund`, `refundedAtUtc` |
| `merchello.createPaymentLink` | **Create Payment Link** | `Merchello.Orders.Write` | Default | `InvoiceId` `${...}`, optional `ProviderAlias` *(auto-selects first enabled payment-link provider if blank)* | `invoiceId`, `paymentUrl`, `providerLinkId`, `providerAlias`, `providerDisplayName`, `amount`, `currencyCode`, `createdAtUtc` |

## Discounts, Reporting & Extensibility (3 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.createUniqueDiscountCode` | **Generate Single-Use Discount Code** | `Merchello.Discounts.Write` | Default | `Name`, `CodePrefix`, `ValueType` (`Percentage`/`FixedAmount`), `Value` `${...}`, optional `ExpiresInHours`, `MinimumPurchaseAmount`, `CustomerId` `${...}`, `TotalUsageLimit` *(default `1`)* | `discountId`, `name`, `code`, `valueType`, `value`, `startsAtUtc`, `endsAtUtc` |
| `merchello.getSalesSummary` | **Get Sales Summary** | `Merchello.Reports.Read` | Default | `Period` (`Today`, `Yesterday`, `Last7Days`, `Last30Days`, `Custom`), optional `StartDateUtc` / `EndDateUtc` | `period`, `startDateUtc`, `endDateUtc`, `storeCurrencyCode`, `grossSales`, `grossSalesChangePercent`, `returningCustomerRate`, `ordersFulfilled`, `totalOrders`, `ordersToday`, `itemsOrderedToday`, `ordersFulfilledToday`, `outstandingInvoiceCount`, `overdueInvoiceCount`, `totalOutstandingValue` |
| `merchello.invokeMerchelloAction` | **Invoke Merchello Action** | Target `ActionMetadata.RequiredPermission`, or else the [default of its category](../advanced/actions-system.md#actionmetadata) *(verified at runtime)* | Default | `Merchello Action` *(Server-Side Action Picker)* `${...}`, optional entity GUIDs (`InvoiceId`, `OrderId`, `ProductRootId`, `ProductId`, `CustomerId`, `WarehouseId`, `SupplierId`), optional `StoreId` | `actionKey`, `displayName`, `succeeded`, `message` |

## Custom Statuses, Gift Cards, Draft Orders & Subscriptions (7 Actions)

| Alias | Display Name | Required Permission | Named Outcomes | Key Settings & Bindings | Key Outputs |
| --- | --- | --- | --- | --- | --- |
| `merchello.setOrderCustomStatus` | **Set Order Custom Status** | `Merchello.Orders.Write` | Default | `OrderId` `${...}`, `CustomStatusAliasOrId` `${...}`, `SyncMappedOrderStatus`, optional `Reason` *(for your staff: only on the timeline)*, `SuppressReTrigger` *(default `true`)* | `orderId`, `coreOrderStatus`, `customOrderStatusId`, `customOrderStatusAlias`, `customOrderStatusName`, `orderStayedOnHold` *(`true` when the order is on hold, whoever placed the hold: it then only gets the label, unless the status stands for Cancelled)* |
| `merchello.issueGiftCard` | **Issue Gift Card** | `Merchello.GiftCards.Manage` | Default | `InitialBalance`, `CurrencyCode`, `RecipientEmail` `${...}`, `RecipientName`, `CustomerId`, `PersonalMessage`, optional `ExpiryDays`, `ActivateImmediately`, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `giftCardId`, `maskedCode` *(never exposes raw code or PIN)*, `initialBalance`, `currencyCode`, `status`, `recipientEmail`, `expirationDateUtc` |
| `merchello.createDraftOrderPaymentLink` | **Create Draft Order Payment Link** | `Merchello.Orders.Write` | Default | `DraftOrderId` `${...}`, optional `ExpiresInHours`, `BaseUrl`, `LandingUrl` | `draftOrderId`, `draftNumber`, `paymentLinkUrl`, `expiresAtUtc` |
| `merchello.pauseSubscription` | **Pause Subscription** | `Merchello.Orders.Write` | Default | `SubscriptionId` `${...}`, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `subscriptionId`, `status`, `isPaused` |
| `merchello.resumeSubscription` | **Resume Subscription** | `Merchello.Orders.Write` | Default | `SubscriptionId` `${...}`, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `subscriptionId`, `status`, `isPaused`, `cancelAtPeriodEnd` |
| `merchello.updateSubscriptionQuantity` | **Update Subscription Quantity** | `Merchello.Orders.Write` | Default | `SubscriptionId` `${...}`, `Quantity` `${...}` *(1 to 10,000)*, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `subscriptionId`, `quantity`, `status` |
| `merchello.cancelSubscription` | **Cancel Subscription** | `Merchello.Orders.Write` | Default | `SubscriptionId` `${...}`, `CancelAtPeriodEnd`, optional `Reason`, optional `StoreId`, `SuppressReTrigger` *(default `true`)* | `subscriptionId`, `status`, `cancelAtPeriodEnd` |
