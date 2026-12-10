import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/en-us/core.json";
import shell from "@localization/dictionaries/en-us/shell.json";
import sales from "@localization/dictionaries/en-us/sales.json";
import customers from "@localization/dictionaries/en-us/customers.json";
import catalog from "@localization/dictionaries/en-us/catalog.json";
import marketing from "@localization/dictionaries/en-us/marketing.json";
import logistics from "@localization/dictionaries/en-us/logistics.json";
import providers from "@localization/dictionaries/en-us/providers.json";
import settings from "@localization/dictionaries/en-us/settings.json";

/**
 * English (United States) — regional delta overrides over UK English (`en`).
 * Matches Umbraco v17's `en-us.ts` pattern.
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
