import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/tr/core.json";
import shell from "@localization/dictionaries/tr/shell.json";
import sales from "@localization/dictionaries/tr/sales.json";
import customers from "@localization/dictionaries/tr/customers.json";
import catalog from "@localization/dictionaries/tr/catalog.json";
import marketing from "@localization/dictionaries/tr/marketing.json";
import logistics from "@localization/dictionaries/tr/logistics.json";
import providers from "@localization/dictionaries/tr/providers.json";
import settings from "@localization/dictionaries/tr/settings.json";

/**
 * Turkish — (`tr`) Backoffice localization dictionary for Merchello.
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
