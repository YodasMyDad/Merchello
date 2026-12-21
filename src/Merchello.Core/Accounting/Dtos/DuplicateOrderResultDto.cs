namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Result DTO returned when duplicating an existing order into a new Draft Order.
/// </summary>
public class DuplicateOrderResultDto
{
    public Guid DraftOrderId { get; set; }
    public string DraftNumber { get; set; } = string.Empty;
    public int LineItemCount { get; set; }
    public List<string> Warnings { get; set; } = [];
}
