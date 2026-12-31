import { UMB_MANAGEMENT_API_DATA_SOURCE_ALIAS } from "@umbraco-cms/backoffice/repository";
import {
  MERCHELLO_PERMISSION_ENTITY_TYPE,
  MERCHELLO_PERMISSIONS,
  MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
  MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
} from "@permissions/constants.js";
import { MerchelloRefundCapPermissionFromManagementApiDataMapping } from "@permissions/data/from-server.management-api.mapping.js";
import { MerchelloRefundCapPermissionToManagementApiDataMapping } from "@permissions/data/to-server.management-api.mapping.js";

const entityPermissionDefinitions: Array<{
  alias: string;
  name: string;
  verb: string;
  group: string;
  label: string;
  description: string;
}> = [
  // Catalog
  {
    alias: "Merchello.EntityUserPermission.Catalog.Read",
    name: "Merchello View Catalog Permission",
    verb: MERCHELLO_PERMISSIONS.catalogRead,
    group: "merchelloCatalog",
    label: "#merchelloPermissions_catalogReadLabel",
    description: "#merchelloPermissions_catalogReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Catalog.Write",
    name: "Merchello Edit Catalog Permission",
    verb: MERCHELLO_PERMISSIONS.catalogWrite,
    group: "merchelloCatalog",
    label: "#merchelloPermissions_catalogWriteLabel",
    description: "#merchelloPermissions_catalogWriteDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Catalog.Delete",
    name: "Merchello Delete Catalog Permission",
    verb: MERCHELLO_PERMISSIONS.catalogDelete,
    group: "merchelloCatalog",
    label: "#merchelloPermissions_catalogDeleteLabel",
    description: "#merchelloPermissions_catalogDeleteDescription",
  },

  // Orders & Fulfilment
  {
    alias: "Merchello.EntityUserPermission.Orders.Read",
    name: "Merchello View Orders Permission",
    verb: MERCHELLO_PERMISSIONS.ordersRead,
    group: "merchelloOrders",
    label: "#merchelloPermissions_ordersReadLabel",
    description: "#merchelloPermissions_ordersReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Orders.Write",
    name: "Merchello Edit Orders & Payments Permission",
    verb: MERCHELLO_PERMISSIONS.ordersWrite,
    group: "merchelloOrders",
    label: "#merchelloPermissions_ordersWriteLabel",
    description: "#merchelloPermissions_ordersWriteDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Orders.Fulfil",
    name: "Merchello Fulfil Orders & Shipments Permission",
    verb: MERCHELLO_PERMISSIONS.ordersFulfil,
    group: "merchelloOrders",
    label: "#merchelloPermissions_ordersFulfilLabel",
    description: "#merchelloPermissions_ordersFulfilDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Orders.Delete",
    name: "Merchello Cancel & Delete Orders Permission",
    verb: MERCHELLO_PERMISSIONS.ordersDelete,
    group: "merchelloOrders",
    label: "#merchelloPermissions_ordersDeleteLabel",
    description: "#merchelloPermissions_ordersDeleteDescription",
  },

  // Refunds
  {
    alias: "Merchello.EntityUserPermission.Payments.Refund",
    name: "Merchello Process Refunds Permission",
    verb: MERCHELLO_PERMISSIONS.paymentsRefund,
    group: "merchelloRefunds",
    label: "#merchelloPermissions_paymentsRefundLabel",
    description: "#merchelloPermissions_paymentsRefundDescription",
  },

  // Discounts & Merchandising
  {
    alias: "Merchello.EntityUserPermission.Discounts.Read",
    name: "Merchello View Discounts & Upsells Permission",
    verb: MERCHELLO_PERMISSIONS.discountsRead,
    group: "merchelloDiscounts",
    label: "#merchelloPermissions_discountsReadLabel",
    description: "#merchelloPermissions_discountsReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Discounts.Write",
    name: "Merchello Manage Discounts & Upsells Permission",
    verb: MERCHELLO_PERMISSIONS.discountsWrite,
    group: "merchelloDiscounts",
    label: "#merchelloPermissions_discountsWriteLabel",
    description: "#merchelloPermissions_discountsWriteDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.GiftCards.Manage",
    name: "Merchello Manage Gift Cards Permission",
    verb: MERCHELLO_PERMISSIONS.giftCardsManage,
    group: "merchelloDiscounts",
    label: "#merchelloPermissions_giftCardsManageLabel",
    description: "#merchelloPermissions_giftCardsManageDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.GiftCards.ViewCodes",
    name: "Merchello Reveal Gift Card Codes Permission",
    verb: MERCHELLO_PERMISSIONS.giftCardsViewCodes,
    group: "merchelloDiscounts",
    label: "#merchelloPermissions_giftCardsViewCodesLabel",
    description: "#merchelloPermissions_giftCardsViewCodesDescription",
  },

  // Customers & Privacy
  {
    alias: "Merchello.EntityUserPermission.Customers.Read",
    name: "Merchello View Customers Permission",
    verb: MERCHELLO_PERMISSIONS.customersRead,
    group: "merchelloCustomers",
    label: "#merchelloPermissions_customersReadLabel",
    description: "#merchelloPermissions_customersReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Customers.Write",
    name: "Merchello Manage Customers & Merge Permission",
    verb: MERCHELLO_PERMISSIONS.customersWrite,
    group: "merchelloCustomers",
    label: "#merchelloPermissions_customersWriteLabel",
    description: "#merchelloPermissions_customersWriteDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Customers.Export",
    name: "Merchello Export Customer PII & DSAR Permission",
    verb: MERCHELLO_PERMISSIONS.customersExport,
    group: "merchelloCustomers",
    label: "#merchelloPermissions_customersExportLabel",
    description: "#merchelloPermissions_customersExportDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Customers.Erase",
    name: "Merchello Delete & Anonymize Customers Permission",
    verb: MERCHELLO_PERMISSIONS.customersErase,
    group: "merchelloCustomers",
    label: "#merchelloPermissions_customersEraseLabel",
    description: "#merchelloPermissions_customersEraseDescription",
  },

  // Reports
  {
    alias: "Merchello.EntityUserPermission.Reports.Read",
    name: "Merchello View Analytics & Reports Permission",
    verb: MERCHELLO_PERMISSIONS.reportsRead,
    group: "merchelloReports",
    label: "#merchelloPermissions_reportsReadLabel",
    description: "#merchelloPermissions_reportsReadDescription",
  },

  // Settings & Providers
  {
    alias: "Merchello.EntityUserPermission.Settings.Read",
    name: "Merchello View Store & Provider Settings Permission",
    verb: MERCHELLO_PERMISSIONS.settingsRead,
    group: "merchelloSettings",
    label: "#merchelloPermissions_settingsReadLabel",
    description: "#merchelloPermissions_settingsReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Settings.Write",
    name: "Merchello Edit Store Settings Permission",
    verb: MERCHELLO_PERMISSIONS.settingsWrite,
    group: "merchelloSettings",
    label: "#merchelloPermissions_settingsWriteLabel",
    description: "#merchelloPermissions_settingsWriteDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Providers.Manage",
    name: "Merchello Manage Providers & Credentials Permission",
    verb: MERCHELLO_PERMISSIONS.providersManage,
    group: "merchelloSettings",
    label: "#merchelloPermissions_providersManageLabel",
    description: "#merchelloPermissions_providersManageDescription",
  },

  // Reviews
  {
    alias: "Merchello.EntityUserPermission.Reviews.Read",
    name: "Merchello View Reviews Permission",
    verb: MERCHELLO_PERMISSIONS.reviewsRead,
    group: "merchelloReviews",
    label: "#merchelloPermissions_reviewsReadLabel",
    description: "#merchelloPermissions_reviewsReadDescription",
  },
  {
    alias: "Merchello.EntityUserPermission.Reviews.Write",
    name: "Merchello Moderate & Reply to Reviews Permission",
    verb: MERCHELLO_PERMISSIONS.reviewsWrite,
    group: "merchelloReviews",
    label: "#merchelloPermissions_reviewsWriteLabel",
    description: "#merchelloPermissions_reviewsWriteDescription",
  },
];

