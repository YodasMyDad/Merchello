namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// <see cref="ServiceTestFixture"/> of a site with its own notification handlers, which a test sets in
/// <see cref="Handlers"/>. A payment then runs in two transactions, with the handlers in between.
/// </summary>
public sealed class SiteHandlersFixture() : ServiceTestFixture(CreateDefaultDatabase(), hasSiteHandlers: true)
{
    public SiteHandlers Handlers => SiteHandlers;
}
