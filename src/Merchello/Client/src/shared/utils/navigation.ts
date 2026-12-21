/**
 * Shared navigation utilities for generating Umbraco backoffice URLs.
 *
 * IMPORTANT: All paths are RELATIVE (e.g., "section/merchello/...") to work with
 * Umbraco's SPA router. Never use absolute paths with "/umbraco/" prefix as that
 * causes full page reloads.
 *
 * Two patterns for navigation:
 * 1. href attributes (preferred): Use get*Href() functions
 *    html`<a href=${getOrderDetailHref(id)}>View</a>`
 *
 * 2. Programmatic navigation: Use navigateTo*() functions
 *    navigateToOrderDetail(id);
 */

/** Base path for all Merchello URLs (relative path for SPA routing) */
export const MERCHELLO_SECTION_PATH = "section/merchello";

/**
 * Generate a relative URL path for a Merchello workspace.
 * @param entityType - The entity type (e.g., "merchello-order", "merchello-product")
 * @param routePath - The route path within the workspace (e.g., "edit/123")
 */
export function getMerchelloWorkspaceHref(entityType: string, routePath: string): string {
  return `${MERCHELLO_SECTION_PATH}/workspace/${entityType}/${routePath}`;
}

/**
 * Navigate programmatically to a Merchello workspace using SPA routing.
 * Uses history.pushState() to avoid full page reloads.
 */
export function navigateToMerchelloWorkspace(entityType: string, routePath: string): void {
  history.pushState({}, "", getMerchelloWorkspaceHref(entityType, routePath));
}

/** Entity type for orders workspace (list and detail share same type for tree selection) */
export const ORDERS_ENTITY_TYPE = "merchello-orders";

/**
 * Generate the URL to view/edit an order detail.
 * Use this in href attributes on links/buttons.
 */
export function getOrderDetailHref(orderId: string): string {
  return getMerchelloWorkspaceHref(ORDERS_ENTITY_TYPE, `edit/orders/${orderId}`);
}

/**
 * Navigate programmatically to an order detail page using SPA routing.
 */
export function navigateToOrderDetail(orderId: string): void {
  navigateToMerchelloWorkspace(ORDERS_ENTITY_TYPE, `edit/orders/${orderId}`);
}

/**
 * Generate the URL to the orders list.
 */
export function getOrdersListHref(): string {
  return getMerchelloWorkspaceHref(ORDERS_ENTITY_TYPE, "edit/orders");
}

/**
 * Navigate programmatically to the orders list using SPA routing.
 */
export function navigateToOrdersList(): void {
  navigateToMerchelloWorkspace(ORDERS_ENTITY_TYPE, "edit/orders");
}

/** Entity type for draft orders workspace */
export const DRAFT_ORDERS_ENTITY_TYPE = "merchello-draft-orders";

/**
 * Generate the URL to the draft orders workspace (optionally pre-selecting a draft by ID).
 */
export function getDraftOrdersListHref(draftId?: string): string {
  const base = getMerchelloWorkspaceHref(DRAFT_ORDERS_ENTITY_TYPE, "edit/draft-orders");
  return draftId ? `${base}?draftId=${encodeURIComponent(draftId)}` : base;
}

/**
 * Navigate programmatically to the draft orders workspace, optionally opening a specific draft order.
 */
export function navigateToDraftOrder(draftId?: string): void {
  history.pushState({}, "", getDraftOrdersListHref(draftId));
}

/** Entity type for returns workspace (list and detail share same type for tree selection) */
export const RETURNS_ENTITY_TYPE = "merchello-returns";

/**
 * Generate the URL to view/edit a return (RMA) detail.
 */
export function getReturnDetailHref(returnId: string): string {
  return getMerchelloWorkspaceHref(RETURNS_ENTITY_TYPE, `edit/returns/${returnId}`);
}

/**
 * Navigate programmatically to a return detail page using SPA routing.
 */
export function navigateToReturnDetail(returnId: string): void {
  navigateToMerchelloWorkspace(RETURNS_ENTITY_TYPE, `edit/returns/${returnId}`);
}

/**
 * Generate the URL to the returns list.
 */
export function getReturnsListHref(): string {
  return getMerchelloWorkspaceHref(RETURNS_ENTITY_TYPE, "edit/returns");
}

/**
 * Navigate programmatically to the returns list using SPA routing.
 */
export function navigateToReturnsList(): void {
  navigateToMerchelloWorkspace(RETURNS_ENTITY_TYPE, "edit/returns");
}

/** Entity type for outstanding workspace */
export const OUTSTANDING_ENTITY_TYPE = "merchello-outstanding";

/** Optional query parameters when navigating to the outstanding invoices list */
export interface OutstandingListNavigationParams {
  customerId?: string;
  accountCustomersOnly?: boolean;
}

/**
 * Generate the URL to the outstanding invoices list.
 */
export function getOutstandingListHref(params?: OutstandingListNavigationParams): string {
  const base = getMerchelloWorkspaceHref(OUTSTANDING_ENTITY_TYPE, "edit/outstanding");
  if (!params) return base;

  const query = new URLSearchParams();
  if (params.customerId) {
    query.set("customerId", params.customerId);
  }
  if (params.accountCustomersOnly !== undefined) {
    query.set("accountCustomersOnly", String(params.accountCustomersOnly));
  }

  const queryString = query.toString();
  return queryString ? `${base}?${queryString}` : base;
}

