import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/pt/core.json";
import shell from "@localization/dictionaries/pt/shell.json";
import sales from "@localization/dictionaries/pt/sales.json";
import customers from "@localization/dictionaries/pt/customers.json";
import catalog from "@localization/dictionaries/pt/catalog.json";
import marketing from "@localization/dictionaries/pt/marketing.json";
import logistics from "@localization/dictionaries/pt/logistics.json";
import providers from "@localization/dictionaries/pt/providers.json";
import settings from "@localization/dictionaries/pt/settings.json";

/**
 * Portuguese — (`pt`) Backoffice localization dictionary for Merchello.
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
