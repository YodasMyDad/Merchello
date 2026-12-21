import { UmbGlobalSearchBase } from "@umbraco-cms/backoffice/search";
import type { UmbPagedModel, UmbRepositoryResponse } from "@umbraco-cms/backoffice/repository";
import type { UmbSearchRequestArgs } from "@umbraco-cms/backoffice/search";
import type { MerchelloSearchProvider } from "@search/merchello.search-provider.js";
import type { MerchelloSearchResultItemModel } from "@search/types/global-search.types.js";

export class MerchelloGlobalSearch extends UmbGlobalSearchBase<MerchelloSearchProvider> {
  override async search(
    args: UmbSearchRequestArgs,
  ): Promise<UmbRepositoryResponse<UmbPagedModel<MerchelloSearchResultItemModel>>> {
    await this._init;
    if (!this._searchProvider) {
      return { data: { total: 0, items: [] } };
    }

    return await this._searchProvider.search(args);
  }
}

export { MerchelloGlobalSearch as api };
