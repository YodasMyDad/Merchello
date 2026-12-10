import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/it/core.json";
import shell from "@localization/dictionaries/it/shell.json";
import sales from "@localization/dictionaries/it/sales.json";
import customers from "@localization/dictionaries/it/customers.json";
import catalog from "@localization/dictionaries/it/catalog.json";
import marketing from "@localization/dictionaries/it/marketing.json";
import logistics from "@localization/dictionaries/it/logistics.json";
import providers from "@localization/dictionaries/it/providers.json";
import settings from "@localization/dictionaries/it/settings.json";

/**
 * Italian — (`it`) Backoffice localization dictionary for Merchello.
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
