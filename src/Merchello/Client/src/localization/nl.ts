import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/nl/core.json";
import shell from "@localization/dictionaries/nl/shell.json";
import sales from "@localization/dictionaries/nl/sales.json";
import customers from "@localization/dictionaries/nl/customers.json";
import catalog from "@localization/dictionaries/nl/catalog.json";
import marketing from "@localization/dictionaries/nl/marketing.json";
import logistics from "@localization/dictionaries/nl/logistics.json";
import providers from "@localization/dictionaries/nl/providers.json";
import settings from "@localization/dictionaries/nl/settings.json";

/**
 * Dutch (`nl` / `nl-NL`) Backoffice localization dictionary for Merchello.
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
