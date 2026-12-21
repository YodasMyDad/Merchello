import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { AuditAction } from "@audit-trail/types/audit-trail.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const AUDIT_ACTION_LIST: readonly AuditAction[] = [
  AuditAction.Created,
  AuditAction.Updated,
  AuditAction.Deleted,
  AuditAction.StatusChanged,
  AuditAction.Activated,
  AuditAction.Deactivated,
  AuditAction.Cancelled,
  AuditAction.Completed,
  AuditAction.PaymentReceived,
  AuditAction.PaymentRefunded,
  AuditAction.PriceChanged,
  AuditAction.DiscountApplied,
  AuditAction.DiscountRemoved,
  AuditAction.StockReserved,
  AuditAction.StockAllocated,
  AuditAction.StockReleased,
  AuditAction.StockAdjusted,
  AuditAction.ShipmentCreated,
  AuditAction.ShipmentUpdated,
  AuditAction.Shipped,
  AuditAction.Delivered,
  AuditAction.Viewed,
  AuditAction.Exported,
  AuditAction.AccessGranted,
  AuditAction.AccessRevoked,
  AuditAction.Custom,
];

const AUDIT_ACTION_LOCALIZATION: Record<AuditAction, { key: string; fallback: string }> = {
  [AuditAction.Created]: { key: "merchelloAuditTrail_actionCreated", fallback: "Created" },
  [AuditAction.Updated]: { key: "merchelloAuditTrail_actionUpdated", fallback: "Updated" },
  [AuditAction.Deleted]: { key: "merchelloAuditTrail_actionDeleted", fallback: "Deleted" },
  [AuditAction.StatusChanged]: { key: "merchelloAuditTrail_actionStatusChanged", fallback: "Status Changed" },
  [AuditAction.Activated]: { key: "merchelloAuditTrail_actionActivated", fallback: "Activated" },
  [AuditAction.Deactivated]: { key: "merchelloAuditTrail_actionDeactivated", fallback: "Deactivated" },
  [AuditAction.Cancelled]: { key: "merchelloAuditTrail_actionCancelled", fallback: "Cancelled" },
  [AuditAction.Completed]: { key: "merchelloAuditTrail_actionCompleted", fallback: "Completed" },
  [AuditAction.PaymentReceived]: { key: "merchelloAuditTrail_actionPaymentReceived", fallback: "Payment Received" },
  [AuditAction.PaymentRefunded]: { key: "merchelloAuditTrail_actionPaymentRefunded", fallback: "Payment Refunded" },
  [AuditAction.PriceChanged]: { key: "merchelloAuditTrail_actionPriceChanged", fallback: "Price Changed" },
  [AuditAction.DiscountApplied]: { key: "merchelloAuditTrail_actionDiscountApplied", fallback: "Discount Applied" },
  [AuditAction.DiscountRemoved]: { key: "merchelloAuditTrail_actionDiscountRemoved", fallback: "Discount Removed" },
  [AuditAction.StockReserved]: { key: "merchelloAuditTrail_actionStockReserved", fallback: "Stock Reserved" },
  [AuditAction.StockAllocated]: { key: "merchelloAuditTrail_actionStockAllocated", fallback: "Stock Allocated" },
  [AuditAction.StockReleased]: { key: "merchelloAuditTrail_actionStockReleased", fallback: "Stock Released" },
  [AuditAction.StockAdjusted]: { key: "merchelloAuditTrail_actionStockAdjusted", fallback: "Stock Adjusted" },
  [AuditAction.ShipmentCreated]: { key: "merchelloAuditTrail_actionShipmentCreated", fallback: "Shipment Created" },
  [AuditAction.ShipmentUpdated]: { key: "merchelloAuditTrail_actionShipmentUpdated", fallback: "Shipment Updated" },
  [AuditAction.Shipped]: { key: "merchelloAuditTrail_actionShipped", fallback: "Shipped" },
  [AuditAction.Delivered]: { key: "merchelloAuditTrail_actionDelivered", fallback: "Delivered" },
  [AuditAction.Viewed]: { key: "merchelloAuditTrail_actionViewed", fallback: "Viewed" },
  [AuditAction.Exported]: { key: "merchelloAuditTrail_actionExported", fallback: "Exported" },
  [AuditAction.AccessGranted]: { key: "merchelloAuditTrail_actionAccessGranted", fallback: "Access Granted" },
  [AuditAction.AccessRevoked]: { key: "merchelloAuditTrail_actionAccessRevoked", fallback: "Access Revoked" },
  [AuditAction.Custom]: { key: "merchelloAuditTrail_actionCustom", fallback: "Custom" },
};

