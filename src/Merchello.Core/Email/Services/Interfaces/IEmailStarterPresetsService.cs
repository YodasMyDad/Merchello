using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Models;

namespace Merchello.Core.Email.Services.Interfaces;

/// <summary>
/// Provides and idempotently seeds starter email configurations backed by built-in RCL MJML templates.
/// </summary>
public interface IEmailStarterPresetsService
{
    /// <summary>
    /// Gets the list of built-in starter email preset definitions.
    /// </summary>
    IReadOnlyList<EmailStarterPresetDefinition> GetStarterPresets();

    /// <summary>
    /// Idempotently creates missing starter email configurations (skipping any topic that already has a configuration).
    /// </summary>
    Task<CreateStarterEmailsResultDto> CreateStarterConfigurationsAsync(
        bool enableByDefault = false,
        IReadOnlyCollection<string>? topics = null,
        CancellationToken ct = default);
}
