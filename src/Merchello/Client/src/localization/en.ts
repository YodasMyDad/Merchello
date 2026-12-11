import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/en/core.json";
import shell from "@localization/dictionaries/en/shell.json";
import sales from "@localization/dictionaries/en/sales.json";
import customers from "@localization/dictionaries/en/customers.json";
import catalog from "@localization/dictionaries/en/catalog.json";
import marketing from "@localization/dictionaries/en/marketing.json";
import logistics from "@localization/dictionaries/en/logistics.json";
import providers from "@localization/dictionaries/en/providers.json";
import settings from "@localization/dictionaries/en/settings.json";

/**
 * English (United Kingdom) — canonical fallback Backoffice localization dictionary for Merchello.
 * Matches Umbraco v17 convention (`en` = UK English, `en-US` = US delta overrides).
 */
export default composeLocalizationDictionary(
  core,
  shell,
  sales,
  customers,
  catalog,
  marketing,
  logistics,
  providers,
  settings,
);
