import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/hr/core.json";
import shell from "@localization/dictionaries/hr/shell.json";
import sales from "@localization/dictionaries/hr/sales.json";
import customers from "@localization/dictionaries/hr/customers.json";
import catalog from "@localization/dictionaries/hr/catalog.json";
import marketing from "@localization/dictionaries/hr/marketing.json";
import logistics from "@localization/dictionaries/hr/logistics.json";
import providers from "@localization/dictionaries/hr/providers.json";
import settings from "@localization/dictionaries/hr/settings.json";

/**
 * Croatian — (`hr`) Backoffice localization dictionary for Merchello.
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
