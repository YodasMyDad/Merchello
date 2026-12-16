namespace Merchello.Core.Returns.Dtos;

public class ReturnReasonDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool RequiresCustomerComment { get; set; }
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    public DateTime DateCreated { get; set; }
}