/**
 * Navigate programmatically to the outstanding invoices list using SPA routing.
 */
export function navigateToOutstandingList(params?: OutstandingListNavigationParams): void {
  history.pushState({}, "", getOutstandingListHref(params));
}

/** Entity type for products workspace (list and detail share same type for tree selection) */
export const PRODUCTS_ENTITY_TYPE = "merchello-products";

/**
 * Generate the URL to view/edit a product detail.
 * Use this in href attributes on links/buttons.
 */
export function getProductDetailHref(productId: string): string {
  return getMerchelloWorkspaceHref(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}`);
}

export function getProductVariantsTabHref(productId: string): string {
  return getMerchelloWorkspaceHref(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}/tab/variants`);
}

export function getProductSeoTabHref(productId: string): string {
  return getMerchelloWorkspaceHref(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}/tab/seo`);
}

/**
 * Navigate programmatically to a product detail page using SPA routing.
 */
export function navigateToProductDetail(productId: string): void {
  navigateToMerchelloWorkspace(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}`);
}

/**
 * Generate the URL to the products list.
 */
export function getProductsListHref(): string {
  return getMerchelloWorkspaceHref(PRODUCTS_ENTITY_TYPE, "edit/products");
}

/**
 * Navigate programmatically to the products list using SPA routing.
 */
export function navigateToProductsList(): void {
  navigateToMerchelloWorkspace(PRODUCTS_ENTITY_TYPE, "edit/products");
}

/** Entity type for dedicated cross-location inventory workspace */
export const INVENTORY_ENTITY_TYPE = "merchello-inventory";

/** Generate the URL to the dedicated Inventory workspace */
export function getInventoryListHref(): string {
  return getMerchelloWorkspaceHref(INVENTORY_ENTITY_TYPE, "edit/inventory");
}

/** Generate the URL to the Inventory Movement History view */
export function getInventoryMovementsHref(): string {
  return getMerchelloWorkspaceHref(INVENTORY_ENTITY_TYPE, "edit/inventory/view/movements");
}

/** Generate the URL to the Back-in-Stock Waitlist view within Inventory */
export function getInventoryWaitlistHref(): string {
  return getMerchelloWorkspaceHref(INVENTORY_ENTITY_TYPE, "edit/inventory/view/waitlist");
}

/** Navigate programmatically to the dedicated Inventory workspace */
export function navigateToInventoryList(): void {
  navigateToMerchelloWorkspace(INVENTORY_ENTITY_TYPE, "edit/inventory");
}

/** Entity type for filters workspace */
export const FILTERS_ENTITY_TYPE = "merchello-filters";

/**
 * Generate the URL to the filters list.
 */
export function getFiltersListHref(): string {
  return getMerchelloWorkspaceHref(FILTERS_ENTITY_TYPE, "edit/filters");
}

/**
 * Navigate programmatically to the filters list using SPA routing.
 */
export function navigateToFiltersList(): void {
  navigateToMerchelloWorkspace(FILTERS_ENTITY_TYPE, "edit/filters");
}

/** Entity type for collections workspace (list and detail share same type for tree selection) */
export const COLLECTIONS_ENTITY_TYPE = "merchello-collections";

export function getCollectionsListHref(): string {
  return getMerchelloWorkspaceHref(COLLECTIONS_ENTITY_TYPE, "edit/collections");
}

export function navigateToCollectionsList(): void {
  navigateToMerchelloWorkspace(COLLECTIONS_ENTITY_TYPE, "edit/collections");
}

export function getCollectionDetailHref(collectionId: string): string {
  return getMerchelloWorkspaceHref(COLLECTIONS_ENTITY_TYPE, `edit/collections/${collectionId}`);
}

export function navigateToCollectionDetail(collectionId: string): void {
  navigateToMerchelloWorkspace(COLLECTIONS_ENTITY_TYPE, `edit/collections/${collectionId}`);
}

export function replaceToCollectionDetail(collectionId: string): void {
  history.replaceState(window.history.state, "", getCollectionDetailHref(collectionId));
}

export function getCollectionCreateHref(): string {
  return getMerchelloWorkspaceHref(COLLECTIONS_ENTITY_TYPE, "edit/collections/create");
}

export function navigateToCollectionCreate(): void {
  navigateToMerchelloWorkspace(COLLECTIONS_ENTITY_TYPE, "edit/collections/create");
}

/**
 * Generate the URL to view/edit a product variant detail.
 * Use this in href attributes on links/buttons.
 */
