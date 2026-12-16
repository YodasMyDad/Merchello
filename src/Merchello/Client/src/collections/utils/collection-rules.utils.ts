import type {
  CollectionRuleDto,
  CollectionRuleField,
  CollectionRuleOperator,
  CollectionSortOrder,
} from "@products/types/product.types.js";

export const COLLECTION_RULE_FIELDS: readonly CollectionRuleField[] = [
  "Price",
  "CompareAtPrice",
  "OnSale",
  "InStock",
  "Tag",
  "Vendor",
  "ProductType",
  "Title",
  "DateCreated",
];

export const COLLECTION_SORT_ORDERS: readonly CollectionSortOrder[] = [
  "Featured",
  "BestSelling",
  "TitleAsc",
  "TitleDesc",
  "PriceAsc",
  "PriceDesc",
  "Newest",
  "Oldest",
];

export function getSupportedOperatorsForField(field: CollectionRuleField): CollectionRuleOperator[] {
  switch (field) {
    case "Price":
    case "CompareAtPrice":
    case "DateCreated":
      return ["Equals", "NotEquals", "GreaterThan", "LessThan"];
    case "OnSale":
    case "InStock":
      return ["Equals", "NotEquals"];
    case "Tag":
    case "Vendor":
    case "ProductType":
    case "Title":
      return ["Equals", "NotEquals", "Contains", "StartsWith"];
  }
}

export function getDefaultValueForField(field: CollectionRuleField): string {
  switch (field) {
    case "OnSale":
    case "InStock":
      return "true";
    case "DateCreated":
      return "30d";
    default:
      return "";
  }
}

export function createDefaultCollectionRule(field: CollectionRuleField = "Tag"): CollectionRuleDto {
  const ops = getSupportedOperatorsForField(field);
  return {
    field,
    operator: ops[0] ?? "Equals",
    value: getDefaultValueForField(field),
  };
}

export function isBooleanRuleField(field: CollectionRuleField): boolean {
  return field === "OnSale" || field === "InStock";
}

export function isNumericRuleField(field: CollectionRuleField): boolean {
  return field === "Price" || field === "CompareAtPrice";
}

export function generateCollectionSlugPreview(name: string): string {
  return name
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9\s-]/g, "")
    .replace(/\s+/g, "-")
    .replace(/-+/g, "-")
    .replace(/^-|-$/g, "");
}

export function getCollectionSortOrderKey(sortOrder: CollectionSortOrder): {
  key: string;
  fallback: string;
} {
  switch (sortOrder) {
    case "Featured":
      return { key: "merchelloCollections_sortFeatured", fallback: "Featured (Manual order)" };
    case "BestSelling":
      return { key: "merchelloCollections_sortBestSelling", fallback: "Best selling" };
    case "TitleAsc":
      return { key: "merchelloCollections_sortTitleAsc", fallback: "Title: A–Z" };
    case "TitleDesc":
      return { key: "merchelloCollections_sortTitleDesc", fallback: "Title: Z–A" };
    case "PriceAsc":
      return { key: "merchelloCollections_sortPriceAsc", fallback: "Price: Low to high" };
    case "PriceDesc":
      return { key: "merchelloCollections_sortPriceDesc", fallback: "Price: High to low" };
    case "Newest":
      return { key: "merchelloCollections_sortNewest", fallback: "Newest" };
    case "Oldest":
      return { key: "merchelloCollections_sortOldest", fallback: "Oldest" };
  }
}

export function getRuleFieldKey(field: CollectionRuleField): { key: string; fallback: string } {
  switch (field) {
    case "Price":
      return { key: "merchelloCollections_ruleFieldPrice", fallback: "Price" };
    case "CompareAtPrice":
      return { key: "merchelloCollections_ruleFieldCompareAtPrice", fallback: "Compare-at price" };
    case "OnSale":
      return { key: "merchelloCollections_ruleFieldOnSale", fallback: "On sale" };
    case "InStock":
      return { key: "merchelloCollections_ruleFieldInStock", fallback: "In stock" };
    case "Tag":
      return { key: "merchelloCollections_ruleFieldTag", fallback: "Tag" };
    case "Vendor":
      return { key: "merchelloCollections_ruleFieldVendor", fallback: "Vendor" };
    case "ProductType":
      return { key: "merchelloCollections_ruleFieldProductType", fallback: "Product type" };
    case "Title":
      return { key: "merchelloCollections_ruleFieldTitle", fallback: "Title" };
    case "DateCreated":
      return { key: "merchelloCollections_ruleFieldDateCreated", fallback: "Date created" };
  }
}

export function getRuleOperatorKey(
  field: CollectionRuleField,
  operator: CollectionRuleOperator,
): { key: string; fallback: string } {
  if (field === "DateCreated") {
    switch (operator) {
      case "Equals":
        return { key: "merchelloCollections_ruleOpOnDate", fallback: "is on" };
      case "NotEquals":
        return { key: "merchelloCollections_ruleOpNotOnDate", fallback: "is not on" };
      case "GreaterThan":
        return { key: "merchelloCollections_ruleOpAfterOrWithin", fallback: "is after / within last" };
      case "LessThan":
        return { key: "merchelloCollections_ruleOpBefore", fallback: "is before / older than" };
      default:
        break;
    }
  }

  if (isBooleanRuleField(field)) {
    return operator === "NotEquals"
      ? { key: "merchelloCollections_ruleOpIsNot", fallback: "is not" }
      : { key: "merchelloCollections_ruleOpIs", fallback: "is" };
  }

  switch (operator) {
    case "Equals":
      return { key: "merchelloCollections_ruleOpEquals", fallback: "equals" };
    case "NotEquals":
      return { key: "merchelloCollections_ruleOpNotEquals", fallback: "does not equal" };
    case "GreaterThan":
      return { key: "merchelloCollections_ruleOpGreaterThan", fallback: "is greater than" };
    case "LessThan":
      return { key: "merchelloCollections_ruleOpLessThan", fallback: "is less than" };
    case "Contains":
      return { key: "merchelloCollections_ruleOpContains", fallback: "contains" };
    case "StartsWith":
      return { key: "merchelloCollections_ruleOpStartsWith", fallback: "starts with" };
  }
}
