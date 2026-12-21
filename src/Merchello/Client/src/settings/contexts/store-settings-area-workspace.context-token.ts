import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import type { MerchelloSettingsAreaWorkspaceContextBase } from "@settings/contexts/store-settings-area-workspaces.js";

export const MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT =
  new UmbContextToken<MerchelloSettingsAreaWorkspaceContextBase>(
    "MerchelloSettingsAreaWorkspaceContext",
  );
