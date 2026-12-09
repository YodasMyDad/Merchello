import type { UmbLocalizationDictionary } from "@umbraco-cms/backoffice/localization-api";

export default {
  merchello: {
    sectionName: "Merchello",
    products: "Producten",
    orders: "Bestellingen",
    customers: "Klanten",
    discounts: "Kortingen",
    emails: "E-mails",
    upsells: "Upsells",
    warehouses: "Magazijnen",
    suppliers: "Leveranciers",
    webhooks: "Webhooks",
    productFeeds: "Productfeeds",
    markets: "Markten & Prijslijsten",
    settingsUcpTab: "UCP",
    settingsUcpHeadline: "Universal Commerce Protocol (UCP)",
    settingsUcpFlowTesterHeadline: "UCP-flowtester",
  },
  user: {
    permissionsEntityGroup_merchello: "Merchello-rechten",
  },
  actionCategories: {
    merchelloCatalog: "Catalogus",
    merchelloOrders: "Bestellingen & Verzending",
    merchelloRefunds: "Terugbetalingen",
    merchelloDiscounts: "Kortingen & Merchandising",
    merchelloCustomers: "Klanten & Privacy",
    merchelloReports: "Rapporten & Analyses",
    merchelloSettings: "Instellingen & Providers",
  },
} as UmbLocalizationDictionary;
