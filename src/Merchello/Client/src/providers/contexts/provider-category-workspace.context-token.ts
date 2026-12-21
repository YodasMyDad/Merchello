import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import type { MerchelloProviderCategoryWorkspaceContextBase } from "@providers/contexts/provider-category-workspaces.js";

export const MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT =
  new UmbContextToken<MerchelloProviderCategoryWorkspaceContextBase>(
    "MerchelloProviderCategoryWorkspaceContext",
  );
