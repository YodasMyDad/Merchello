using Merchello.Core.Email.Models;

namespace Merchello.Core.Email.Services.Interfaces;

/// <summary>
/// Provides compiled Razor email templates from application parts (including RCL assemblies).
/// </summary>
public interface ICompiledEmailTemplateProvider
{
    /// <summary>
    /// Gets all compiled email templates matching configured template view locations.
    /// </summary>
    IReadOnlyList<CompiledEmailTemplateDescriptor> GetCompiledTemplates();
}
