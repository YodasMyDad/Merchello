export enum AuditAction {
  Created = 10,
  Updated = 20,
  Deleted = 30,
  StatusChanged = 100,
  Activated = 101,
  Deactivated = 102,
  Cancelled = 103,
  Completed = 104,
  PaymentReceived = 200,
  PaymentRefunded = 201,
  PriceChanged = 202,
  DiscountApplied = 203,
  DiscountRemoved = 204,
  StockReserved = 300,
  StockAllocated = 301,
  StockReleased = 302,
  StockAdjusted = 303,
  ShipmentCreated = 400,
  ShipmentUpdated = 401,
  Shipped = 402,
  Delivered = 403,
  Viewed = 500,
  Exported = 501,
  AccessGranted = 502,
  AccessRevoked = 503,
  Custom = 900,
}

export enum ExportFormat {
  Csv = 0,
  Json = 1,
  Pdf = 2,
}

export interface FieldChangeDto {
  fieldName: string;
  oldValue: string | null;
  newValue: string | null;
}

export interface AuditTrailEntryListItemDto {
  id: string;
  storeId: string | null;
  entityType: string;
  entityId: string;
  entityReference: string | null;
  action: AuditAction;
  actionLabel: string;
  actionCssClass: string;
  actionDescription: string | null;
  fieldName: string | null;
  changeCount: number;
  userId: string | null;
  userName: string | null;
  userEmail: string | null;
  source: string | null;
  correlationId: string | null;
  parentEntityId: string | null;
  parentEntityType: string | null;
  dateCreated: string;
}

export interface AuditTrailEntryDto extends AuditTrailEntryListItemDto {
  oldValue: string | null;
  newValue: string | null;
  changes: FieldChangeDto[];
  ipAddress: string | null;
  userAgent: string | null;
  extendedData: Record<string, unknown>;
}

export interface AuditTrailPageDto {
  items: AuditTrailEntryListItemDto[];
  pageIndex: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface AuditTrailFilterOptionsDto {
  entityTypes: string[];
  sources: string[];
}

export interface AuditTrailQueryParams {
  entityType?: string;
  entityId?: string;
  action?: AuditAction;
  userId?: string;
  source?: string;
  correlationId?: string;
  searchTerm?: string;
  fromDate?: string;
  toDate?: string;
  page?: number;
  pageSize?: number;
}

export interface AuditTrailExportRequestDto {
  format: ExportFormat;
  entityType?: string;
  entityId?: string;
  action?: AuditAction;
  userId?: string;
  source?: string;
  correlationId?: string;
  searchTerm?: string;
  fromDate?: string;
  toDate?: string;
}

export interface AuditEntryDetailModalData {
  entryId: string;
}

export interface AuditEntryDetailModalValue {
  filterCorrelationId?: string;
}
