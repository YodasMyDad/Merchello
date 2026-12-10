import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/da/core.json";
import shell from "@localization/dictionaries/da/shell.json";
import sales from "@localization/dictionaries/da/sales.json";
import customers from "@localization/dictionaries/da/customers.json";
import catalog from "@localization/dictionaries/da/catalog.json";
import marketing from "@localization/dictionaries/da/marketing.json";
import logistics from "@localization/dictionaries/da/logistics.json";
import providers from "@localization/dictionaries/da/providers.json";
import settings from "@localization/dictionaries/da/settings.json";

/**
 * Danish (`da` / `da-DK`) Backoffice localization dictionary for Merchello.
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
