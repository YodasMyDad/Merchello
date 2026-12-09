import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import { coreEnUs } from "@localization/dictionaries/en-us/core.js";
import { shellEnUs } from "@localization/dictionaries/en-us/shell.js";
import { salesEnUs } from "@localization/dictionaries/en-us/sales.js";
import { customersEnUs } from "@localization/dictionaries/en-us/customers.js";
import { catalogEnUs } from "@localization/dictionaries/en-us/catalog.js";
import { marketingEnUs } from "@localization/dictionaries/en-us/marketing.js";
import { logisticsEnUs } from "@localization/dictionaries/en-us/logistics.js";
import { providersEnUs } from "@localization/dictionaries/en-us/providers.js";
import { settingsEnUs } from "@localization/dictionaries/en-us/settings.js";

/**
 * English (United States) — regional delta overrides for Merchello.
 * Inherits all non-overridden entries from `en` automatically via Umbraco's localization fallback chain.
 */
export default composeLocalizationDictionary(
  coreEnUs,
  shellEnUs,
  salesEnUs,
  customersEnUs,
  catalogEnUs,
  marketingEnUs,
  logisticsEnUs,
  providersEnUs,
  settingsEnUs,
);
