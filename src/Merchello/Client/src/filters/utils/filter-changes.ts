import type { ProductFilterDto, UpdateFilterDto } from "@filters/types/filters.types.js";

/** The API ignores a null image, so "no image" has its own ID. */
const NO_IMAGE = "00000000-0000-0000-0000-000000000000";

export interface FilterFormValues {
  name: string;
  hexColour: string;
  image: string | null;
}

/** Builds a save request with only what the user edited. A cleared colour or image is sent as an explicit "none". */
export function buildFilterChanges(loaded: ProductFilterDto, current: FilterFormValues): UpdateFilterDto {
  const changes: UpdateFilterDto = {};
  if (current.name !== loaded.name) changes.name = current.name;
  if (current.hexColour !== (loaded.hexColour ?? "")) changes.hexColour = current.hexColour;
  if ((current.image || null) !== (loaded.image || null)) changes.image = current.image || NO_IMAGE;
  return changes;
}
