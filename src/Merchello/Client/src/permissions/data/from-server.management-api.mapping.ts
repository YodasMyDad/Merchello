import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbDataSourceDataMapping } from "@umbraco-cms/backoffice/repository";
import {
  MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
  MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
} from "@permissions/constants.js";
import type {
  MerchelloRefundCapPermissionPresentationModel,
  MerchelloRefundCapUserPermissionModel,
} from "@permissions/types/permissions.types.js";

const UNLIMITED_VERB = "unlimited";
const CAP_PREFIX = "cap:";
const INVOICE_SUFFIX = "|invoice";

export function parseRefundCapVerbs(verbs: readonly string[] | undefined): {
  isUnlimited: boolean;
  maxRefundAmount: number | null;
  enforcePerInvoiceCumulative: boolean;
} {
  if (!verbs || verbs.length === 0) {
    return {
      isUnlimited: true,
      maxRefundAmount: null,
      enforcePerInvoiceCumulative: false,
    };
  }

  for (const rawVerb of verbs) {
    const trimmed = rawVerb.trim().toLowerCase();
    if (trimmed === UNLIMITED_VERB) {
      return {
        isUnlimited: true,
        maxRefundAmount: null,
        enforcePerInvoiceCumulative: false,
      };
    }

    if (trimmed.startsWith(CAP_PREFIX)) {
      let body = trimmed.slice(CAP_PREFIX.length);
      let enforcePerInvoiceCumulative = false;
      if (body.endsWith(INVOICE_SUFFIX)) {
        enforcePerInvoiceCumulative = true;
        body = body.slice(0, -INVOICE_SUFFIX.length);
      }

      const parsedAmount = Number(body);
      if (Number.isFinite(parsedAmount) && parsedAmount >= 0) {
        return {
          isUnlimited: false,
          maxRefundAmount: parsedAmount,
          enforcePerInvoiceCumulative,
        };
      }
    }
  }

  return {
    isUnlimited: true,
    maxRefundAmount: null,
    enforcePerInvoiceCumulative: false,
  };
}

export function formatRefundCapVerb(
  isUnlimited: boolean,
  maxRefundAmount: number | null,
  enforcePerInvoiceCumulative: boolean,
): string {
  if (isUnlimited || maxRefundAmount === null || !Number.isFinite(maxRefundAmount) || maxRefundAmount < 0) {
    return UNLIMITED_VERB;
  }

  const normalizedAmount = String(maxRefundAmount);
  return enforcePerInvoiceCumulative
    ? `${CAP_PREFIX}${normalizedAmount}${INVOICE_SUFFIX}`
    : `${CAP_PREFIX}${normalizedAmount}`;
}

export class MerchelloRefundCapPermissionFromManagementApiDataMapping
  extends UmbControllerBase
  implements
    UmbDataSourceDataMapping<
      MerchelloRefundCapPermissionPresentationModel,
      MerchelloRefundCapUserPermissionModel
    >
{
  async map(
    data: MerchelloRefundCapPermissionPresentationModel,
  ): Promise<MerchelloRefundCapUserPermissionModel> {
    const verbs = Array.isArray(data.verbs) ? data.verbs : [];
    const parsedFromVerbs = parseRefundCapVerbs(verbs);

    const isUnlimited =
      typeof data.isUnlimited === "boolean" ? data.isUnlimited : parsedFromVerbs.isUnlimited;
    const maxRefundAmount = isUnlimited
      ? null
      : (data.maxRefundAmount ?? parsedFromVerbs.maxRefundAmount);
    const enforcePerInvoiceCumulative = isUnlimited
      ? false
      : (data.enforcePerInvoiceCumulative ?? parsedFromVerbs.enforcePerInvoiceCumulative);
    const normalizedVerb = formatRefundCapVerb(
      isUnlimited,
      maxRefundAmount,
      enforcePerInvoiceCumulative,
    );

    return {
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      permissionType: MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
      userPermissionType: MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
      isUnlimited,
      maxRefundAmount,
      enforcePerInvoiceCumulative,
      currencyCode: isUnlimited ? undefined : (data.currencyCode ?? undefined),
      verbs: verbs.length > 0 ? [...verbs] : [normalizedVerb],
    };
  }
}

export { MerchelloRefundCapPermissionFromManagementApiDataMapping as api };
