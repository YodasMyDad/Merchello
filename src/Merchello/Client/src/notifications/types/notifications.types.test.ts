import { describe, expect, it } from "vitest";
import {
  getPriorityCategoryClass,
  PRIORITY_LEGEND,
} from "@notifications/types/notifications.types.js";

describe("notifications.types", () => {
  it("aligns PRIORITY_LEGEND ranges with backend GetPriorityCategory boundaries", () => {
    const validation = PRIORITY_LEGEND.find((item) => item.category === "Validation");
    const early = PRIORITY_LEGEND.find((item) => item.category === "Early Processing");
    const defaultBand = PRIORITY_LEGEND.find((item) => item.category === "Default");
    const core = PRIORITY_LEGEND.find((item) => item.category === "Core Processing");
    const business = PRIORITY_LEGEND.find((item) => item.category === "Business Rules");
    const late = PRIORITY_LEGEND.find((item) => item.category === "Late / External");

    expect(validation?.range).toBe("<= 500");
    expect(early?.range).toBe("501-999");
    expect(defaultBand?.range).toBe("1000");
    expect(core?.range).toBe("1001-1499");
    expect(business?.range).toBe("1500-1999");
    expect(late?.range).toBe("2000+");
  });

  it("maps every priority category to its expected CSS class", () => {
    expect(getPriorityCategoryClass("Validation")).toBe("priority-validation");
    expect(getPriorityCategoryClass("Early Processing")).toBe("priority-early");
    expect(getPriorityCategoryClass("Default")).toBe("priority-default");
    expect(getPriorityCategoryClass("Core Processing")).toBe("priority-processing");
    expect(getPriorityCategoryClass("Business Rules")).toBe("priority-business");
    expect(getPriorityCategoryClass("Late / External")).toBe("priority-external");
    expect(getPriorityCategoryClass("Unknown")).toBe("priority-default");
  });
});
