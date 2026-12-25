namespace Merchello.Core.Returns.Dtos;

public class CancelReturnDto
{
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// The numbers of the unconfirmed refunds of this return. Staff checked the gateway: they were not made.
    /// </summary>
    public List<int>? RefundsNotMade { get; set; }
}
