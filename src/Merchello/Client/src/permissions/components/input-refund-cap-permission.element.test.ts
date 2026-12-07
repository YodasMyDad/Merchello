import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbControllerBase: class {},
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: CustomElementConstructor) => base,
}));

vi.mock("@umbraco-cms/backoffice/event", () => ({
  UmbChangeEvent: class extends Event {
    constructor() {
      super("change", { bubbles: true, composed: true });
    }
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: () =>
    Promise.resolve({
      currencyCode: "GBP",
      currencySymbol: "£",
    }),
}));

import {
  formatRefundCapVerb,
  MerchelloRefundCapPermissionFromManagementApiDataMapping,
  parseRefundCapVerbs,
} from "@permissions/data/from-server.management-api.mapping.js";
import { MerchelloRefundCapPermissionToManagementApiDataMapping } from "@permissions/data/to-server.management-api.mapping.js";
import {
  MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
  MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
} from "@permissions/constants.js";
import { MerchelloInputRefundCapPermissionElement } from "@permissions/components/input-refund-cap-permission.element.js";

describe("refund cap permission mapping and editor element", () => {
  it("parses and formats refund cap verbs accurately", () => {
    expect(parseRefundCapVerbs(["cap:125.5|invoice"])).toEqual({
      isUnlimited: false,
      maxRefundAmount: 125.5,
      enforcePerInvoiceCumulative: true,
    });
    expect(parseRefundCapVerbs(["cap:50"])).toEqual({
      isUnlimited: false,
      maxRefundAmount: 50,
      enforcePerInvoiceCumulative: false,
    });
    expect(parseRefundCapVerbs(["unlimited"])).toEqual({
      isUnlimited: true,
      maxRefundAmount: null,
      enforcePerInvoiceCumulative: false,
    });
    expect(formatRefundCapVerb(false, 250, true)).toBe("cap:250|invoice");
    expect(formatRefundCapVerb(true, null, false)).toBe("unlimited");
  });

  it("round-trips server and client models preserving both permissionType and userPermissionType", async () => {
    const fromServer = new MerchelloRefundCapPermissionFromManagementApiDataMapping({} as never);
    const toServer = new MerchelloRefundCapPermissionToManagementApiDataMapping({} as never);

    const clientModel = await fromServer.map({
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      isUnlimited: false,
      maxRefundAmount: 100,
      enforcePerInvoiceCumulative: true,
      verbs: ["cap:100|invoice"],
    });

    expect(clientModel.permissionType).toBe(MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE);
    expect(clientModel.userPermissionType).toBe(MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE);
    expect(clientModel.maxRefundAmount).toBe(100);

    const serverModel = await toServer.map(clientModel);
    expect(serverModel).toEqual({
      $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
      isUnlimited: false,
      maxRefundAmount: 100,
      enforcePerInvoiceCumulative: true,
      verbs: ["cap:100|invoice"],
    });
  });

  it("emits UmbChangeEvent with updated permissions when cap toggle changes", async () => {
    const element = new MerchelloInputRefundCapPermissionElement();
    document.body.appendChild(element);
    await element.updateComplete;

    const changeListener = vi.fn();
    element.addEventListener("change", changeListener);

    const toggle = element.shadowRoot?.querySelector<HTMLElement>("#limit-refund-toggle");
    expect(toggle).not.toBeNull();
    Object.defineProperty(toggle!, "checked", { value: true, configurable: true });
    toggle!.dispatchEvent(new Event("change"));
    await element.updateComplete;

    expect(changeListener).toHaveBeenCalledTimes(1);
    expect(element.permissions).toHaveLength(1);
    expect(element.permissions[0].verbs).toEqual(["cap:100|invoice"]);
    expect(element.permissions[0].permissionType).toBe(MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE);
    expect(element.permissions[0].userPermissionType).toBe(MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE);

    element.remove();
  });
});
