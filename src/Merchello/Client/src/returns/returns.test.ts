import { describe, expect, it } from "vitest";
import {
  getExpectedReturnCondition,
  isConditionResellable,
  ReturnLineItemCondition,
  ReturnStatus,
  ReturnType,
} from "@returns/types/return.types.js";
import { manifests as returnsManifests } from "@returns/manifest.js";
import { manifests as settingsManifests } from "@settings/manifest.js";
import {
  getReturnDetailHref,
  getReturnsListHref,
  RETURNS_ENTITY_TYPE,
} from "@shared/utils/navigation.js";
import { localizeStatusLabel } from "@localization/utils/localize.js";

describe("Returns (RMA) frontend contracts and helpers", () => {
  it("classifies resellable vs non-restockable inspection conditions accurately", () => {
    expect(isConditionResellable(ReturnLineItemCondition.New)).toBe(true);
    expect(isConditionResellable(ReturnLineItemCondition.LikeNew)).toBe(true);
    expect(isConditionResellable(ReturnLineItemCondition.Used)).toBe(true);
    expect(isConditionResellable(ReturnLineItemCondition.Damaged)).toBe(false);
    expect(isConditionResellable(ReturnLineItemCondition.Defective)).toBe(false);
    expect(isConditionResellable(ReturnLineItemCondition.Unknown)).toBe(false);
  });

  it.each([
    ["Defective or faulty", ReturnLineItemCondition.Defective],
    ["Item damaged in transit", ReturnLineItemCondition.Damaged],
    ["Wrong size or fit", ReturnLineItemCondition.New],
    [undefined, ReturnLineItemCondition.New],
  ])("expects the condition that belongs to the reason %s", (reason, condition) => {
    expect(getExpectedReturnCondition(reason)).toBe(condition);
  });

  it("registers the returns workspace, list view, and all 6 workflow modals including partial restock", () => {
    const aliases = returnsManifests.map((m) => m.alias);
    expect(aliases).toContain("Merchello.Returns.Workspace");
    expect(aliases).toContain("Merchello.Returns.ListView");
    expect(aliases).toContain("Merchello.CreateReturn.Modal");
    expect(aliases).toContain("Merchello.ApproveReturn.Modal");
    expect(aliases).toContain("Merchello.RejectReturn.Modal");
    expect(aliases).toContain("Merchello.ReceiveReturn.Modal");
    expect(aliases).toContain("Merchello.RestockReturn.Modal");
    expect(aliases).toContain("Merchello.ProcessReturnRefund.Modal");
  });

  it("registers sidebar modals for Return Reasons and Custom Order Statuses in settings manifests", () => {
    const aliases = settingsManifests.map((m) => m.alias);
    expect(aliases).toContain("Merchello.ReturnReason.Modal");
    expect(aliases).toContain("Merchello.CustomOrderStatus.Modal");
  });

  it("builds canonical workspace navigation URLs for returns list and detail", () => {
    expect(RETURNS_ENTITY_TYPE).toBe("merchello-returns");
    expect(getReturnsListHref()).toBe("section/merchello/workspace/merchello-returns/edit/returns");
    expect(getReturnDetailHref("11111111-1111-1111-1111-111111111111")).toBe(
      "section/merchello/workspace/merchello-returns/edit/returns/11111111-1111-1111-1111-111111111111",
    );
  });

  it("exposes expected ReturnStatus and ReturnType enum values matching C# backend contracts", () => {
    expect(ReturnStatus.Requested).toBe(10);
    expect(ReturnStatus.Approved).toBe(30);
    expect(ReturnStatus.Rejected).toBe(40);
    expect(ReturnStatus.InTransit).toBe(50);
    expect(ReturnStatus.Received).toBe(60);
    expect(ReturnStatus.Completed).toBe(80);
    expect(ReturnStatus.Cancelled).toBe(90);

    expect(ReturnType.Refund).toBe(1);
    expect(ReturnType.Exchange).toBe(2);
    expect(ReturnType.StoreCredit).toBe(3);

    expect(localizeStatusLabel(undefined, "Requested")).toBe("Requested");
    expect(localizeStatusLabel(undefined, "Approved")).toBe("Approved");
    expect(localizeStatusLabel(undefined, "In Transit")).toBe("In Transit");
    expect(localizeStatusLabel(undefined, "Received")).toBe("Received");
    expect(localizeStatusLabel(undefined, "Cancelled")).toBe("Cancelled");
  });
});
