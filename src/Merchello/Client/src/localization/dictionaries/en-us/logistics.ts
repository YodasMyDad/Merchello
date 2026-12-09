import type { PartialDictionaryOf } from "@localization/dictionaries/types.js";
import type { LogisticsDictionary } from "@localization/dictionaries/en/logistics.js";

/**
 * US English (`en-US`) delta overrides for Merchello Logistics dictionary.
 * Inherits all unchanged UK English (`en`) entries automatically via Umbraco's fallback chain.
 */
export const logisticsEnUs: PartialDictionaryOf<LogisticsDictionary> = {
  merchelloShipping: {
    couldNotInitialiseLocation: "Could not initialize shipping location.",
    setupShippingDescription:
      "Initialize your store's shipping location so you can define where you ship and configure delivery rates.",
    initialiseLocation: "Initialize Shipping Location",
    shippingRatesDescription:
      "Configure flat-rate delivery methods, country price overrides, weight tiers, and ZIP / postal code rules. Live carrier quotes (FedEx, UPS) can also be enabled under Carrier Providers.",
    shippingDestinationsDescription:
      "Control which countries and states/provinces you deliver to. You can include countries broadly and add state-level exclusions (for example, exclude remote areas).",
    postcodePlaceholder: "e.g., 90210",
    cityPlaceholder: "e.g., New York",
    costRegionDescription: "Optionally set a rate for a specific state or province",
    weightTierRegionDescription: "Optionally apply to a specific state or province",
    regionOptional: "State / Province (Optional)",
    matchTypeExactOption: "Exact ZIP / postal code",
    patternExactPlaceholder: "e.g., 90210",
    patternPrefixHelp: "Matches any ZIP or postal code starting with this prefix",
    patternNumericHelp: "Matches numeric ZIP codes within the range (inclusive)",
    patternExactHelp: "Matches this exact ZIP or postal code (spaces and case are ignored)",
    editPostcodeRule: "Edit ZIP / Postal Code Rule",
    addPostcodeRule: "Add ZIP / Postal Code Rule",
    postcodeRuleInfo:
      "Create rules to block delivery or add surcharges for specific ZIP or postal codes. Rules are evaluated by specificity – more specific patterns take precedence.",
    postcodeRuleCountryDescription:
      "The country this rule applies to (ZIP / postal code formats vary by country)",
    matchTypeDescription:
      "How the pattern should be matched against customer ZIP or postal codes",
    postcodePattern: "ZIP / postal code pattern",
    ruleActionDescription:
      "What happens when a customer's ZIP or postal code matches this rule",
    postcodeSurchargeDescription:
      "Additional amount added to shipping cost for matching ZIP or postal codes",
    ruleDescriptionPlaceholder: "e.g., Remote area surcharge",
    shippingOptionIntro:
      "Configure delivery method behavior in focused sections: basic setup, delivery timing, destination exclusions, and pricing rules.",
    deletePostcodeRuleHeadline: "Delete ZIP / Postal Code Rule",
    deletePostcodeRuleConfirm: 'Delete ZIP / postal code rule "%0%".',
    postcodeRuleDeleted: "ZIP / postal code rule deleted",
    postcodeRules: "ZIP / Postal Code Rules",
    postcodeRulesRequireSaveHint:
      "ZIP / postal code rules are available after the shipping option has been created.",
    postcodeRulesRequireSaveEmpty:
      "Create this shipping option first, then reopen it to configure ZIP / postal code rules.",
    rateModeFixedPerOrderExample: "Fixed Per Order (e.g., $0 for free shipping over $50)",
    priceTiersHint:
      'Set shipping rates by order subtotal (for example, $5 under $50 and $0 Free over $50, or a percentage of subtotal). Use "*" for all destinations.',
    postcodeRulesTableHint:
      "Block delivery or add surcharges for specific ZIP or postal codes. Rules match by prefix (IM, HS), UK outcode range (IV21-IV28), numeric range (20010-21000), or exact match. The most specific rule wins when multiple patterns match.",
    noPostcodeRules: "No ZIP / postal code rules configured.",
  },
  merchelloWarehouses: {
    fulfilmentProviderOverride: "Fulfillment Provider Override",
    fulfilmentProviderOverrideDescription:
      "Optional override of the supplier default fulfillment provider.",
    cityRequired: "City is required",
    postcodeRequired: "ZIP / Postal code is required",
    noRegionsWarning:
      "This warehouse has no service regions and won't ship anywhere. Add regions to define where this warehouse can fulfill orders.",
    movementFulfilmentSync: "Fulfillment Sync",
  },
  merchelloSuppliers: {
    defaultFulfilmentProvider: "Default fulfillment provider",
    noneManualFulfilment: "None (manual fulfillment)",
    selectSupplierDirectHint:
      "Select Supplier Direct as the default fulfillment provider to configure per-supplier Email, FTP, or SFTP delivery.",
    deliveryMethodHint: "Choose how this supplier receives fulfillment orders.",
    csvFieldTownCity: "Shipping city",
    csvFieldCountyState: "Shipping state / province",
    csvFieldPostalCode: "Shipping ZIP / postal code",
  },
  merchelloFulfilment: {
    fulfilmentProvider: "Fulfillment provider",
    loadingProviders: "Loading fulfillment providers...",
    removeProviderHeadline: "Remove Fulfillment Provider",
    removeProviderConfirm:
      "Remove %0% from fulfillment providers. This action cannot be undone.",
    configuredProviders: "Configured Fulfillment Providers",
    configuredProvidersDescription:
      "These fulfillment providers are installed and configured. Toggle the switch to enable or disable a provider.",
    noConfiguredProviders: "No fulfillment providers configured yet.",
    availableProviders: "Available Fulfillment Providers",
    availableProvidersDescription:
      'These fulfillment providers are available but not yet configured. Click "Install" to configure and add a provider.',
    enabledDescription:
      "When enabled, this provider can be used for fulfillment operations.",
    webhooksTabDescription:
      "Generate and process a simulated webhook payload through provider parser and fulfillment service handlers.",
  },
};
