import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/zh-tw/core.json";
import shell from "@localization/dictionaries/zh-tw/shell.json";
import sales from "@localization/dictionaries/zh-tw/sales.json";
import customers from "@localization/dictionaries/zh-tw/customers.json";
import catalog from "@localization/dictionaries/zh-tw/catalog.json";
import marketing from "@localization/dictionaries/zh-tw/marketing.json";
import logistics from "@localization/dictionaries/zh-tw/logistics.json";
import providers from "@localization/dictionaries/zh-tw/providers.json";
import settings from "@localization/dictionaries/zh-tw/settings.json";

/**
 * Chinese (Traditional) — (`zh-TW`) Backoffice localization dictionary for Merchello.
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
