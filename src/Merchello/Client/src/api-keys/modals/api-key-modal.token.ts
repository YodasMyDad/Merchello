import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ApiKeyModalData, ApiKeyModalValue } from "@api-keys/types/api-keys.types.js";

export const MERCHELLO_API_KEY_MODAL = new UmbModalToken<
  ApiKeyModalData,
  ApiKeyModalValue
>("Merchello.ApiKey.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
