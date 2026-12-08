import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { PreviewEmailDraftDto } from "@email/types/email.types.js";

export interface EmailPreviewModalData {
  configurationId?: string;
  draft?: PreviewEmailDraftDto;
}

export interface EmailPreviewModalValue {
  testSent?: boolean;
}

export const MERCHELLO_EMAIL_PREVIEW_MODAL = new UmbModalToken<
  EmailPreviewModalData,
  EmailPreviewModalValue
>("Merchello.Email.Preview.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
