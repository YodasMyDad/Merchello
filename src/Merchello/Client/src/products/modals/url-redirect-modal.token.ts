import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { UrlRedirectDto } from "@products/types/product-seo.types.js";

export interface UrlRedirectModalData {
  redirect?: UrlRedirectDto;
  defaultProductRootId?: string | null;
  defaultProductName?: string | null;
  defaultTargetPath?: string | null;
}

export interface UrlRedirectModalValue {
  redirect: UrlRedirectDto;
}

export const MERCHELLO_URL_REDIRECT_MODAL = new UmbModalToken<
  UrlRedirectModalData,
  UrlRedirectModalValue
>("Merchello.UrlRedirect.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
