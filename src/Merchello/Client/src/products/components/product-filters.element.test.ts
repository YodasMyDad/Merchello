import { afterEach, beforeEach, describe, expect, it } from "vitest";
import type { ProductFilterGroupDto } from "@filters/types/filters.types.js";
import type {
  BatchFiltersChangeDetail,
  FiltersChangeDetail,
  MerchelloProductFiltersElement,
} from "@products/components/product-filters.element.js";
import "@products/components/product-filters.element.js";

const FILTER_GROUPS: ProductFilterGroupDto[] = [
  {
    id: "grp-1",
    name: "Material",
    sortOrder: 0,
    filters: [
      { id: "f-cotton", name: "Cotton", hexColour: null, image: null, sortOrder: 0, filterGroupId: "grp-1", productCount: 0 },
      { id: "f-wool", name: "Wool", hexColour: null, image: null, sortOrder: 1, filterGroupId: "grp-1", productCount: 0 },
      { id: "f-linen", name: "Linen", hexColour: null, image: null, sortOrder: 2, filterGroupId: "grp-1", productCount: 0 },
    ],
  },
];

describe("Phase 3: merchello-product-filters single-variant and multi-variant batch modes", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: () => {},
        setValidity: () => {},
        checkValidity: () => true,
        reportValidity: () => true,
        states: new Set(),
        form: null,
        labels: [],
        shadowRoot: null,
        validationMessage: "",
        validity: { valid: true },
        willValidate: false,
      }) as unknown as ElementInternals;
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    document.body.innerHTML = "";
  });

  it("emits filters-change in single-variant mode", async () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.filterGroups = FILTER_GROUPS;
    el.assignedFilterIds = ["f-cotton"];
    el.variantCount = 1;
    document.body.appendChild(el);
    await el.updateComplete;

    const events: FiltersChangeDetail[] = [];
    el.addEventListener("filters-change", (e) => {
      events.push((e as CustomEvent<FiltersChangeDetail>).detail);
    });

    (el as unknown as { _handleSingleFilterToggle(id: string, checked: boolean): void })._handleSingleFilterToggle(
      "f-wool",
      true,
    );

    expect(events).toEqual([{ filterIds: ["f-cotton", "f-wool"] }]);
  });

  it("cycles mixed per-variant filters cleanly without mutating untouched mixed filters", async () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.filterGroups = FILTER_GROUPS;
    el.variantCount = 3;
    // f-cotton on all 3 variants, f-wool on 1/3 (mixed), f-linen on 0/3
    el.filterVariantCounts = {
      "f-cotton": 3,
      "f-wool": 1,
    };
    el.pendingAddFilterIds = [];
    el.pendingRemoveFilterIds = [];
    document.body.appendChild(el);
    await el.updateComplete;

    // Renders batch mode intro and Mixed badge for f-wool
    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Manage Filters Across Variants");
    expect(text).toContain("1/3 variants");
    expect(text).toContain("Mixed");

    const batchEvents: BatchFiltersChangeDetail[] = [];
    el.addEventListener("batch-filters-change", (e) => {
      const detail = (e as CustomEvent<BatchFiltersChangeDetail>).detail;
      batchEvents.push(detail);
      el.pendingAddFilterIds = detail.addFilterIds;
      el.pendingRemoveFilterIds = detail.removeFilterIds;
    });

    const toggle = (id: string) =>
      (el as unknown as { _handleBatchFilterToggle(filterId: string): void })._handleBatchFilterToggle(id);

    // 1. Add an unassigned filter (f-linen) -> stages add only; untouched mixed f-wool stays absent from deltas
    toggle("f-linen");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen"],
      removeFilterIds: [],
    });

    // 2. Toggle mixed filter (f-wool): Mixed -> Apply to all
    toggle("f-wool");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen", "f-wool"],
      removeFilterIds: [],
    });

    // 3. Toggle mixed filter again: Apply to all -> Remove from all
    toggle("f-wool");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen"],
      removeFilterIds: ["f-wool"],
    });

    // 4. Toggle mixed filter a third time: Remove from all -> Restore original mixed state
    toggle("f-wool");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen"],
      removeFilterIds: [],
    });

    // 5. Toggle a fully-assigned filter (f-cotton): All -> Remove from all
    toggle("f-cotton");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen"],
      removeFilterIds: ["f-cotton"],
    });

    // 6. Reset single pending filter
    (el as unknown as { _handleResetPendingFilter(filterId: string): void })._handleResetPendingFilter("f-cotton");
    expect(batchEvents[batchEvents.length - 1]).toEqual({
      addFilterIds: ["f-linen"],
      removeFilterIds: [],
    });
  });

  it("exposes checked/indeterminate state accurately for all, mixed, none, and pending actions", () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.variantCount = 4;
    el.filterVariantCounts = { all: 4, mixed: 2 };
    el.pendingAddFilterIds = ["adding"];
    el.pendingRemoveFilterIds = ["removing"];

    const inspect = (id: string) =>
      (
        el as unknown as {
          _getEffectiveMultiVariantState(filterId: string): {
            checked: boolean;
            indeterminate: boolean;
            assignedCount: number;
            pendingAction: "add" | "remove" | null;
          };
        }
      )._getEffectiveMultiVariantState(id);

    expect(inspect("all")).toEqual({ checked: true, indeterminate: false, assignedCount: 4, pendingAction: null });
    expect(inspect("mixed")).toEqual({ checked: true, indeterminate: true, assignedCount: 2, pendingAction: null });
    expect(inspect("none")).toEqual({ checked: false, indeterminate: false, assignedCount: 0, pendingAction: null });
    expect(inspect("adding")).toEqual({ checked: true, indeterminate: false, assignedCount: 0, pendingAction: "add" });
    expect(inspect("removing")).toEqual({ checked: false, indeterminate: false, assignedCount: 0, pendingAction: "remove" });
  });
});
