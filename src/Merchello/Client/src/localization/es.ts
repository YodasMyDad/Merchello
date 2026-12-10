import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/es/core.json";
import shell from "@localization/dictionaries/es/shell.json";
import sales from "@localization/dictionaries/es/sales.json";
import customers from "@localization/dictionaries/es/customers.json";
import catalog from "@localization/dictionaries/es/catalog.json";
import marketing from "@localization/dictionaries/es/marketing.json";
import logistics from "@localization/dictionaries/es/logistics.json";
import providers from "@localization/dictionaries/es/providers.json";
import settings from "@localization/dictionaries/es/settings.json";

/**
 * Spanish — (`es`) Backoffice localization dictionary for Merchello.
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
