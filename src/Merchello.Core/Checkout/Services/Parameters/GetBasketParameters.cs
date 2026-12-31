namespace Merchello.Core.Checkout.Services.Parameters;

public class GetBasketParameters
{
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Whether what a guest typed in this browser is known to be of <see cref="CustomerId"/>, whatever email address it has.
    /// </summary>
    public bool AreDetailsOfCustomer { get; set; }
}

