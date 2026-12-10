import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/he/core.json";
import shell from "@localization/dictionaries/he/shell.json";
import sales from "@localization/dictionaries/he/sales.json";
import customers from "@localization/dictionaries/he/customers.json";
import catalog from "@localization/dictionaries/he/catalog.json";
import marketing from "@localization/dictionaries/he/marketing.json";
import logistics from "@localization/dictionaries/he/logistics.json";
import providers from "@localization/dictionaries/he/providers.json";
import settings from "@localization/dictionaries/he/settings.json";

/**
 * Hebrew — (`he`) Backoffice localization dictionary for Merchello.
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
