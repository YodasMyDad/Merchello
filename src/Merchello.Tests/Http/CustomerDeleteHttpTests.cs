using System.Net;
using System.Net.Http.Json;
using System.Text;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The answer to a customer delete: 204 as before, or 200 with what staff still have to do.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class CustomerDeleteHttpTests(MerchelloHttpFixture site)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_SendsABody_OnlyWhenThereAreWarnings(bool isInWaitingUpload)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var id = Guid.Empty;
        await site.SeedAsync(data => id = data.CreateCustomer(email).Id);
        if (isInWaitingUpload)
        {
            await using var scope = site.Services.CreateAsyncScope();
            using var file = new MemoryStream(Encoding.UTF8.GetBytes($"Email,First Name\n{email},Jo\n"));
            (await scope.ServiceProvider.GetRequiredService<IDataSyncService>().CreateSessionFromUploadAsync(
                new CreateDataSyncUploadSessionParameters { Content = file, FileName = "customers.csv", EntityType = DataSyncEntityType.Customers }))
                .Success.ShouldBeTrue();
        }

        using var client = await site.CreateAdministratorClientAsync();
        using var response = await client.DeleteAsync($"/umbraco/api/v1/customers/{id}");

        if (isInWaitingUpload)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var result = await response.Content.ReadFromJsonAsync<CustomerDeleteResultDto>();
            result!.Warnings.ShouldHaveSingleItem().ShouldContain("was waiting for confirmation and held this customer");
        }
        else
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        using var again = await client.DeleteAsync($"/umbraco/api/v1/customers/{id}");
        again.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
