using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Tests that send HTTP requests to one shared, in-process Merchello site (<see cref="MerchelloHttpFixture"/>).
/// The site and its database are shared, so a test creates the rows it needs and never assumes an empty database.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class HttpTestCollection : ICollectionFixture<MerchelloHttpFixture>
{
    public const string Name = "HTTP Tests";
}
