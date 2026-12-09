import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import { coreDa } from "@localization/dictionaries/da/core.js";
import { shellDa } from "@localization/dictionaries/da/shell.js";
import { salesDa } from "@localization/dictionaries/da/sales.js";
import { customersDa } from "@localization/dictionaries/da/customers.js";
import { catalogDa } from "@localization/dictionaries/da/catalog.js";
import { marketingDa } from "@localization/dictionaries/da/marketing.js";
import { logisticsDa } from "@localization/dictionaries/da/logistics.js";
import { providersDa } from "@localization/dictionaries/da/providers.js";
import { settingsDa } from "@localization/dictionaries/da/settings.js";

/**
 * Danish (`da` / `da-DK`) Backoffice localization dictionary for Merchello.
 */
export default composeLocalizationDictionary(
  coreDa,
  shellDa,
  salesDa,
  customersDa,
  catalogDa,
  marketingDa,
  logisticsDa,
  providersDa,
  settingsDa,
);
