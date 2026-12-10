import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/ko/core.json";
import shell from "@localization/dictionaries/ko/shell.json";
import sales from "@localization/dictionaries/ko/sales.json";
import customers from "@localization/dictionaries/ko/customers.json";
import catalog from "@localization/dictionaries/ko/catalog.json";
import marketing from "@localization/dictionaries/ko/marketing.json";
import logistics from "@localization/dictionaries/ko/logistics.json";
import providers from "@localization/dictionaries/ko/providers.json";
import settings from "@localization/dictionaries/ko/settings.json";

/**
 * Korean — (`ko`) Backoffice localization dictionary for Merchello.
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
