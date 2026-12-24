namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The existing product a group of rows belongs to, or why it cannot be told.
/// </summary>
internal sealed record ProductRootMatch(Guid? RootId, ProductImportProblem? Problem = null);
