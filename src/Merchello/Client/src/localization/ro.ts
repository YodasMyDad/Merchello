import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/ro/core.json";
import shell from "@localization/dictionaries/ro/shell.json";
import sales from "@localization/dictionaries/ro/sales.json";
import customers from "@localization/dictionaries/ro/customers.json";
import catalog from "@localization/dictionaries/ro/catalog.json";
import marketing from "@localization/dictionaries/ro/marketing.json";
import logistics from "@localization/dictionaries/ro/logistics.json";
import providers from "@localization/dictionaries/ro/providers.json";
import settings from "@localization/dictionaries/ro/settings.json";

/**
 * Romanian — (`ro`) Backoffice localization dictionary for Merchello.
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
