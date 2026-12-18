import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbPagedModel, UmbRepositoryResponse } from "@umbraco-cms/backoffice/repository";
import type { UmbSearchProvider, UmbSearchRequestArgs } from "@umbraco-cms/backoffice/search";
import { MerchelloApi } from "@api/merchello-api.js";
import { mapBackofficeGlobalSearchItem } from "@search/utils/global-search-routing.js";
import type { MerchelloSearchResultItemModel } from "@search/types/global-search.types.js";

export class MerchelloSearchProvider
  extends UmbControllerBase
  implements UmbSearchProvider<MerchelloSearchResultItemModel, UmbSearchRequestArgs>
{
  async search(
    args: UmbSearchRequestArgs,
  ): Promise<UmbRepositoryResponse<UmbPagedModel<MerchelloSearchResultItemModel>>> {
    const query = args.query?.trim() ?? "";
    if (!query) {
      return { data: { total: 0, items: [] } };
    }

    const { data, error } = await MerchelloApi.searchBackofficeGlobal({
      query,
      skip: args.paging?.skip ?? 0,
      take: args.paging?.take ?? 20,
    });

    if (error || !data) {
      return {
        data: { total: 0, items: [] },
        error: error as never,
      };
    }

    return {
      data: {
        total: data.total,
        items: data.items.map(mapBackofficeGlobalSearchItem),
      },
    };
  }
}

export { MerchelloSearchProvider as api };
