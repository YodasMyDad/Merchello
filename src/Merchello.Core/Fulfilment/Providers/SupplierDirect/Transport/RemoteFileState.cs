namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// What is at a path on the supplier's server, compared with the file that should be there.
/// </summary>
public enum RemoteFileState
{
    /// <summary>There is no file.</summary>
    Missing = 0,

    /// <summary>The file has exactly the expected contents.</summary>
    Same,

    /// <summary>The file holds only the first part of the expected contents, or nothing: an upload that was cut off.</summary>
    Partial,

    /// <summary>The file has other contents.</summary>
    Different,

    /// <summary>There is a file, but its contents cannot be read.</summary>
    Unknown
}
