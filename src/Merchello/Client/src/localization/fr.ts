import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/fr/core.json";
import shell from "@localization/dictionaries/fr/shell.json";
import sales from "@localization/dictionaries/fr/sales.json";
import customers from "@localization/dictionaries/fr/customers.json";
import catalog from "@localization/dictionaries/fr/catalog.json";
import marketing from "@localization/dictionaries/fr/marketing.json";
import logistics from "@localization/dictionaries/fr/logistics.json";
import providers from "@localization/dictionaries/fr/providers.json";
import settings from "@localization/dictionaries/fr/settings.json";

/**
 * French — (`fr`) Backoffice localization dictionary for Merchello.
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
