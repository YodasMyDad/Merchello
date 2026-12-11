import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/zh/core.json";
import shell from "@localization/dictionaries/zh/shell.json";
import sales from "@localization/dictionaries/zh/sales.json";
import customers from "@localization/dictionaries/zh/customers.json";
import catalog from "@localization/dictionaries/zh/catalog.json";
import marketing from "@localization/dictionaries/zh/marketing.json";
import logistics from "@localization/dictionaries/zh/logistics.json";
import providers from "@localization/dictionaries/zh/providers.json";
import settings from "@localization/dictionaries/zh/settings.json";

/**
 * Chinese (Simplified) — (`zh`) Backoffice localization dictionary for Merchello.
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
