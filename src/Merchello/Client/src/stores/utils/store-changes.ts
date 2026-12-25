import type { StoreDomainChangeDto, StoreDomainDto, StoreDomainInputDto } from "@stores/types/store.types.js";
import { isSameSetting } from "@settings/utils/setting-changes.js";

/**
 * Compares the store the page loaded with what the user made of it, so a save sends only the user's own changes. A
 * colleague may add products, warehouses or domains to the same store while the page is open.
 */

/** A domain row on the page. A row without an ID is new. */
export interface StoreDomainDraft extends StoreDomainInputDto {
  id?: string;
}

export interface IdChanges {
  added: string[];
  removed: string[];
}

export function getIdChanges(loaded: readonly string[] | undefined, current: readonly string[]): IdChanges {
  const isIn = (ids: readonly string[], id: string): boolean =>
    ids.some((other) => other.toLowerCase() === id.toLowerCase());
  const before = loaded ?? [];
  return {
    added: current.filter((id) => !isIn(before, id)),
    removed: before.filter((id) => !isIn(current, id)),
  };
}

export function hasIdChanges({ added, removed }: IdChanges): boolean {
  return added.length > 0 || removed.length > 0;
}

/** Makes the user's changes again on a list that was loaded later. */
export function applyIdChanges(latest: readonly string[], { added, removed }: IdChanges): string[] {
  const kept = getIdChanges(removed, latest).added;
  return [...kept, ...getIdChanges(kept, added).added];
}

export function toDomainDraft(domain: StoreDomainDto): StoreDomainDraft {
  return { id: domain.id, ...toDomainInput(domain) };
}

function toDomainInput(domain: StoreDomainInputDto): StoreDomainInputDto {
  return {
    umbracoRootKey: domain.umbracoRootKey?.trim() || null,
    hostname: domain.hostname?.trim() || null,
    pathPrefix: domain.pathPrefix?.trim() || null,
    culture: domain.culture?.trim() || null,
    isPrimary: Boolean(domain.isPrimary),
  };
}

export function buildDomainChanges(loaded: StoreDomainDto[], current: StoreDomainDraft[]): StoreDomainChangeDto[] {
  const removed = loaded
    .filter((domain) => !current.some((row) => row.id === domain.id))
    .map((domain) => ({ id: domain.id, expectedValue: toDomainInput(domain) }));

  const saved = current.flatMap((row): StoreDomainChangeDto[] => {
    const before = loaded.find((domain) => domain.id === row.id);
    const value = toDomainInput(row);
    if (!before) return [{ value }];
    const expectedValue = toDomainInput(before);
    return isSameSetting(value, expectedValue) ? [] : [{ id: before.id, value, expectedValue }];
  });

  return [...removed, ...saved];
}

/** After a refused save: the domains as they are now, with the user's own edits on top. */
export function mergeDomainEdits(
  loaded: StoreDomainDto[],
  current: StoreDomainDraft[],
  live: StoreDomainDto[],
): StoreDomainDraft[] {
  const isEdited = (row: StoreDomainDraft): boolean => {
    const before = loaded.find((domain) => domain.id === row.id);
    return (
      !before ||
      !isSameSetting({ ...toDomainInput(row), isPrimary: false }, { ...toDomainInput(before), isPrimary: false })
    );
  };

  const kept = live.flatMap((domain): StoreDomainDraft[] => {
    const row = current.find((draft) => draft.id === domain.id);
    if (!row) return loaded.some((before) => before.id === domain.id) ? [] : [toDomainDraft(domain)];
    return [isEdited(row) ? { ...row, isPrimary: domain.isPrimary } : toDomainDraft(domain)];
  });
  // Rows the user added, and edited rows that somebody else removed
  const added = current.filter((row) => isEdited(row) && !live.some((domain) => domain.id === row.id));
  const merged = [...kept, ...added.map((row) => ({ ...row, id: undefined, isPrimary: false }))];

  const primary = current.find((row) => row.isPrimary);
  const hasChosenPrimary = primary && !loaded.some((domain) => domain.id === primary.id && domain.isPrimary);
  if (!hasChosenPrimary) return merged;

  const primaryIndex = added.includes(primary)
    ? kept.length + added.indexOf(primary)
    : kept.findIndex((row) => row.id === primary.id);
  return primaryIndex < 0 ? merged : merged.map((row, index) => ({ ...row, isPrimary: index === primaryIndex }));
}
