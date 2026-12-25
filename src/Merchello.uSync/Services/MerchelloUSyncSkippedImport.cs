using Merchello.uSync.Models;

namespace Merchello.uSync.Services;

/// <summary>The explanation of a start-up import that left Merchello's files out, for the log and the health check.</summary>
internal static class MerchelloUSyncSkippedImport
{
    private const string WhatToDo =
        "To import them by hand, use Import in Settings > uSync. To import them at every start, turn on uSync's ImportAtStartup and set " +
        $"{MerchelloUSyncOptions.SectionName}:{nameof(MerchelloUSyncOptions.ImportAtStartup)} to true in appsettings.json. " +
        "The files then overwrite changes that are made in the Backoffice.";

    public static string Explain(MerchelloUSyncStartupImport startupImport) => startupImport == MerchelloUSyncStartupImport.FirstBoot
        ? $"Merchello's uSync files differ from the database. uSync's first boot did not import them, because Merchello is already in use on this site. {WhatToDo}"
        : $"Merchello's uSync files differ from the database. They were not imported at start-up, so the store settings did not change. {WhatToDo}";
}
