import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/nb/core.json";
import shell from "@localization/dictionaries/nb/shell.json";
import sales from "@localization/dictionaries/nb/sales.json";
import customers from "@localization/dictionaries/nb/customers.json";
import catalog from "@localization/dictionaries/nb/catalog.json";
import marketing from "@localization/dictionaries/nb/marketing.json";
import logistics from "@localization/dictionaries/nb/logistics.json";
import providers from "@localization/dictionaries/nb/providers.json";
import settings from "@localization/dictionaries/nb/settings.json";

/**
 * Norwegian Bokmål — (`nb`) Backoffice localization dictionary for Merchello.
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
