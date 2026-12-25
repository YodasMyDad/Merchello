namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The kinds of record that an identifier in a proposal can point at.
/// </summary>
internal enum McpProposalRecordKind
{
    Variant,
    Product,
    Warehouse,
    ShippingOption,
    Market,
    Collection,
    ProductType,
    FilterGroup,
    Filter,
    TaxGroup,
    Supplier,
    CustomerSegment,
    Customer,
    Invoice,
    Order,
    Store,
    MemberGroup,
    Media
}
