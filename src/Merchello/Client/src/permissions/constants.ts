export const MERCHELLO_PERMISSION_ENTITY_TYPE = "merchello";

export const MERCHELLO_REFUND_CAP_SCHEMA_TYPE = "MerchelloRefundCapPermissionPresentationModel";

export const MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE = "Merchello.UserPermission.RefundCap";

export const MERCHELLO_PERMISSIONS = {
  catalogRead: "Merchello.Catalog.Read",
  catalogWrite: "Merchello.Catalog.Write",
  catalogDelete: "Merchello.Catalog.Delete",
  ordersRead: "Merchello.Orders.Read",
  ordersWrite: "Merchello.Orders.Write",
  ordersFulfil: "Merchello.Orders.Fulfil",
  ordersDelete: "Merchello.Orders.Delete",
  paymentsRefund: "Merchello.Payments.Refund",
  discountsRead: "Merchello.Discounts.Read",
  discountsWrite: "Merchello.Discounts.Write",
  giftCardsManage: "Merchello.GiftCards.Manage",
  giftCardsViewCodes: "Merchello.GiftCards.ViewCodes",
  customersRead: "Merchello.Customers.Read",
  customersWrite: "Merchello.Customers.Write",
  customersExport: "Merchello.Customers.Export",
  customersErase: "Merchello.Customers.Erase",
  reportsRead: "Merchello.Reports.Read",
  settingsRead: "Merchello.Settings.Read",
  settingsWrite: "Merchello.Settings.Write",
  providersManage: "Merchello.Providers.Manage",
  reviewsRead: "Merchello.Reviews.Read",
  reviewsWrite: "Merchello.Reviews.Write",
} as const;

export type MerchelloPermissionVerb = (typeof MERCHELLO_PERMISSIONS)[keyof typeof MERCHELLO_PERMISSIONS];
