import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/ja/core.json";
import shell from "@localization/dictionaries/ja/shell.json";
import sales from "@localization/dictionaries/ja/sales.json";
import customers from "@localization/dictionaries/ja/customers.json";
import catalog from "@localization/dictionaries/ja/catalog.json";
import marketing from "@localization/dictionaries/ja/marketing.json";
import logistics from "@localization/dictionaries/ja/logistics.json";
import providers from "@localization/dictionaries/ja/providers.json";
import settings from "@localization/dictionaries/ja/settings.json";

/**
 * Japanese — (`ja`) Backoffice localization dictionary for Merchello.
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
