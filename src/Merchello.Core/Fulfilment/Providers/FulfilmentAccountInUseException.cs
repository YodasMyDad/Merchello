namespace Merchello.Core.Fulfilment.Providers;

/// <summary>
/// A store's fulfilment provider cannot move to another 3PL account while open orders are held by the current one. They
/// could no longer be cancelled or tracked. The message is meant for backoffice staff.
/// </summary>
public sealed class FulfilmentAccountInUseException : InvalidOperationException
{
    public FulfilmentAccountInUseException()
        : base(
            "This store still has open orders at its current fulfilment account. " +
            "Ship, complete or cancel them before you change the account or remove the override. " +
            "If new orders keep coming in, switch the provider off in this store first. " +
            "While it is off, new orders are not sent and Merchello gets no status updates from it. " +
            "Afterwards, put orders that were paid in the meantime on hold and release them to send them.")
    {
    }

    internal FulfilmentAccountInUseException(bool isGlobalAccount)
        : base(isGlobalAccount
            ? "There are still open orders at this fulfilment account. " +
              "Ship, complete or cancel them, in every store that uses the global settings, before you change the account or delete the provider. " +
              "If new orders keep coming in, switch the provider off first. " +
              "While it is off, new orders are not sent and Merchello gets no status updates from it. " +
              "Afterwards, put orders that were paid in the meantime on hold and release them to send them."
            : new FulfilmentAccountInUseException().Message)
    {
    }

    /// <param name="deletedOrders">Orders that staff can no longer open, because their invoice was deleted.</param>
    internal FulfilmentAccountInUseException(IReadOnlyCollection<string> deletedOrders)
        : base(
            "The current fulfilment account still holds a parcel for orders whose invoice was deleted: " +
            $"{string.Join(", ", deletedOrders)}. Cancel or finish them in the fulfilment provider's own system. " +
            "Merchello sees that at the next status update, if the provider is switched on in this store. " +
            "Then change the account or remove the override.")
    {
    }

    private FulfilmentAccountInUseException(string message)
        : base(message)
    {
    }

    /// <param name="users">The names of the warehouses and suppliers whose orders this provider sends.</param>
    internal static FulfilmentAccountInUseException ForWarehousesAndSuppliers(string providerName, IReadOnlyCollection<string> users) =>
        new($"{providerName} still sends the orders of: {string.Join(", ", users)}. " +
            "Choose another fulfilment provider there, or none, before you remove it from this store.");
}
