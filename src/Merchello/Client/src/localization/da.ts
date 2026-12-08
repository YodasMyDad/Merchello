import type { UmbLocalizationDictionary } from "@umbraco-cms/backoffice/localization-api";

export default {
  merchello: {
    sectionName: "Merchello",
    products: "Produkter",
    orders: "Ordrer",
    customers: "Kunder",
    discounts: "Rabatter",
    emails: "E-mails",
    upsells: "Mersalg",
    warehouses: "Lagre",
    suppliers: "Leverandører",
    webhooks: "Webhooks",
    productFeeds: "Produktfeeds",
    markets: "Markeder og prislister",
    settingsUcpTab: "UCP",
    settingsUcpHeadline: "Universal Commerce Protocol (UCP)",
    settingsUcpFlowTesterHeadline: "UCP-flowtester",
  },
  user: {
    permissionsEntityGroup_merchello: "Merchello-rettigheder",
  },
  actionCategories: {
    merchelloCatalog: "Katalog",
    merchelloOrders: "Ordrer og levering",
    merchelloRefunds: "Refusioner",
    merchelloDiscounts: "Rabatter og mersalg",
    merchelloCustomers: "Kunder og privatliv",
    merchelloReports: "Rapporter og analyser",
    merchelloSettings: "Indstillinger og udbydere",
  },
} as UmbLocalizationDictionary;
