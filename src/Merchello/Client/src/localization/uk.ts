import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/uk/core.json";
import shell from "@localization/dictionaries/uk/shell.json";
import sales from "@localization/dictionaries/uk/sales.json";
import customers from "@localization/dictionaries/uk/customers.json";
import catalog from "@localization/dictionaries/uk/catalog.json";
import marketing from "@localization/dictionaries/uk/marketing.json";
import logistics from "@localization/dictionaries/uk/logistics.json";
import providers from "@localization/dictionaries/uk/providers.json";
import settings from "@localization/dictionaries/uk/settings.json";

/**
 * Ukrainian — (`uk`) Backoffice localization dictionary for Merchello.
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
