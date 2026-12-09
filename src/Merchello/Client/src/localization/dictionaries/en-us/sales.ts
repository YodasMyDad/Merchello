import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { SalesDictionary } from "@localization/dictionaries/en/sales.js";

/**
 * US English (`en-US`) delta overrides for Merchello Sales & Analytics dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const salesEnUs: PartialDictionaryOf<SalesDictionary> = {
  merchelloOrders: {
    statusFulfilmentFailed: "Fulfillment Failed",
    searchPlaceholder: "Search orders by invoice #, name, ZIP / postal code, or email...",
    invoiceCancelledHeadline: "Invoice Canceled",
    cancelledOn: "Canceled on %0%",
    cancelledOnBy: "Canceled on %0% by %1%",
    invoiceHasBeenCancelled: "This invoice has been canceled",
    invoiceHasBeenCancelledBy: "This invoice has been canceled by %0%",
    retryFulfilmentLabel: "Retry fulfillment",
    retryFulfilment: "Retry Fulfillment",
    orderSubmittedToFulfilment: "Order submitted to fulfillment provider.",
    fulfilmentResubmitted: "Fulfillment Resubmitted",
    fulfil: "Fulfill",
    cityRequired: "City is required",
    postcodeRequired: "ZIP / Postal code is required",
    cancelledOrdersCountSingular: "%0% order canceled and stock released.",
    cancelledOrdersCountPlural: "%0% orders canceled and stock released.",
    invoiceHasBeenCancelledPeriod: "Invoice has been canceled.",
    cannotEditCancelledTooltip: "Canceled invoices cannot be edited",
    paymentLinkUnavailableCancelled: "Payment links are unavailable for canceled invoices.",
    voidAuthorisationHeadline: "Void Payment Authorization",
    voidAuthorisationConfirm:
      "Release the authorized hold of %0%? Funds will not be captured and this cannot be undone.",
    voidAuthorisationConfirmButton: "Void Authorization",
    authorisationVoided: "Authorization Voided",
    authorisationVoidedMessage: "The payment authorization has been released.",
    capturedMeta: "Captured %0% (authorized %1%)",
    voidAuthorisationLabel: "Void authorization",
    totalAuthorisedAwaitingCapture: "Total Authorized (Awaiting Capture)",
    shipmentCancelled: "Shipment canceled",
    orderHasBeenCancelled: "This order has been canceled.",
    fulfilOrderHeadline: "Fulfill Order %0%",
    fulfilOrderHeadlineGeneric: "Fulfill Order",
    allItemsAssignedDescription:
      "All items are in shipments being prepared. Mark shipments as shipped to complete fulfillment.",
    cancelInvoiceBullet1: "Mark the invoice as canceled",
    cancellationReasonPlaceholder: "Enter the reason for canceling this invoice...",
    creditLimitWarningMessage: "Customer has %0% outstanding of %1% limit (%2%% utilized)",
    billingRegionLabel: "Billing state or province",
    shippingRegionLabel: "Shipping state or province",
    statementAgeingInfo:
      "The statement includes an aging summary showing current and overdue amounts.",
    statementAgeingInfoWithCurrency:
      "The statement includes an aging summary showing current and overdue amounts denominated in %0% (or store currency for mixed-currency accounts).",
    methodCheque: "Check",
    referenceNumberPlaceholder: "Check number, bank transfer reference, etc.",
    catalogueMultiCurrencyPricingNote:
      "Catalog prices are shown in %0% and will be converted to %1% at the locked order rate.",
  },
  merchelloDraftOrders: {
    draftCancelled: "Draft canceled",
    draftCancelledMessage: "The draft order has been canceled.",
  },
  merchelloSubscriptions: {
    cancelledHeadline: "Subscription canceled",
    cancelledImmediatelyMessage: "The subscription has been canceled immediately.",
  },
  merchelloOutstanding: {
    methodCheque: "Check",
  },
  merchelloAbandoned: {
    disabledBannerMessage:
      "Enable it in Store Settings > Checkout to track abandoned carts and send recovery emails.",
    noEmailsBannerMessage:
      "Abandoned checkouts are being tracked, but automated recovery emails will not be sent until at least one abandoned cart email configuration is enabled.",
    basketItems: "Cart Items",
    basketUnavailable: "Cart no longer available",
  },
};
