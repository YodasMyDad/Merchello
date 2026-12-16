import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { DocumentTemplateDto } from "@orders/types/order.types.js";

export type DocumentTemplateModalTab = "settings" | "content" | "preview";

export interface DocumentTemplateModalData {
  template?: DocumentTemplateDto;
  readOnly?: boolean;
  initialTab?: DocumentTemplateModalTab;
}

export interface DocumentTemplateModalValue {
  isSaved: boolean;
}

export const MERCHELLO_DOCUMENT_TEMPLATE_MODAL = new UmbModalToken<
  DocumentTemplateModalData,
  DocumentTemplateModalValue
>("Merchello.DocumentTemplate.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
