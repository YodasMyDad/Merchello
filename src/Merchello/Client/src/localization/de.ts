import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/de/core.json";
import shell from "@localization/dictionaries/de/shell.json";
import sales from "@localization/dictionaries/de/sales.json";
import customers from "@localization/dictionaries/de/customers.json";
import catalog from "@localization/dictionaries/de/catalog.json";
import marketing from "@localization/dictionaries/de/marketing.json";
import logistics from "@localization/dictionaries/de/logistics.json";
import providers from "@localization/dictionaries/de/providers.json";
import settings from "@localization/dictionaries/de/settings.json";

/**
 * German — (`de`) Backoffice localization dictionary for Merchello.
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
