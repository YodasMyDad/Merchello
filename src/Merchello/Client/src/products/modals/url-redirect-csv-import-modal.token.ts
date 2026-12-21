import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { UrlRedirectCsvImportResultDto } from "@products/types/product-seo.types.js";

export interface UrlRedirectCsvImportModalData {
  overwriteExistingDefault?: boolean;
}

export interface UrlRedirectCsvImportModalValue {
  result: UrlRedirectCsvImportResultDto;
}

export const MERCHELLO_URL_REDIRECT_CSV_IMPORT_MODAL = new UmbModalToken<
  UrlRedirectCsvImportModalData,
  UrlRedirectCsvImportModalValue
>("Merchello.UrlRedirectCsvImport.Modal", {
  modal: {
    type: "sidebar",
    size: "small",
  },
});
