import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/cy/core.json";
import shell from "@localization/dictionaries/cy/shell.json";
import sales from "@localization/dictionaries/cy/sales.json";
import customers from "@localization/dictionaries/cy/customers.json";
import catalog from "@localization/dictionaries/cy/catalog.json";
import marketing from "@localization/dictionaries/cy/marketing.json";
import logistics from "@localization/dictionaries/cy/logistics.json";
import providers from "@localization/dictionaries/cy/providers.json";
import settings from "@localization/dictionaries/cy/settings.json";

/**
 * Welsh — (`cy`) Backoffice localization dictionary for Merchello.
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
