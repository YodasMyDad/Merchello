import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbDataSourceDataMapping } from "@umbraco-cms/backoffice/repository";
import { MERCHELLO_REFUND_CAP_SCHEMA_TYPE } from "@permissions/constants.js";
import {
  formatRefundCapVerb,
  parseRefundCapVerbs,
} from "@permissions/data/from-server.management-api.mapping.js";
import type {
  MerchelloRefundCapPermissionPresentationModel,
  MerchelloRefundCapUserPermissionModel,
} from "@permissions/types/permissions.types.js";

export class MerchelloRefundCapPermissionToManagementApiDataMapping
  extends UmbControllerBase
  implements
    UmbDataSourceDataMapping<
      MerchelloRefundCapUserPermissionModel,
      MerchelloRefundCapPermissionPresentationModel
    >
{
  async map(
    data: MerchelloRefundCapUserPermissionModel,
  ): Promise<MerchelloRefundCapPermissionPresentationModel> {
    const parsedFromVerbs = parseRefundCapVerbs(data.verbs);
    const isUnlimited =
      typeof data.isUnlimited === "boolean" ? data.isUnlimited : parsedFromVerbs.isUnlimited;
    const maxRefundAmount = isUnlimited
      ? null
      : (data.maxRefundAmount ?? parsedFromVerbs.maxRefundAmount);
    const enforcePerInvoiceCumulative = isUnlimited
      ? false
      : (data.enforcePerInvoiceCumulative ?? parsedFromVerbs.enforcePerInvoiceCumulative);
    const verb = formatRefundCapVerb(
      isUnlimited,
      maxRefundAmount,
      enforcePerInvoiceCumulative,
    );

    // Echo the cap currency back so a save never rewrites "cap:10000@JPY" as a default-currency cap.
    const currencyCode = isUnlimited ? undefined : (data.currencyCode ?? undefined);

    return {
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      isUnlimited,
      maxRefundAmount,
      enforcePerInvoiceCumulative,
      currencyCode,
      verbs: [verb],
    };
  }
}

export { MerchelloRefundCapPermissionToManagementApiDataMapping as api };
