using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Extensions;

public static class DocumentTemplateExtensions
{
    /// <summary>
    /// The template for printing or exporting orders when nobody chose one. Each kind of document has its own default,
    /// so a default for orders goes before one for shipments, and that before one for invoices. The list of orders in the
    /// Backoffice (default-order-template.ts) uses the same rule.
    /// </summary>
    public static DocumentTemplate? FindDefaultForOrders(this IEnumerable<DocumentTemplate> templates)
    {
        var enabled = templates.Where(t => t.IsEnabled).ToList();
        return enabled.Where(t => t.IsDefault).OrderBy(t => t.EntityType switch
        {
            DocumentEntityType.Order => 0,
            DocumentEntityType.Shipment => 1,
            _ => 2
        }).FirstOrDefault() ?? enabled.FirstOrDefault();
    }
}
