import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/ru/core.json";
import shell from "@localization/dictionaries/ru/shell.json";
import sales from "@localization/dictionaries/ru/sales.json";
import customers from "@localization/dictionaries/ru/customers.json";
import catalog from "@localization/dictionaries/ru/catalog.json";
import marketing from "@localization/dictionaries/ru/marketing.json";
import logistics from "@localization/dictionaries/ru/logistics.json";
import providers from "@localization/dictionaries/ru/providers.json";
import settings from "@localization/dictionaries/ru/settings.json";

/**
 * Russian — (`ru`) Backoffice localization dictionary for Merchello.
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
