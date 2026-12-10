import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/ar/core.json";
import shell from "@localization/dictionaries/ar/shell.json";
import sales from "@localization/dictionaries/ar/sales.json";
import customers from "@localization/dictionaries/ar/customers.json";
import catalog from "@localization/dictionaries/ar/catalog.json";
import marketing from "@localization/dictionaries/ar/marketing.json";
import logistics from "@localization/dictionaries/ar/logistics.json";
import providers from "@localization/dictionaries/ar/providers.json";
import settings from "@localization/dictionaries/ar/settings.json";

/**
 * Arabic — (`ar`) Backoffice localization dictionary for Merchello.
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
