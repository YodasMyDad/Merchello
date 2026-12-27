using System.Collections;
using System.Reflection;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A store that is created as a copy has every setting of the original, except the ones listed here. A new property fails
/// this test until somebody decides whether a copy has it.
/// </summary>
public class StoreCopyCarriesEverySettingTests
{
    private static readonly string[] RowFields = ["Id", "StoreId", "DateCreated", "DateUpdated", "DateModified"];

    // Given in the form for the new store, or belong to one store, its address or its secrets
    private static readonly string[] OwnStoreFields =
    [
        "Id", "StoreKey", "DisplayName", "StoreName", "IsDefault", "IsActive", "SortOrder", "StoreMode", "StoreCurrencyCode",
        "DefaultShippingCountry", "DefaultWarehouseId", "RestrictCatalogToAssignedProducts", "RestrictWarehousesToAssigned",
        "SetupCompleted", "SetupCompletedUtc", "GettingStartedDismissed", "StoreWebsiteUrl", "Mcp",
        "OrderStatusSigningSecret", "AllowedUserGroupKeys", "DateCreatedUtc", "DateUpdatedUtc", "Domains", "StoreProducts", "StoreWarehouses",
        "IsPersistedInDatabase"
    ];

    private readonly MerchelloStoreFactory _factory = new();

    [Fact]
    public void Store()
    {
        var source = Fill(new MerchelloStore());

        var copy = _factory.CreateStore("copy", "Copy", "EUR", "DE", cloneSource: source);

        copy.Ucp.PublicBaseUrl.ShouldBeNull("It is the address of the other store.");
        copy.AllowedUserGroupKeys.ShouldBeEmpty("A copied store starts open to all Merchello staff until restricted.");
        source.Ucp.PublicBaseUrl = null;
        Differences(source, copy).Except(OwnStoreFields).ShouldBeEmpty();
        copy.Mcp.Enabled.ShouldBeFalse("An administrator turns access for AI assistants on for each store.");
    }

    [Fact]
    public void DocumentTemplate()
    {
        var source = Fill(new DocumentTemplate());
        Differences(source, _factory.CloneDocumentTemplate(source, Guid.NewGuid())).Except(RowFields).ShouldBeEmpty();
    }

    [Fact]
    public void Email()
    {
        var source = Fill(new EmailConfiguration());
        Differences(source, _factory.CloneEmailConfiguration(source, Guid.NewGuid()))
            .Except([.. RowFields, "TotalSent", "TotalFailed", "LastSentUtc"]).ShouldBeEmpty();
    }

    [Fact]
    public void OrderStatusAndReturnReason()
    {
        var status = Fill(new CustomOrderStatus());
        Differences(status, _factory.CloneCustomOrderStatus(status, Guid.NewGuid())).Except(RowFields).ShouldBeEmpty();
        var reason = Fill(new ReturnReason());
        Differences(reason, _factory.CloneReturnReason(reason, Guid.NewGuid())).Except(RowFields).ShouldBeEmpty();
    }

    private static List<string> Differences<T>(T source, T copy) => Settable(typeof(T))
        .Where(p => JsonSerializer.Serialize(p.GetValue(source)) != JsonSerializer.Serialize(p.GetValue(copy)))
        .Select(p => p.Name)
        .ToList();

    /// <summary>Gives every property a value that is not its default, also inside settings objects.</summary>
    private static T Fill<T>(T target) where T : class
    {
        foreach (var property in Settable(target.GetType()))
        {
            if (NewValue(property.PropertyType, property.GetValue(target)) is { } value)
            {
                property.SetValue(target, value);
            }
        }

        return target;
    }

    private static object? NewValue(Type type, object? current)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "changed";
        if (type == typeof(bool)) return current is not true;
        if (type == typeof(Guid)) return Guid.NewGuid();
        if (type == typeof(DateTime)) return new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        if (type == typeof(int)) return (int)(current ?? 0) + 7;
        if (type == typeof(decimal)) return (decimal)(current ?? 0m) + 7m;
        if (type.IsEnum) return Enum.GetValues(type).Cast<object>().Last(v => !v.Equals(current));
        if (type == typeof(List<string>)) return new List<string> { "changed" };
        if (type == typeof(List<Guid>)) return new List<Guid> { Guid.NewGuid() };
        if (type == typeof(List<int>)) return new List<int> { 77 };
        if (type == typeof(Dictionary<string, object>)) return new Dictionary<string, object> { ["changed"] = "yes" };
        if (typeof(IEnumerable).IsAssignableFrom(type)) return null;
        return type.IsClass ? Fill(current ?? Activator.CreateInstance(type)!) : null;
    }

    private static IEnumerable<PropertyInfo> Settable(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetIndexParameters().Length == 0);
}
