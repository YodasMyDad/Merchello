import { composeLocalizationDictionary } from "@localization/dictionaries/types.js";
import { coreEn } from "@localization/dictionaries/en/core.js";
import { shellEn } from "@localization/dictionaries/en/shell.js";
import { salesEn } from "@localization/dictionaries/en/sales.js";
import { customersEn } from "@localization/dictionaries/en/customers.js";
import { catalogEn } from "@localization/dictionaries/en/catalog.js";
import { marketingEn } from "@localization/dictionaries/en/marketing.js";
import { logisticsEn } from "@localization/dictionaries/en/logistics.js";
import { providersEn } from "@localization/dictionaries/en/providers.js";
import { settingsEn } from "@localization/dictionaries/en/settings.js";

/**
 * English (United Kingdom) — canonical fallback Backoffice localization dictionary for Merchello.
 * Matches Umbraco v17 convention (`en` = UK English, `en-US` = US delta overrides).
 */
export default composeLocalizationDictionary(
  coreEn,
  shellEn,
  salesEn,
  customersEn,
  catalogEn,
  marketingEn,
  logisticsEn,
  providersEn,
  settingsEn,
);