const ENTITY_TYPE_LOCALIZATION: Record<string, { key: string; fallback: string }> = {
  invoice: { key: "merchelloAuditTrail_entityInvoice", fallback: "Invoice" },
  order: { key: "merchelloAuditTrail_entityOrder", fallback: "Order" },
  payment: { key: "merchelloAuditTrail_entityPayment", fallback: "Payment" },
  shipment: { key: "merchelloAuditTrail_entityShipment", fallback: "Shipment" },
  product: { key: "merchelloAuditTrail_entityProduct", fallback: "Product Variant" },
  productroot: { key: "merchelloAuditTrail_entityProductRoot", fallback: "Product" },
  customer: { key: "merchelloAuditTrail_entityCustomer", fallback: "Customer" },
  discount: { key: "merchelloAuditTrail_entityDiscount", fallback: "Discount" },
  subscription: { key: "merchelloAuditTrail_entitySubscription", fallback: "Subscription" },
  sellingplangroup: { key: "merchelloAuditTrail_entitySellingPlanGroup", fallback: "Selling Plan Group" },
  warehouse: { key: "merchelloAuditTrail_entityWarehouse", fallback: "Warehouse" },
  supplier: { key: "merchelloAuditTrail_entitySupplier", fallback: "Supplier" },
  webhooksubscription: { key: "merchelloAuditTrail_entityWebhook", fallback: "Webhook" },
  commerceapikey: { key: "merchelloAuditTrail_entityApiKey", fallback: "API Key" },
  store: { key: "merchelloAuditTrail_entityStore", fallback: "Store" },
  storesettings: { key: "merchelloAuditTrail_entityStoreSettings", fallback: "Store Settings" },
  giftcard: { key: "merchelloAuditTrail_entityGiftCard", fallback: "Gift Card" },
  return: { key: "merchelloAuditTrail_entityReturn", fallback: "Return" },
  review: { key: "merchelloAuditTrail_entityReview", fallback: "Review" },
  productfeed: { key: "merchelloAuditTrail_entityProductFeed", fallback: "Product Feed" },
  emailconfiguration: { key: "merchelloAuditTrail_entityEmailTemplate", fallback: "Email Template" },
  abandonedcheckout: { key: "merchelloAuditTrail_entityAbandonedCheckout", fallback: "Abandoned Checkout" },
  datasync: { key: "merchelloAuditTrail_entityDataSync", fallback: "Data Sync" },
};

const SOURCE_LOCALIZATION: Record<string, { key: string; fallback: string }> = {
  backoffice: { key: "merchelloAuditTrail_sourceBackoffice", fallback: "Backoffice" },
  storefront: { key: "merchelloAuditTrail_sourceStorefront", fallback: "Storefront" },
  apikey: { key: "merchelloAuditTrail_sourceApiKey", fallback: "API Key" },
  webhook: { key: "merchelloAuditTrail_sourceWebhook", fallback: "Webhook" },
  backgroundjob: { key: "merchelloAuditTrail_sourceBackgroundJob", fallback: "Background Job" },
  mcp: { key: "merchelloAuditTrail_sourceMcp", fallback: "MCP" },
  ucp: { key: "merchelloAuditTrail_sourceUcp", fallback: "UCP" },
  system: { key: "merchelloAuditTrail_systemActor", fallback: "System" },
};

function humanizeIdentifier(value: string): string {
  return value
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/[_-]+/g, " ")
    .trim();
}

export function localizeAuditAction(
  host: UmbControllerHost,
  action: AuditAction,
  fallbackLabel?: string,
): string {
  const entry = AUDIT_ACTION_LOCALIZATION[action];
  if (entry) {
    return localizeTerm(host, entry.key, entry.fallback);
  }
  return fallbackLabel || String(action);
}

export function localizeAuditEntityType(host: UmbControllerHost, entityType: string): string {
  const normalized = entityType.trim().toLowerCase();
  const entry = ENTITY_TYPE_LOCALIZATION[normalized];
  if (entry) {
    return localizeTerm(host, entry.key, entry.fallback);
  }
  return humanizeIdentifier(entityType);
}

export function localizeAuditSource(host: UmbControllerHost, source: string): string {
  const normalized = source.trim().toLowerCase();
  const entry = SOURCE_LOCALIZATION[normalized];
  if (entry) {
    return localizeTerm(host, entry.key, entry.fallback);
  }
  return humanizeIdentifier(source);
}
