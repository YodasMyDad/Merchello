namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What the tracking cells of an order said.
/// </summary>
/// <param name="IsEdited">True when a tracking column and the JSON column are different.</param>
/// <param name="Problem">Set when nothing tells which of the two counts, so that the order must not change.</param>
/// <param name="Note">Something the person who imports has to know.</param>
internal sealed record OrderTrackingResult(bool IsEdited = false, OrderRowProblem? Problem = null, OrderRowProblem? Note = null);
