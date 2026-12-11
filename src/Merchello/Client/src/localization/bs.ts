import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/bs/core.json";
import shell from "@localization/dictionaries/bs/shell.json";
import sales from "@localization/dictionaries/bs/sales.json";
import customers from "@localization/dictionaries/bs/customers.json";
import catalog from "@localization/dictionaries/bs/catalog.json";
import marketing from "@localization/dictionaries/bs/marketing.json";
import logistics from "@localization/dictionaries/bs/logistics.json";
import providers from "@localization/dictionaries/bs/providers.json";
import settings from "@localization/dictionaries/bs/settings.json";

/**
 * Bosnian — (`bs`) Backoffice localization dictionary for Merchello.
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
