import type { UmbLocalizationDictionary } from "@umbraco-cms/backoffice/localization-api";

export default {
  merchello: {
    sectionName: "Merchello",
    products: "Products",
    orders: "Orders",
    customers: "Customers",
    discounts: "Discounts",
    emails: "Emails",
    upsells: "Upsells",
    warehouses: "Warehouses",
    suppliers: "Suppliers",
    webhooks: "Webhooks",
    productFeeds: "Product Feeds",
  },
  // Localization keys consumed natively by Umbraco.AI's Tool Scope UI (uaiToolScope_{id}Label / Description)
  uaiToolScope: {
    "merchello-catalog-readLabel": "Merchello Catalog (Read)",
    "merchello-catalog-readDescription": "Search products, inspect variants, pricing, options, and warehouse stock alerts.",
    "merchello-orders-readLabel": "Merchello Orders (Read)",
    "merchello-orders-readDescription": "Search and inspect orders, invoices, line items, payments, shipments, and abandoned checkouts.",
    "merchello-customers-readLabel": "Merchello Customers (Read)",
    "merchello-customers-readDescription": "Search and inspect customer profiles, order history, and customer segments.",
    "merchello-analytics-readLabel": "Merchello Analytics (Read)",
    "merchello-analytics-readDescription": "Query store configuration, revenue, order volume, and sales performance analytics.",
    "merchello-discounts-readLabel": "Merchello Discounts (Read)",
    "merchello-discounts-readDescription": "Inspect active, scheduled, and expired promotional discounts and voucher codes.",
  },
} as UmbLocalizationDictionary;
