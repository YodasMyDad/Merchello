import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/cs/core.json";
import shell from "@localization/dictionaries/cs/shell.json";
import sales from "@localization/dictionaries/cs/sales.json";
import customers from "@localization/dictionaries/cs/customers.json";
import catalog from "@localization/dictionaries/cs/catalog.json";
import marketing from "@localization/dictionaries/cs/marketing.json";
import logistics from "@localization/dictionaries/cs/logistics.json";
import providers from "@localization/dictionaries/cs/providers.json";
import settings from "@localization/dictionaries/cs/settings.json";

/**
 * Czech — (`cs`) Backoffice localization dictionary for Merchello.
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
