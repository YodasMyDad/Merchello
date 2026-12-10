import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import core from "@localization/dictionaries/pt-br/core.json";
import shell from "@localization/dictionaries/pt-br/shell.json";
import sales from "@localization/dictionaries/pt-br/sales.json";
import customers from "@localization/dictionaries/pt-br/customers.json";
import catalog from "@localization/dictionaries/pt-br/catalog.json";
import marketing from "@localization/dictionaries/pt-br/marketing.json";
import logistics from "@localization/dictionaries/pt-br/logistics.json";
import providers from "@localization/dictionaries/pt-br/providers.json";
import settings from "@localization/dictionaries/pt-br/settings.json";

/**
 * Portuguese (Brazil) — (`pt-BR`) Backoffice localization dictionary for Merchello.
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
