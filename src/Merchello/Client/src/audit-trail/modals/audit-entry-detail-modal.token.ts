import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type {
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue,
} from "@audit-trail/types/audit-trail.types.js";

export const MERCHELLO_AUDIT_ENTRY_DETAIL_MODAL = new UmbModalToken<
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue
>("Merchello.AuditEntryDetail.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
