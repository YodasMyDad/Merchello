import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/sv/core.json";
import shell from "@localization/dictionaries/sv/shell.json";
import sales from "@localization/dictionaries/sv/sales.json";
import customers from "@localization/dictionaries/sv/customers.json";
import catalog from "@localization/dictionaries/sv/catalog.json";
import marketing from "@localization/dictionaries/sv/marketing.json";
import logistics from "@localization/dictionaries/sv/logistics.json";
import providers from "@localization/dictionaries/sv/providers.json";
import settings from "@localization/dictionaries/sv/settings.json";

/**
 * Swedish — (`sv`) Backoffice localization dictionary for Merchello.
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
