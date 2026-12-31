namespace Merchello.uSync.Models;

/// <summary>Why uSync imported while the site was starting.</summary>
[Flags]
public enum MerchelloUSyncStartupImport
{
    None = 0,

    /// <summary>uSync's <c>ImportAtStartup</c>: at every start.</summary>
    EveryStart = 1,

    /// <summary>uSync's <c>ImportOnFirstBoot</c>: once per database, at the first start with uSync installed.</summary>
    FirstBoot = 2
}
