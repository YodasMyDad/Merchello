import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { MarketingDictionary } from "@localization/dictionaries/en/marketing.js";

/**
 * US English (`en-US`) delta overrides for Merchello marketing dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const marketingEnUs: PartialDictionaryOf<MarketingDictionary> = {
  merchelloGiftCards: {
    cancelledInBackoffice: "Canceled in Backoffice",
    cancelledHeadline: "Gift card canceled",
  },
  merchelloUpsells: {
    styleCustomisation: "Style Customization",
    styleCustomisationDescription:
      "Customize colors, borders, and backgrounds for each upsell surface and element. Default storefront styles are used when no overrides are set.",
    customiseStyles: "Customize styles",
    surfacesCustomisedSingular: "%0% surface customized",
    surfacesCustomisedPlural: "%0% surfaces customized",
    productDisplayBehaviour: "Product Display & Behavior",
    styleModalHeadline: "Upsell Style Customization",
    textColour: "Text color",
    borderColour: "Border color",
  },
};