export function getVariantDetailHref(productId: string, variantId: string): string {
  return getMerchelloWorkspaceHref(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}/variant/${variantId}`);
}

/**
 * Navigate programmatically to a product variant detail page using SPA routing.
 */
export function navigateToVariantDetail(productId: string, variantId: string): void {
  navigateToMerchelloWorkspace(PRODUCTS_ENTITY_TYPE, `edit/products/${productId}/variant/${variantId}`);
}

/** Entity type for warehouses workspace (list and detail share same type for tree selection) */
export const WAREHOUSES_ENTITY_TYPE = "merchello-warehouses";

/**
 * Generate the URL to view/edit a warehouse detail.
 * Use this in href attributes on links/buttons.
 */
export function getWarehouseDetailHref(warehouseId: string): string {
  return getMerchelloWorkspaceHref(WAREHOUSES_ENTITY_TYPE, `edit/warehouses/${warehouseId}`);
}

/**
 * Generate the URL to create a new warehouse.
 */
export function getWarehouseCreateHref(): string {
  return getMerchelloWorkspaceHref(WAREHOUSES_ENTITY_TYPE, "edit/warehouses/create");
}

/**
 * Navigate programmatically to a warehouse detail page using SPA routing.
 */
export function navigateToWarehouseDetail(warehouseId: string): void {
  navigateToMerchelloWorkspace(WAREHOUSES_ENTITY_TYPE, `edit/warehouses/${warehouseId}`);
}

/**
 * Replace current URL with warehouse detail page (no browser history entry).
 */
export function replaceToWarehouseDetail(warehouseId: string): void {
  history.replaceState(window.history.state, "", getWarehouseDetailHref(warehouseId));
}

/**
 * Navigate programmatically to create a new warehouse.
 */
export function navigateToWarehouseCreate(): void {
  navigateToMerchelloWorkspace(WAREHOUSES_ENTITY_TYPE, "edit/warehouses/create");
}

/**
 * Generate the URL to the warehouses list.
 */
export function getWarehousesListHref(): string {
  return getMerchelloWorkspaceHref(WAREHOUSES_ENTITY_TYPE, "edit/warehouses");
}

/**
 * Navigate programmatically to the warehouses list using SPA routing.
 */
export function navigateToWarehousesList(): void {
  navigateToMerchelloWorkspace(WAREHOUSES_ENTITY_TYPE, "edit/warehouses");
}

/** Entity type for suppliers workspace (list and detail share same type for tree selection) */
export const SUPPLIERS_ENTITY_TYPE = "merchello-suppliers";

/**
 * Generate the URL to view/edit a supplier detail.
 * Use this in href attributes on links/buttons.
 */
export function getSupplierDetailHref(supplierId: string): string {
  return getMerchelloWorkspaceHref(SUPPLIERS_ENTITY_TYPE, `edit/suppliers/${supplierId}`);
}

/**
 * Generate the URL to create a new supplier.
 */
export function getSupplierCreateHref(): string {
  return getMerchelloWorkspaceHref(SUPPLIERS_ENTITY_TYPE, "edit/suppliers/create");
}

/**
 * Navigate programmatically to a supplier detail page using SPA routing.
 */
export function navigateToSupplierDetail(supplierId: string): void {
  navigateToMerchelloWorkspace(SUPPLIERS_ENTITY_TYPE, `edit/suppliers/${supplierId}`);
}

/**
 * Navigate programmatically to create a new supplier.
 */
export function navigateToSupplierCreate(): void {
  navigateToMerchelloWorkspace(SUPPLIERS_ENTITY_TYPE, "edit/suppliers/create");
}

/**
 * Generate the URL to the suppliers list.
 */
export function getSuppliersListHref(): string {
  return getMerchelloWorkspaceHref(SUPPLIERS_ENTITY_TYPE, "edit/suppliers");
}

/**
 * Navigate programmatically to the suppliers list using SPA routing.
 */
export function navigateToSuppliersList(): void {
  navigateToMerchelloWorkspace(SUPPLIERS_ENTITY_TYPE, "edit/suppliers");
}

/** Entity type for customers workspace (list, customer detail, and segment detail share same type for tree selection) */
export const CUSTOMERS_ENTITY_TYPE = "merchello-customers";

/**
 * Generate the URL to the customers list.
 */
export function getCustomersListHref(): string {
  return getMerchelloWorkspaceHref(CUSTOMERS_ENTITY_TYPE, "edit/customers");
}

/**
 * Navigate programmatically to the customers list using SPA routing.
 */
export function navigateToCustomersList(): void {
  navigateToMerchelloWorkspace(CUSTOMERS_ENTITY_TYPE, "edit/customers");
}

/**
 * Generate the URL to view/edit a customer profile detail.
 * Nested under edit/customers/customer/:id so it never collides with view/list or view/segments.
 */
export function getCustomerDetailHref(customerId: string): string {
  return getMerchelloWorkspaceHref(CUSTOMERS_ENTITY_TYPE, `edit/customers/customer/${customerId}`);
}

/**
 * Navigate programmatically to a customer profile detail page using SPA routing.
 */
export function navigateToCustomerDetail(customerId: string): void {
  navigateToMerchelloWorkspace(CUSTOMERS_ENTITY_TYPE, `edit/customers/customer/${customerId}`);
}

/**
 * Generate the URL to view/edit a customer segment detail.
 * Use this in href attributes on links/buttons.
 */
export function getSegmentDetailHref(segmentId: string): string {
  return getMerchelloWorkspaceHref(CUSTOMERS_ENTITY_TYPE, `edit/customers/segment/${segmentId}`);
}

/**
 * Generate the URL to create a new customer segment.
 */
export function getSegmentCreateHref(): string {
  return getMerchelloWorkspaceHref(CUSTOMERS_ENTITY_TYPE, "edit/customers/segment/create");
}

/**
 * Navigate programmatically to a customer segment detail page using SPA routing.
 */
export function navigateToSegmentDetail(segmentId: string): void {
  navigateToMerchelloWorkspace(CUSTOMERS_ENTITY_TYPE, `edit/customers/segment/${segmentId}`);
}

/**
 * Replace current history entry with a customer segment detail URL (used after creating a new segment).
 */
export function replaceToSegmentDetail(segmentId: string): void {
  history.replaceState(window.history.state, "", getSegmentDetailHref(segmentId));
}

/**
 * Navigate programmatically to create a new customer segment.
 */
export function navigateToSegmentCreate(): void {
  navigateToMerchelloWorkspace(CUSTOMERS_ENTITY_TYPE, "edit/customers/segment/create");
}

/**
 * Generate the URL to the customer segments list (within Customers workspace).
 */
export function getSegmentsListHref(): string {
  return getMerchelloWorkspaceHref(CUSTOMERS_ENTITY_TYPE, "edit/customers/view/segments");
}

/**
 * Navigate programmatically to the customer segments list using SPA routing.
 */
export function navigateToSegmentsList(): void {
  navigateToMerchelloWorkspace(CUSTOMERS_ENTITY_TYPE, "edit/customers/view/segments");
}

// ============================================
// Discount Navigation
// ============================================

/** Entity type for discounts workspace (list and detail share same type for tree selection) */
export const DISCOUNTS_ENTITY_TYPE = "merchello-discounts";

/**
 * Generate the URL to view/edit a discount detail.
 * Use this in href attributes on links/buttons.
 */
export function getDiscountDetailHref(discountId: string): string {
  return getMerchelloWorkspaceHref(DISCOUNTS_ENTITY_TYPE, `edit/discounts/${discountId}`);
}

/**
 * Generate the URL to create a new discount with the specified category.
 */
export function getDiscountCreateHref(category: number): string {
  return getMerchelloWorkspaceHref(DISCOUNTS_ENTITY_TYPE, `edit/discounts/create?category=${category}`);
}

/**
 * Navigate programmatically to a discount detail page using SPA routing.
 */
export function navigateToDiscountDetail(discountId: string): void {
  navigateToMerchelloWorkspace(DISCOUNTS_ENTITY_TYPE, `edit/discounts/${discountId}`);
}

/**
 * Replace current URL with discount detail page (no browser history entry).
 * Use after creating a new discount to switch from /create to /edit/{id}.
 */
export function replaceToDiscountDetail(discountId: string): void {
  history.replaceState(window.history.state, "", getDiscountDetailHref(discountId));
}

/**
 * Navigate programmatically to create a new discount with the specified category.
 */
export function navigateToDiscountCreate(category: string): void {
  navigateToMerchelloWorkspace(DISCOUNTS_ENTITY_TYPE, `edit/discounts/create?category=${category}`);
}

/**
 * Generate the URL to the discounts list.
 */
export function getDiscountsListHref(): string {
  return getMerchelloWorkspaceHref(DISCOUNTS_ENTITY_TYPE, "edit/discounts");
}

/**
 * Navigate programmatically to the discounts list using SPA routing.
 */
export function navigateToDiscountsList(): void {
  navigateToMerchelloWorkspace(DISCOUNTS_ENTITY_TYPE, "edit/discounts");
}

// ============================================
// Product Feed Navigation
// ============================================

/** Entity type for product feed workspace (list and detail share same type for tree selection) */
export const PRODUCT_FEEDS_ENTITY_TYPE = "merchello-product-feed";

/**
 * Generate the URL to view/edit a product feed detail.
 */
export function getProductFeedDetailHref(feedId: string): string {
  return getMerchelloWorkspaceHref(PRODUCT_FEEDS_ENTITY_TYPE, `edit/product-feeds/${feedId}`);
}

/**
 * Generate the URL to create a new product feed.
 */
export function getProductFeedCreateHref(): string {
  return getMerchelloWorkspaceHref(PRODUCT_FEEDS_ENTITY_TYPE, "edit/product-feeds/create");
}

/**
 * Generate the URL to the product feeds list.
 */
export function getProductFeedsListHref(): string {
  return getMerchelloWorkspaceHref(PRODUCT_FEEDS_ENTITY_TYPE, "edit/product-feeds");
}

/**
 * Navigate programmatically to a product feed detail page.
 */
export function navigateToProductFeedDetail(feedId: string): void {
  navigateToMerchelloWorkspace(PRODUCT_FEEDS_ENTITY_TYPE, `edit/product-feeds/${feedId}`);
}

/**
 * Navigate programmatically to create a new product feed.
 */
export function navigateToProductFeedCreate(): void {
  navigateToMerchelloWorkspace(PRODUCT_FEEDS_ENTITY_TYPE, "edit/product-feeds/create");
}

/**
 * Replace current URL with product feed detail page (no browser history entry).
 */
export function replaceToProductFeedDetail(feedId: string): void {
  history.replaceState(window.history.state, "", getProductFeedDetailHref(feedId));
}

/**
 * Navigate programmatically to the product feeds list.
 */
export function navigateToProductFeedsList(): void {
  navigateToMerchelloWorkspace(PRODUCT_FEEDS_ENTITY_TYPE, "edit/product-feeds");
}

// ============================================
// Email Navigation
// ============================================

/** Entity type for emails workspace (list and detail share same type for tree selection) */
export const EMAILS_ENTITY_TYPE = "merchello-emails";

/**
 * Generate the URL to view/edit an email configuration detail.
 * Use this in href attributes on links/buttons.
 */
export function getEmailDetailHref(emailId: string): string {
  return getMerchelloWorkspaceHref(EMAILS_ENTITY_TYPE, `edit/emails/${emailId}`);
}

/**
 * Generate the URL to create a new email configuration.
 */
export function getEmailCreateHref(): string {
  return getMerchelloWorkspaceHref(EMAILS_ENTITY_TYPE, "edit/emails/create");
}

/**
 * Navigate programmatically to an email configuration detail page using SPA routing.
 */
export function navigateToEmailDetail(emailId: string): void {
  navigateToMerchelloWorkspace(EMAILS_ENTITY_TYPE, `edit/emails/${emailId}`);
}

/**
 * Navigate programmatically to create a new email configuration.
 */
export function navigateToEmailCreate(): void {
  navigateToMerchelloWorkspace(EMAILS_ENTITY_TYPE, "edit/emails/create");
}

/**
 * Generate the URL to the emails list.
 */
export function getEmailsListHref(): string {
  return getMerchelloWorkspaceHref(EMAILS_ENTITY_TYPE, "edit/emails");
}

/**
 * Navigate programmatically to the emails list using SPA routing.
 */
export function navigateToEmailsList(): void {
  navigateToMerchelloWorkspace(EMAILS_ENTITY_TYPE, "edit/emails");
}

// ============================================
// Webhook Navigation
// ============================================

/** Entity type for webhooks workspace (list and detail share same type for tree selection) */
export const WEBHOOKS_ENTITY_TYPE = "merchello-webhooks";

/**
 * Generate the URL to view/edit a webhook subscription detail.
 */
export function getWebhookDetailHref(webhookId: string): string {
  return getMerchelloWorkspaceHref(WEBHOOKS_ENTITY_TYPE, `edit/webhooks/${webhookId}`);
}

/**
 * Navigate programmatically to a webhook subscription detail page using SPA routing.
 */
export function navigateToWebhookDetail(webhookId: string): void {
  navigateToMerchelloWorkspace(WEBHOOKS_ENTITY_TYPE, `edit/webhooks/${webhookId}`);
}

/**
 * Generate the URL to the webhooks list.
 */
export function getWebhooksListHref(): string {
  return getMerchelloWorkspaceHref(WEBHOOKS_ENTITY_TYPE, "edit/webhooks");
}

/**
 * Navigate programmatically to the webhooks list using SPA routing.
 */
export function navigateToWebhooksList(): void {
  navigateToMerchelloWorkspace(WEBHOOKS_ENTITY_TYPE, "edit/webhooks");
}

// ============================================
// API Keys & Audit Trail Navigation
// ============================================

export const API_KEYS_ENTITY_TYPE = "merchello-api-keys";
export const AUDIT_TRAIL_ENTITY_TYPE = "merchello-audit-trail";
export const GIFT_CARDS_ENTITY_TYPE = "merchello-gift-cards";

export interface GiftCardsListNavigationParams {
  customerId?: string;
  cardType?: string | number;
  giftCardId?: string;
}

export function getGiftCardsListHref(params?: GiftCardsListNavigationParams): string {
  const base = getMerchelloWorkspaceHref(GIFT_CARDS_ENTITY_TYPE, "edit/gift-cards");
  if (!params) return base;

  const query = new URLSearchParams();
  if (params.customerId) query.set("customerId", params.customerId);
  if (params.cardType !== undefined && params.cardType !== "") query.set("cardType", String(params.cardType));
  if (params.giftCardId) query.set("giftCardId", params.giftCardId);

  const qs = query.toString();
  return qs ? `${base}?${qs}` : base;
}

export function getApiKeysListHref(): string {
  return getMerchelloWorkspaceHref(API_KEYS_ENTITY_TYPE, "edit/api-keys");
}

export function navigateToApiKeysList(): void {
  navigateToMerchelloWorkspace(API_KEYS_ENTITY_TYPE, "edit/api-keys");
}

export interface AuditTrailNavigationParams {
  searchTerm?: string;
  entityType?: string;
}

export function getAuditTrailHref(params?: AuditTrailNavigationParams): string {
  const base = getMerchelloWorkspaceHref(AUDIT_TRAIL_ENTITY_TYPE, "edit/audit-trail");
  if (!params) return base;

  const query = new URLSearchParams();
  if (params.searchTerm) query.set("searchTerm", params.searchTerm);
  if (params.entityType) query.set("entityType", params.entityType);

  const qs = query.toString();
  return qs ? `${base}?${qs}` : base;
}

export function navigateToAuditTrail(params?: AuditTrailNavigationParams): void {
  history.pushState({}, "", getAuditTrailHref(params));
}

/**
 * Resolves a navigable backoffice workspace href for a given audit entity if a dedicated
 * detail workspace exists, otherwise returns null.
 */
export function getAuditEntityHref(
  entityType: string,
  entityId: string,
  parentEntityType?: string | null,
  parentEntityId?: string | null,
): string | null {
  if (!entityId || entityId === "00000000-0000-0000-0000-000000000000") {
    return null;
  }

  switch (entityType) {
    case "Invoice":
      return getOrderDetailHref(entityId);
    case "Order":
    case "Payment":
    case "Shipment":
      if (parentEntityType === "Invoice" && parentEntityId) {
        return getOrderDetailHref(parentEntityId);
      }
      return null;
    case "Return":
      return getReturnDetailHref(entityId);
    case "ProductRoot":
      return getProductDetailHref(entityId);
    case "Product":
      return parentEntityType === "ProductRoot" && parentEntityId ? getProductDetailHref(parentEntityId) : null;
    case "Customer":
      return getCustomerDetailHref(entityId);
    case "Discount":
      return getDiscountDetailHref(entityId);
    case "DraftOrder":
      return getDraftOrdersListHref(entityId);
    case "WebhookSubscription":
      return getWebhookDetailHref(entityId);
    case "CommerceApiKey":
      return getApiKeysListHref();
    case "StoreSettings":
      return getStoreSettingsHref();
    case "Warehouse":
      return getWarehouseDetailHref(entityId);
    case "Supplier":
      return getSupplierDetailHref(entityId);
    case "EmailConfiguration":
      return getEmailDetailHref(entityId);
    case "Store":
      return getStoresListHref();
    case "ProductFeed":
      return getProductFeedDetailHref(entityId);
    case "Subscription":
      return getSubscriptionsListHref("subscriptions", entityId);
    default:
      return null;
  }
}

// ============================================
// Upsell Navigation
// ============================================

/** Entity type for upsells workspace (list and detail share same type for tree selection) */
export const UPSELLS_ENTITY_TYPE = "merchello-upsells";

/**
 * Generate the URL to view/edit an upsell detail.
 */
export function getUpsellDetailHref(upsellId: string): string {
  return getMerchelloWorkspaceHref(UPSELLS_ENTITY_TYPE, `edit/upsells/${upsellId}`);
}

/**
 * Generate the URL to create a new upsell.
 */
export function getUpsellCreateHref(): string {
  return getMerchelloWorkspaceHref(UPSELLS_ENTITY_TYPE, "edit/upsells/create");
}

/**
 * Navigate programmatically to an upsell detail page using SPA routing.
 */
export function navigateToUpsellDetail(upsellId: string): void {
  navigateToMerchelloWorkspace(UPSELLS_ENTITY_TYPE, `edit/upsells/${upsellId}`);
}

/**
 * Replace current URL with upsell detail page (no browser history entry).
 */
export function replaceToUpsellDetail(upsellId: string): void {
  history.replaceState(window.history.state, "", getUpsellDetailHref(upsellId));
}

/**
 * Navigate programmatically to create a new upsell.
 */
export function navigateToUpsellCreate(): void {
  navigateToMerchelloWorkspace(UPSELLS_ENTITY_TYPE, "edit/upsells/create");
}

/**
 * Generate the URL to the upsells list.
 */
export function getUpsellsListHref(): string {
  return getMerchelloWorkspaceHref(UPSELLS_ENTITY_TYPE, "edit/upsells");
}

/**
 * Navigate programmatically to the upsells list using SPA routing.
 */
export function navigateToUpsellsList(): void {
  navigateToMerchelloWorkspace(UPSELLS_ENTITY_TYPE, "edit/upsells");
}

// ============================================
// Setup, Settings, Shipping & Providers Navigation
// ============================================

export const ROOT_ENTITY_TYPE = "merchello-root";
export const SETTINGS_GENERAL_ENTITY_TYPE = "merchello-settings-general";
export const SETTINGS_ORDERS_ENTITY_TYPE = "merchello-settings-orders";
export const SETTINGS_CHECKOUT_ENTITY_TYPE = "merchello-settings-checkout";
export const SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE = "merchello-settings-returns-reviews";
export const SETTINGS_EMAIL_ENTITY_TYPE = "merchello-settings-email";
export const SETTINGS_INTEGRATIONS_ENTITY_TYPE = "merchello-settings-integrations";
export const DEVELOPER_ENTITY_TYPE = "merchello-developer";
export const CONFIG_SYNC_ENTITY_TYPE = "merchello-config-sync";
export const ANALYTICS_ENTITY_TYPE = "merchello-analytics";
export const ANALYTICS_TAX_ENTITY_TYPE = "merchello-analytics-tax";
export const ANALYTICS_PRODUCTS_ENTITY_TYPE = "merchello-analytics-products";
export const ANALYTICS_DIMENSIONS_ENTITY_TYPE = "merchello-analytics-dimensions";
export const ANALYTICS_PAYMENTS_ENTITY_TYPE = "merchello-analytics-payments";
export const ANALYTICS_INVENTORY_ENTITY_TYPE = "merchello-analytics-inventory";
export const ANALYTICS_COHORTS_ENTITY_TYPE = "merchello-analytics-cohorts";
export const STORES_ENTITY_TYPE = "merchello-stores";
export const SUBSCRIPTIONS_ENTITY_TYPE = "merchello-subscriptions";
export const SHIPPING_ENTITY_TYPE = "merchello-shipping";
export const PROVIDERS_ENTITY_TYPE = "merchello-providers";
export const PROVIDER_PAYMENTS_ENTITY_TYPE = "merchello-provider-payments";
export const PROVIDER_SHIPPING_ENTITY_TYPE = "merchello-provider-shipping";
export const PROVIDER_TAX_ENTITY_TYPE = "merchello-provider-tax";
export const PROVIDER_EXCHANGE_RATES_ENTITY_TYPE = "merchello-provider-exchange-rates";
export const PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE = "merchello-provider-address-lookup";
export const PROVIDER_FULFILMENT_ENTITY_TYPE = "merchello-provider-fulfilment";
export const PROVIDER_REVIEWS_ENTITY_TYPE = "merchello-provider-reviews";
export const PROVIDER_SEARCH_ENTITY_TYPE = "merchello-provider-search";

export type AnalyticsReportSlug =
  | "overview"
  | "tax"
  | "products"
  | "dimensions"
  | "payments"
  | "inventory"
  | "cohorts";

const ANALYTICS_REPORT_ENTITY_TYPE_BY_SLUG: Record<Exclude<AnalyticsReportSlug, "overview">, string> = {
  tax: ANALYTICS_TAX_ENTITY_TYPE,
  products: ANALYTICS_PRODUCTS_ENTITY_TYPE,
  dimensions: ANALYTICS_DIMENSIONS_ENTITY_TYPE,
  payments: ANALYTICS_PAYMENTS_ENTITY_TYPE,
  inventory: ANALYTICS_INVENTORY_ENTITY_TYPE,
  cohorts: ANALYTICS_COHORTS_ENTITY_TYPE,
};

export function getAnalyticsHref(): string {
  return getMerchelloWorkspaceHref(ANALYTICS_ENTITY_TYPE, "edit/analytics");
}

export function getAnalyticsReportHref(report: AnalyticsReportSlug): string {
  if (report === "overview") {
    return getAnalyticsHref();
  }
  const entityType = ANALYTICS_REPORT_ENTITY_TYPE_BY_SLUG[report];
  return getMerchelloWorkspaceHref(entityType, `edit/${report}`);
}

export function navigateToAnalyticsReport(
  report: AnalyticsReportSlug,
  options?: { replace?: boolean },
): void {
  const href = getAnalyticsReportHref(report);
  if (options?.replace) {
    history.replaceState(history.state, "", href);
    window.dispatchEvent(new PopStateEvent("popstate"));
    return;
  }
  history.pushState({}, "", href);
}

export function getDeveloperHref(): string {
  return `${MERCHELLO_SECTION_PATH}/workspace/${DEVELOPER_ENTITY_TYPE}`;
}

export function navigateToDeveloper(): void {
  history.pushState({}, "", getDeveloperHref());
}

export function getNotificationsHref(): string {
  return getMerchelloWorkspaceHref("merchello-notifications", "edit/notifications");
}

export function getSubscriptionsListHref(
  tab?: "subscriptions" | "selling-plans",
  subscriptionId?: string,
): string {
  const base = getMerchelloWorkspaceHref(SUBSCRIPTIONS_ENTITY_TYPE, "edit/subscriptions");
  const query = new URLSearchParams();
  if (tab) query.set("tab", tab);
  if (subscriptionId) query.set("subscriptionId", subscriptionId);
  const qs = query.toString();
  return qs ? `${base}?${qs}` : base;
}

export function getStoresListHref(): string {
  return getMerchelloWorkspaceHref(STORES_ENTITY_TYPE, "edit/stores");
}

export function navigateToStoresList(): void {
  navigateToMerchelloWorkspace(STORES_ENTITY_TYPE, "edit/stores");
}

export function getStoreSettingsHref(): string {
  return `${MERCHELLO_SECTION_PATH}/workspace/${ROOT_ENTITY_TYPE}`;
}

export function getConfigSyncHref(): string {
  return getMerchelloWorkspaceHref(CONFIG_SYNC_ENTITY_TYPE, "edit/config-sync");
}

export function navigateToConfigSync(): void {
  navigateToMerchelloWorkspace(CONFIG_SYNC_ENTITY_TYPE, "edit/config-sync");
}

export function getStoreSettingsTabHref(tab: string): string {
  const normalized = tab.trim().toLowerCase();
  switch (normalized) {
    case "general":
    case "store":
      return getMerchelloWorkspaceHref(SETTINGS_GENERAL_ENTITY_TYPE, "edit/general/view/store");
    case "policies":
      return getMerchelloWorkspaceHref(SETTINGS_GENERAL_ENTITY_TYPE, "edit/general/view/policies");
    case "orders":
    case "order-statuses":
      return getMerchelloWorkspaceHref(SETTINGS_ORDERS_ENTITY_TYPE, "edit/orders/view/order-statuses");
    case "document-templates":
      return getMerchelloWorkspaceHref(SETTINGS_ORDERS_ENTITY_TYPE, "edit/orders/view/document-templates");
    case "checkout":
    case "checkout-appearance":
    case "appearance":
      return getMerchelloWorkspaceHref(SETTINGS_CHECKOUT_ENTITY_TYPE, "edit/checkout/view/appearance");
    case "checkout-flow":
    case "flow":
      return getMerchelloWorkspaceHref(SETTINGS_CHECKOUT_ENTITY_TYPE, "edit/checkout/view/flow");
    case "returns":
    case "return-reasons":
    case "returns-reviews":
      return getMerchelloWorkspaceHref(SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE, "edit/returns-reviews/view/returns");
    case "reviews":
      return getMerchelloWorkspaceHref(SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE, "edit/returns-reviews/view/reviews");
    case "email":
      return getMerchelloWorkspaceHref(SETTINGS_EMAIL_ENTITY_TYPE, "edit/email");
    case "integrations":
    case "ucp":
      return getMerchelloWorkspaceHref(SETTINGS_INTEGRATIONS_ENTITY_TYPE, "edit/integrations/view/ucp");
    case "mcp":
      return getMerchelloWorkspaceHref(SETTINGS_INTEGRATIONS_ENTITY_TYPE, "edit/integrations/view/mcp");
    case "config-sync":
      return getConfigSyncHref();
    case "search":
      return getProvidersViewHref("search");
    default:
      return getStoreSettingsHref();
  }
}

export function navigateToStoreSettings(tab?: string): void {
  const href = tab ? getStoreSettingsTabHref(tab) : getStoreSettingsHref();
  history.pushState({}, "", href);
}

export function getStoreSettingsMcpHref(): string {
  return getStoreSettingsTabHref("mcp");
}

export function getStoreSettingsProposalHref(proposalId: string): string {
  return `${getStoreSettingsTabHref("mcp")}?mcpProposal=${encodeURIComponent(proposalId)}`;
}

export function getProviderHandoffHref(proposalId: string): string {
  return `${getProvidersListHref()}?mcpHandoff=${encodeURIComponent(proposalId)}`;
}

export function getSimpleShippingHref(): string {
  return getMerchelloWorkspaceHref(SHIPPING_ENTITY_TYPE, "edit/shipping");
}

export function getProvidersListHref(): string {
  return `${MERCHELLO_SECTION_PATH}/workspace/${PROVIDERS_ENTITY_TYPE}`;
}

export type ProvidersViewPathname =
  | "payments"
  | "shipping"
  | "tax"
  | "fulfilment"
  | "exchange-rates"
  | "address-lookup"
  | "reviews"
  | "search";

const PROVIDER_ENTITY_TYPE_BY_PATHNAME: Record<ProvidersViewPathname, string> = {
  payments: PROVIDER_PAYMENTS_ENTITY_TYPE,
  shipping: PROVIDER_SHIPPING_ENTITY_TYPE,
  tax: PROVIDER_TAX_ENTITY_TYPE,
  "exchange-rates": PROVIDER_EXCHANGE_RATES_ENTITY_TYPE,
  "address-lookup": PROVIDER_ADDRESS_LOOKUP_ENTITY_TYPE,
  fulfilment: PROVIDER_FULFILMENT_ENTITY_TYPE,
  reviews: PROVIDER_REVIEWS_ENTITY_TYPE,
  search: PROVIDER_SEARCH_ENTITY_TYPE,
};

export function isProvidersViewPathname(value: string | null | undefined): value is ProvidersViewPathname {
  if (!value) return false;
  return Object.prototype.hasOwnProperty.call(PROVIDER_ENTITY_TYPE_BY_PATHNAME, value.trim().toLowerCase());
}

export function getProvidersViewHref(pathname: ProvidersViewPathname): string {
  const entityType = PROVIDER_ENTITY_TYPE_BY_PATHNAME[pathname];
  return getMerchelloWorkspaceHref(entityType, `edit/${pathname}`);
}

export function navigateToProviders(pathname?: ProvidersViewPathname): void {
  const href = pathname ? getProvidersViewHref(pathname) : getProvidersListHref();
  history.pushState({}, "", href);
}

export function getOverviewDashboardHref(): string {
  return `${MERCHELLO_SECTION_PATH}/dashboard/overview`;
}

export function getChecklistTargetHref(target: string): string {
  switch (target) {
    case "settings":
      return getStoreSettingsHref();
    case "shipping":
      return getSimpleShippingHref();
    case "warehouses":
      return getWarehousesListHref();
    case "providers-tax":
      return getProvidersViewHref("tax");
    case "providers-payments":
      return getProvidersViewHref("payments");
    case "products":
      return getProductsListHref();
    case "suppliers":
      return getSuppliersListHref();
    case "webhooks":
      return getWebhooksListHref();
    case "usync":
      return "section/settings";
    default:
      return getOverviewDashboardHref();
  }
}
