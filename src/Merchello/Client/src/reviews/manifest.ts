import { MERCHELLO_REVIEWS_ENTITY_TYPE } from "@tree/types/tree.types.js";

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

  // Review Providers tab inside Merchello.Providers.Workspace
  {
    type: "workspaceView",
    alias: "Merchello.Providers.ReviewProviders.View",
    name: "Review Providers View",
    js: () => import("@reviews/components/review-providers-list.element.js"),
    weight: 70,
    meta: {
      label: "#merchello_reviews",
      pathname: "reviews",
      icon: "icon-rate",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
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
