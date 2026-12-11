import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/vi/core.json";
import shell from "@localization/dictionaries/vi/shell.json";
import sales from "@localization/dictionaries/vi/sales.json";
import customers from "@localization/dictionaries/vi/customers.json";
import catalog from "@localization/dictionaries/vi/catalog.json";
import marketing from "@localization/dictionaries/vi/marketing.json";
import logistics from "@localization/dictionaries/vi/logistics.json";
import providers from "@localization/dictionaries/vi/providers.json";
import settings from "@localization/dictionaries/vi/settings.json";

/**
 * Vietnamese — (`vi`) Backoffice localization dictionary for Merchello.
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