export const manifests: Array<UmbExtensionManifest> = [
  ...entityPermissionDefinitions.map(
    (def): UmbExtensionManifest => ({
      type: "entityUserPermission",
      alias: def.alias,
      name: def.name,
      forEntityTypes: [MERCHELLO_PERMISSION_ENTITY_TYPE],
      meta: {
        verbs: [def.verb],
        group: def.group,
        label: def.label,
        description: def.description,
      },
    }),
  ),
  {
    type: "userGranularPermission",
    alias: "Merchello.UserGranularPermission.RefundCap",
    name: "Merchello Refund Cap Granular Permission",
    element: () => import("@permissions/components/input-refund-cap-permission.element.js"),
    forEntityTypes: [MERCHELLO_PERMISSION_ENTITY_TYPE],
    meta: {
      schemaType: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      labelKey: "merchelloPermissions_refundCapLabel",
      descriptionKey: "merchelloPermissions_refundCapDescription",
    },
  },
  {
    type: "dataSourceDataMapping",
    alias: "Merchello.DataSourceDataMapping.ManagementApi.From.RefundCap",
    name: "Merchello Refund Cap From Management Api Data Mapping",
    api: MerchelloRefundCapPermissionFromManagementApiDataMapping,
    forDataSource: UMB_MANAGEMENT_API_DATA_SOURCE_ALIAS,
    forDataModel: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
  },
  {
    type: "dataSourceDataMapping",
    alias: "Merchello.DataSourceDataMapping.ManagementApi.To.RefundCap",
    name: "Merchello Refund Cap To Management Api Data Mapping",
    api: MerchelloRefundCapPermissionToManagementApiDataMapping,
    forDataSource: UMB_MANAGEMENT_API_DATA_SOURCE_ALIAS,
    forDataModel: MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
  },
  {
    type: "condition",
    name: "Merchello Permission Condition",
    alias: "Merchello.Condition.Permission",
    api: () => import("@permissions/conditions/permission.condition.js"),
  },
];
