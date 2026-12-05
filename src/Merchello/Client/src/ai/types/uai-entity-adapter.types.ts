import type { UmbApi, ManifestBase } from "@umbraco-cms/backoffice/extension-api";
import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";

/**
 * Extension type alias defined by Umbraco.AI (`@umbraco-ai/core`).
 * Registered passively in Umbraco's extension registry so zero runtime coupling
 * to Umbraco.AI is required — adapters activate automatically when Umbraco.AI is installed.
 */
export const UAI_ENTITY_ADAPTER_EXTENSION_TYPE = "uaiEntityAdapter" as const;

export interface UaiSerializedProperty {
  alias: string;
  label: string;
  editorAlias: string;
  value: unknown;
  culture: string | null;
  segment: string | null;
}

export interface UaiSerializedEntity {
  entityType: string;
  unique: string;
  name: string;
  parentUnique?: string | null;
  culture?: string | null;
  segment?: string | null;
  data: Record<string, unknown>;
}

export interface UaiValueChange {
  path: string;
  value: unknown;
  culture?: string;
  segment?: string;
}

export interface UaiValueChangeResult {
  success: boolean;
  error?: string;
}

export interface UaiPersistResult {
  success: boolean;
  error?: string;
}

export interface UaiEntityAdapterApi extends UmbApi {
  readonly entityType: string;
  canHandle(workspaceContext: unknown): boolean;
  getName(workspaceContext: unknown): string;
  getNameObservable?(workspaceContext: unknown): Observable<string | undefined> | undefined;
  getIcon?(workspaceContext: unknown): string | undefined;
  getIconObservable?(workspaceContext: unknown): Observable<string | undefined> | undefined;
  serializeForLlm(
    workspaceContext: unknown,
    activeVariant?: { culture: string | null; segment: string | null },
  ): Promise<UaiSerializedEntity>;
  applyValueChange?(workspaceContext: unknown, change: UaiValueChange): Promise<UaiValueChangeResult>;
  save?(workspaceContext: unknown): Promise<UaiPersistResult>;
  destroy(): void;
}

export interface ManifestUaiEntityAdapter extends ManifestBase {
  type: typeof UAI_ENTITY_ADAPTER_EXTENSION_TYPE;
  forEntityType: string;
  detectable?: boolean;
  api: () => Promise<{ default: new () => UaiEntityAdapterApi; api?: new () => UaiEntityAdapterApi }>;
}

declare global {
  interface UmbExtensionManifestMap {
    uaiEntityAdapter: ManifestUaiEntityAdapter;
  }
}
