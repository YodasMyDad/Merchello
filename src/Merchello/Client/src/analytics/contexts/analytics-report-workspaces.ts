import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import { MERCHELLO_ANALYTICS_REPORT_WORKSPACE_CONTEXT } from "@analytics/contexts/analytics-report-workspace.context-token.js";
import {
  getAnalyticsReportByKey,
  type AnalyticsChildReportKey,
  type AnalyticsReportDefinition,
} from "@analytics/types/analytics-report.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export class MerchelloAnalyticsReportWorkspaceContextBase
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias: string;
  readonly report: AnalyticsReportDefinition;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique: UmbStringState<string>;
  readonly unique;

  constructor(host: UmbControllerHost, reportKey: AnalyticsChildReportKey) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());
    this.provideContext(MERCHELLO_ANALYTICS_REPORT_WORKSPACE_CONTEXT, this);

    this.report = getAnalyticsReportByKey(reportKey);
    this.workspaceAlias = this.report.workspaceAlias;
    this.#unique = new UmbStringState<string>(this.report.key);
    this.unique = this.#unique.asObservable();

    this.#entityContext.setEntityType(this.report.entityType);
    this.#entityContext.setUnique(this.report.key);

    new MerchelloTreeExpansionController(this, this.report.entityType, this.report.key);

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@analytics/components/analytics-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue(this.report.key);
        },
      },
      {
        path: "",
        redirectTo: `edit/${this.report.key}`,
      },
    ]);
  }

  getEntityType(): string {
    return this.report.entityType;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export class MerchelloAnalyticsTaxWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "tax");
  }
}

export class MerchelloAnalyticsProductsWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "products");
  }
}

export class MerchelloAnalyticsDimensionsWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "dimensions");
  }
}

export class MerchelloAnalyticsPaymentsWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "payments");
  }
}

export class MerchelloAnalyticsInventoryWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "inventory");
  }
}

export class MerchelloAnalyticsCohortsWorkspaceContext extends MerchelloAnalyticsReportWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "cohorts");
  }
}
