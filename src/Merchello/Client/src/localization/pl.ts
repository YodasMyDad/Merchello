import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/pl/core.json";
import shell from "@localization/dictionaries/pl/shell.json";
import sales from "@localization/dictionaries/pl/sales.json";
import customers from "@localization/dictionaries/pl/customers.json";
import catalog from "@localization/dictionaries/pl/catalog.json";
import marketing from "@localization/dictionaries/pl/marketing.json";
import logistics from "@localization/dictionaries/pl/logistics.json";
import providers from "@localization/dictionaries/pl/providers.json";
import settings from "@localization/dictionaries/pl/settings.json";

/**
 * Polish — (`pl`) Backoffice localization dictionary for Merchello.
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
