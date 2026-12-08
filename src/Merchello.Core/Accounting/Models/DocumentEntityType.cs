namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Entity targeted by a printable or exportable document template.
/// </summary>
public enum DocumentEntityType
{
    Invoice = 0,
    Order = 1,
    Shipment = 2
}
