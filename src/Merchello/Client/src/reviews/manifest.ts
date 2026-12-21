import { MERCHELLO_PROVIDER_REVIEWS_WORKSPACE_ALIAS } from "@providers/types/provider-category.types.js";
import {
  MERCHELLO_PROVIDER_REVIEWS_ENTITY_TYPE,
  MERCHELLO_REVIEWS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Reviews Moderation Workspace
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Reviews.Workspace",
    name: "Merchello Reviews Workspace",
    api: () => import("@reviews/contexts/reviews-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_REVIEWS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Reviews.ListView",
    name: "Reviews List View",
    js: () => import("@reviews/components/reviews-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_reviews",
      pathname: "list",
      icon: "icon-rate",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Reviews.Workspace",
      },
    ],
  },

  // Child workspace for Review Providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_REVIEWS_WORKSPACE_ALIAS,
    name: "Merchello Review Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloReviewProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_REVIEWS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Providers.ReviewProviders.View",
    name: "Review Providers View",
    js: () => import("@reviews/components/review-providers-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_reviews",
      pathname: "reviews",
      icon: "icon-rate",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_REVIEWS_WORKSPACE_ALIAS,
      },
    ],
  },

  // Modals
  {
    type: "modal",
    alias: "Merchello.ReviewDetail.Modal",
    name: "Merchello Review Detail Modal",
    js: () => import("@reviews/modals/review-detail-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.ReviewProviderConfig.Modal",
    name: "Merchello Review Provider Config Modal",
    js: () => import("@reviews/modals/review-provider-config-modal.element.js"),
  },
];
