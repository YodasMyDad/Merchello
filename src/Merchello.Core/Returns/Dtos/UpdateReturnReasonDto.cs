namespace Merchello.Core.Returns.Dtos;

public class UpdateReturnReasonDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool RequiresCustomerComment { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
