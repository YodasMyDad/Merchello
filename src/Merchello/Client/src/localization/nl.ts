import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import { coreNl } from "@localization/dictionaries/nl/core.js";
import { shellNl } from "@localization/dictionaries/nl/shell.js";
import { salesNl } from "@localization/dictionaries/nl/sales.js";
import { customersNl } from "@localization/dictionaries/nl/customers.js";
import { catalogNl } from "@localization/dictionaries/nl/catalog.js";
import { marketingNl } from "@localization/dictionaries/nl/marketing.js";
import { logisticsNl } from "@localization/dictionaries/nl/logistics.js";
import { providersNl } from "@localization/dictionaries/nl/providers.js";
import { settingsNl } from "@localization/dictionaries/nl/settings.js";

/**
 * Dutch (`nl` / `nl-NL`) Backoffice localization dictionary for Merchello.
 */
export default composeLocalizationDictionary(
  coreNl,
  shellNl,
  salesNl,
  customersNl,
  catalogNl,
  marketingNl,
  logisticsNl,
  providersNl,
  settingsNl,
);
