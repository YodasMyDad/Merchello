import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { ProvidersDictionary } from "@localization/dictionaries/en/providers.js";

/**
 * US English (`en-US`) delta overrides for Merchello Providers
 * (Providers Overview, Payment Providers, Tax, Exchange Rate Providers & Address Lookup Providers).
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const providersEnUs: PartialDictionaryOf<ProvidersDictionary> = {
  merchelloPayments: {
    paymentMethodsDescription:
      "Enable or disable individual payment methods for this provider. Drag to reorder. Click Edit to customize display name, icon, and styling.",
    backgroundColour: "Background Color",
    borderColour: "Border Color",
    textColour: "Text Color",
    useSelectedColours: "Use different colors when selected",
    adapterNoTokenisation: "Payment adapter does not support tokenization.",
  },
  merchelloTax: {
    productTaxesInfo:
      "Product taxes apply to the items customers purchase. Create tax groups to categorize products by rate (e.g., Standard VAT, Reduced Rate, Zero Rated).",
    noRegionalOverridesHint:
      "Add overrides to customize shipping tax rules per country or state.",
    regionCodeAria: "State / Province code",
    regionRateHint: "Optionally set a rate for a specific state or province",
    regionOverrideHint: "Optionally set an override for a specific state or province",
  },
};
