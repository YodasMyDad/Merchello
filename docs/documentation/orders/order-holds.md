---
description: What puts a Merchello order on hold, what staff should check, and how to release the hold or place one by hand.
---

# Orders on Hold

An order that is **On Hold** waits for a decision. It is not sent to a fulfilment provider, no shipment can be created, and its downloads are blocked. Payments, shipments and provider updates that arrive in the meantime are still recorded. A new [custom status](custom-statuses-and-documents.md) changes the label, not the hold.

Open the order in **Merchello → Sales → Orders**. The order panel shows why it is on hold, who placed the hold, when, and what to check.

## What puts an order on hold

| The order says | What happened | How the hold ends |
| --- | --- | --- |
| **Put on hold by** *name* | A member of staff pressed **Put on hold** | Staff release it |
| **The customer disputed a payment** | The payment gateway reported a dispute (chargeback) | Staff release it, also after you win the dispute |
| **A payment arrived after the order was closed, or the customer paid twice** | See [payments that arrive late](../checkout/checkout-flow.md) | Staff release it |
| **The fulfilment provider put it on hold** | Your 3PL reported a hold, for example [ShipBob](../fulfilment/shipbob.md) | The provider reports progress, or staff release it |
| **The customer can still accept an extra offer** | The [post-purchase offer](../upsells/upsells-overview.md) is still open | By itself after a few minutes, or staff release it |
| **It was put on hold automatically** | An automation, an integration, or a [custom status](custom-statuses-and-documents.md) that stands for On Hold | Staff release it |
| **No reason was recorded** | For example, an order that was on hold before you upgraded | Check the timeline, then release it |

## Release a hold

1. Read the reason and the points under **Check this before you release it**.
2. Press **Release hold**. The dialog shows the status the order gets, and says if it is sent to your fulfilment provider at once.
3. Enter a reason and confirm. If there is something to check, the button says **Release anyway**.

You need the permission to edit orders. The reason and your name are saved on the timeline. Customers do not see them.

| Warning | What to do first |
| --- | --- |
| The dispute is still open | Wait for the outcome, or cancel the order. If you ship and lose, you lose the goods and the money |
| The order is not paid in full | Check the balance due. An unpaid order is not sent to a fulfilment provider when you release it |
| Money was paid back | Ask whether the customer still expects the order |
| There is not enough stock | Items reserved for other orders do not count. Order stock, or edit the order. A released order can wait as **Awaiting Stock**. It goes on once its own items are reserved. An order that was paid late also goes on once you have removed the missing items and nothing is left to pay. Until then it can only be on hold, waiting or cancelled |
| A payment for an extra item is not settled yet | Look the payment up at the gateway. See [pending post-purchase payments](../upsells/upsells-overview.md) |
| The customer paid for an extra item that is not on the order | Add the item, or refund that payment |

After the release, everything that waited for it happens once: the order goes to your fulfilment provider, download links are created, gift cards that were not issued yet are issued, and subscriptions that waited because of a late or second payment start.

**Automations:** the `Update Order Status` action releases a hold only if there is nothing to check. Otherwise its step fails and the order stays on hold, unless the merchant ticked [Release Holds Despite Warnings](../automation/actions.md) on that action.

**Two people at once:** only one release counts. If the order changed after you opened it, for example because somebody placed a new hold or the customer opened a dispute, nothing is released and you are asked to reload.

## Put an order on hold yourself

Press **Put on hold** on the order and enter a reason. This works until the order has shipped. On an order with a hold that ends by itself, the button is **Keep on hold**: the hold then stays until staff release it.

- If your fulfilment provider already has the order, a hold in Merchello does not stop them. Contact them as well.
- A [gift card](../products/gift-cards.md#when-a-bought-card-is-issued) that was not issued yet waits until you release the order. A card that was already issued can still be used: suspend it under **Gift Cards** if you need to.
- A hold does not stop subscriptions. One that has already started goes on, and one that waits for a payment still starts when the payment arrives during the hold.
- If you send an email for the **Order Status Changed** topic, the customer gets it. Your reason is not in it.

## For developers

`IOrderHoldService` places, describes and releases holds. The Backoffice uses these routes under `/umbraco/api/v1`, both with the `Merchello.Orders.Write` permission:

| Route | Body | Result |
| --- | --- | --- |
| `POST /orders/{orderId}/hold` | `reason` | `200`, or `400` when the order cannot be held |
| `POST /orders/{orderId}/hold/release` | `holdVersion`, `acknowledgedWarnings`, `reason` | `200`, or `409` when the order changed or has a warning you did not send |

Read `holdVersion` and the warnings from `orders[].hold` in `GET /orders/{invoiceId}`. `IInvoiceService.UpdateOrderStatusAsync()` still works for your own code, but its `Reason` can reach customers by email and webhook, and it does not check the warnings.
