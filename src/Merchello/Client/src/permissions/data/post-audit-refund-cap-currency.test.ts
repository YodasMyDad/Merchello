import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

import { MERCHELLO_REFUND_CAP_SCHEMA_TYPE } from "@permissions/constants.js";
import { MerchelloRefundCapPermissionFromManagementApiDataMapping } from "@permissions/data/from-server.management-api.mapping.js";
import { MerchelloRefundCapPermissionToManagementApiDataMapping } from "@permissions/data/to-server.management-api.mapping.js";

// Post-audit BO-5: a currency-qualified refund cap (cap:10000@JPY) must survive a user-group save round-trip.
describe("refund cap currency round-trip (post-audit BO-5)", () => {
  it("echoes the server's currencyCode back on save", async () => {
    const fromServer = new MerchelloRefundCapPermissionFromManagementApiDataMapping({} as never);
    const toServer = new MerchelloRefundCapPermissionToManagementApiDataMapping({} as never);

    const clientModel = await fromServer.map({
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      isUnlimited: false,
      maxRefundAmount: 10000,
      enforcePerInvoiceCumulative: true,
      currencyCode: "JPY",
      verbs: ["cap:10000@JPY|invoice"],
    });
    expect(clientModel.currencyCode).toBe("JPY");

    const serverModel = await toServer.map(clientModel);
    expect(serverModel.currencyCode).toBe("JPY");
    expect(serverModel.maxRefundAmount).toBe(10000);
  });

  it("drops the currency for an unlimited cap", async () => {
    const toServer = new MerchelloRefundCapPermissionToManagementApiDataMapping({} as never);

    const serverModel = await toServer.map({
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      permissionType: "x",
      userPermissionType: "x",
      isUnlimited: true,
      maxRefundAmount: null,
      enforcePerInvoiceCumulative: false,
      currencyCode: "JPY",
      verbs: ["unlimited"],
    });

    expect(serverModel.currencyCode).toBeUndefined();
    expect(serverModel.verbs).toEqual(["unlimited"]);
  });
});
