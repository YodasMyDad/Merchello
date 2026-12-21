namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Summary of how many variants of a product root have a given filter assigned.
/// </summary>
public class ProductRootFilterAssignmentDto
{
    public Guid FilterId { get; set; }

    public int AssignedVariantCount { get; set; }
}
