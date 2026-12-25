import { describe, expect, it } from "vitest";
import type { ProductFilterDto } from "@filters/types/filters.types.js";
import { buildFilterChanges } from "@filters/utils/filter-changes.js";

const loaded = { id: "f", name: "Red", hexColour: "#ff0000", image: "image-1" } as ProductFilterDto;
const form = { name: "Red", hexColour: "#ff0000", image: "image-1" as string | null };

describe("buildFilterChanges", () => {
  it("sends only the edited field", () => {
    expect(buildFilterChanges(loaded, form)).toEqual({});
    expect(buildFilterChanges(loaded, { ...form, name: "Crimson" })).toEqual({ name: "Crimson" });
  });

  it("sends a cleared colour and image as an explicit none", () => {
    expect(buildFilterChanges(loaded, { ...form, hexColour: "", image: null })).toEqual({
      hexColour: "",
      image: "00000000-0000-0000-0000-000000000000",
    });
  });

  it("does not see a filter without colour or image as edited", () => {
    const plain = { id: "f", name: "Red" } as ProductFilterDto;
    expect(buildFilterChanges(plain, { name: "Red", hexColour: "", image: null })).toEqual({});
  });
});
