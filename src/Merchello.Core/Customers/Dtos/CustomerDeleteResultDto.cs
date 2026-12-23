namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// The answer to a customer delete that worked but left something for staff to do.
/// </summary>
public class CustomerDeleteResultDto
{
    public List<string> Warnings { get; set; } = [];
}
