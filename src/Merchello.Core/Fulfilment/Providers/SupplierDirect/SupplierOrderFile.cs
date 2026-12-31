using System.Text;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect;

/// <summary>
/// Delivers the file of one order to a supplier's server once. A file that is there already only counts when it is the
/// file of this order: a merchant can choose a name that several orders share, such as one with only the date.
/// </summary>
internal static class SupplierOrderFile
{
    // Two orders with the same name must not look for a free name at the same moment. Between servers only the check
    // before the upload protects, which is why the documentation advises a name with the order number.
    private static readonly SemaphoreSlim[] NameLocks = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    /// <returns>
    /// The path of the delivered file, or null when it is not certain whether an earlier attempt delivered it.
    /// </returns>
    /// <exception cref="FileNotDeliveredException">It is certain that this attempt delivered nothing.</exception>
    public static async Task<string?> DeliverAsync(
        IFtpClient client,
        string server,
        string folder,
        string fileName,
        FulfilmentOrderRequest request,
        byte[] content,
        CancellationToken ct)
    {
        var path = folder + fileName;
        var ownPath = folder + AddOrderId(fileName, request.OrderId);
        var nameLock = NameLocks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(server + path) % NameLocks.Length];
        try
        {
            await nameLock.WaitAsync(ct);
        }
        catch (OperationCanceledException ex)
        {
            throw new FileNotDeliveredException(ex);
        }

        try
        {
            // The second round is for a name that somebody else took in between.
            for (var round = 0; round < 3; round++)
            {
                var (target, isReplacement, isDelivered) =
                    await FindTargetAsync(client, path, ownPath, request, content, ct);
                if (target == null || isDelivered)
                {
                    return target;
                }

                if (await client.UploadFileAsync(target, content, isReplacement, ct))
                {
                    return target;
                }
            }
        }
        finally
        {
            nameLock.Release();
        }

        throw new FileNotDeliveredException(new IOException($"Failed to upload supplier order file to {path}."));
    }

    private static async Task<(string? Path, bool IsReplacement, bool IsDelivered)> FindTargetAsync(
        IFtpClient client,
        string path,
        string ownPath,
        FulfilmentOrderRequest request,
        byte[] content,
        CancellationToken ct)
    {
        RemoteFileState state, ownState;
        var wasInterrupted = false;
        try
        {
            state = await client.CompareFileAsync(path, content, ct);
            ownState = path == ownPath || state == RemoteFileState.Missing && !request.MayHaveArrivedBefore
                ? state
                : await client.CompareFileAsync(ownPath, content, ct);
            if (request.MayHaveArrivedBefore)
            {
                // The temporary file of an earlier attempt is only still there when that attempt was not finished.
                wasInterrupted = await client.FileExistsAsync(RemoteFileUpload.GetTemporaryPath(path, content), ct) ||
                                 await client.FileExistsAsync(RemoteFileUpload.GetTemporaryPath(ownPath, content), ct);
            }
        }
        catch (Exception ex) when (ex is not FileNotDeliveredException)
        {
            throw new FileNotDeliveredException(ex);
        }

        if (ownState == RemoteFileState.Same)
        {
            return (ownPath, false, true);
        }

        // Under a shared name, the same contents can belong to another order unless they name this one.
        if (state == RemoteFileState.Same && (path == ownPath || NamesOrder(Encoding.UTF8.GetString(content), request)))
        {
            return (path, false, true);
        }

        var isOwnLeftover = state == RemoteFileState.Partial && (path == ownPath || NamesOrder(path, request));
        if (request.MayHaveArrivedBefore &&
            !wasInterrupted &&
            !isOwnLeftover &&
            ownState != RemoteFileState.Partial)
        {
            // The supplier may have taken the file away, or it held an earlier version of this order.
            return (null, false, false);
        }

        // Only a file that is certainly of this order is replaced. Any other one belongs to somebody else.
        return state == RemoteFileState.Missing || isOwnLeftover
            ? (path, isOwnLeftover, false)
            : (ownPath, ownState != RemoteFileState.Missing, false);
    }

    private static bool NamesOrder(string text, FulfilmentOrderRequest request)
    {
        var fileSafeNumber = CsvSanitizer.SanitizeFileName(request.OrderNumber);
        return (!string.IsNullOrWhiteSpace(request.OrderNumber) && text.Contains(request.OrderNumber, StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(fileSafeNumber) && text.Contains(fileSafeNumber, StringComparison.OrdinalIgnoreCase)) ||
               text.Contains(request.OrderId.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
               text.Contains(request.OrderId.ToString("D"), StringComparison.OrdinalIgnoreCase);
    }

    private static string AddOrderId(string fileName, Guid orderId)
    {
        var id = orderId.ToString("N");
        return fileName.Replace("-", string.Empty).Contains(id, StringComparison.OrdinalIgnoreCase)
            ? fileName
            : $"{Path.GetFileNameWithoutExtension(fileName)}-{id}{Path.GetExtension(fileName)}";
    }
}
