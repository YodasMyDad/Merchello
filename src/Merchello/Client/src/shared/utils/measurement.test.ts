import { describe, expect, it } from "vitest";
import {
  CM_TO_IN,
  KG_TO_LB,
  cmToDisplayLength,
  displayLengthToCm,
  displayWeightToKg,
  formatDimensions,
  formatWeight,
  getLengthUnitLabel,
  getWeightUnitLabel,
  isImperialSystem,
  kgToDisplayWeight,
} from "./measurement.js";

describe("measurement utilities", () => {
  it("detects metric vs imperial systems accurately", () => {
    expect(isImperialSystem(0)).toBe(false);
    expect(isImperialSystem("Metric")).toBe(false);
    expect(isImperialSystem(undefined)).toBe(false);
    expect(isImperialSystem(10)).toBe(true);
    expect(isImperialSystem("Imperial")).toBe(true);
    expect(getWeightUnitLabel(0)).toBe("kg");
    expect(getWeightUnitLabel(10)).toBe("lb");
    expect(getLengthUnitLabel(0)).toBe("cm");
    expect(getLengthUnitLabel(10)).toBe("in");
  });

  it("converts kg <-> lb cleanly while preserving canonical metric values", () => {
    expect(kgToDisplayWeight(1, 0)).toBe(1);
    expect(kgToDisplayWeight(1, 10)).toBeCloseTo(KG_TO_LB, 2);
    expect(displayWeightToKg(2.2046, 10)).toBeCloseTo(1, 3);
    expect(displayWeightToKg(5, 0)).toBe(5);
    expect(kgToDisplayWeight(null, 10)).toBeNull();
    expect(displayWeightToKg(undefined, 10)).toBeNull();
  });

  it("converts cm <-> in cleanly while preserving canonical metric values", () => {
    expect(cmToDisplayLength(10, 0)).toBe(10);
    expect(cmToDisplayLength(10, 10)).toBeCloseTo(10 * CM_TO_IN, 2);
    expect(displayLengthToCm(3.937, 10)).toBeCloseTo(10, 2);
    expect(cmToDisplayLength(null, 10)).toBeNull();
    expect(displayLengthToCm(undefined, 10)).toBeNull();
  });

  it("formats weights and dimensions with unit labels", () => {
    expect(formatWeight(2.5, 0)).toBe("2.5 kg");
    expect(formatWeight(1, 10)).toBe("2.2 lb");
    expect(formatWeight(null, 0)).toBe("-");
    expect(formatDimensions(20, 10, 5, 0)).toBe("20 × 10 × 5 cm");
    expect(formatDimensions(25.4, 12.7, 5.08, 10)).toBe("10 × 5 × 2 in");
    expect(formatDimensions(null, null, null, 0)).toBe("-");
  });
});
