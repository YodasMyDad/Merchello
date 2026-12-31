namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// An upload failed at a point where it is certain that no file exists under the final name. Any other exception from
/// <see cref="IFtpClient.UploadFileAsync"/> means that the file may have arrived.
/// </summary>
public sealed class FileNotDeliveredException(Exception innerException)
    : IOException(innerException.Message, innerException);
