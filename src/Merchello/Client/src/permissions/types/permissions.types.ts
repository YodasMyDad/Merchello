export interface CurrentUserPermissionsDto {
  hasSectionAccess: boolean;
  isAdmin: boolean;
  enforcementMode: string;
  permissions: string[];
  canRefund: boolean;
  isRefundUnlimited: boolean;
  maxRefundAmount: number | null;
  enforceRefundCapPerInvoice: boolean;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
}

export interface EffectiveRefundCap {
  canRefund: boolean;
  isUnlimited: boolean;
  maxRefundAmount: number | null;
  enforcePerInvoiceCumulative: boolean;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
}

export interface MerchelloRefundCapPermissionPresentationModel {
  $type: "MerchelloRefundCapPermissionPresentationModel";
  isUnlimited: boolean;
  maxRefundAmount: number | null;
  enforcePerInvoiceCumulative: boolean;
  /** ISO 4217 currency of `maxRefundAmount` (e.g. "JPY"); absent/null means the default store currency. */
  currencyCode?: string | null;
  verbs: string[];
}

export interface MerchelloRefundCapUserPermissionModel {
  $type: "MerchelloRefundCapPermissionPresentationModel";
  /** Used by Umbraco's user-group create() data source. */
  permissionType: string;
  /** Used by Umbraco's user-group update() data source. */
  userPermissionType: string;
  isUnlimited: boolean;
  maxRefundAmount: number | null;
  enforcePerInvoiceCumulative: boolean;
  /** ISO 4217 currency of `maxRefundAmount` (e.g. "JPY"); absent/null means the default store currency. */
  currencyCode?: string | null;
  verbs: string[];
}
