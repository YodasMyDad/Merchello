using System.Reflection;
using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.Authorization;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Orders;
using Merchello.Controllers;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Regression guards ensuring Merchello's Umbraco Automate triggers and actions never fall back
/// to raw GUID/alias text inputs, never emit duplicate blank dropdown rows, and stay 100% synced
/// with registered Backoffice propertyEditorUi manifests.
/// </summary>
public class MerchelloAutomateSettingsUxAuditTests
{
    private static readonly string[] PickerRequiredPropertySuffixes =
    [
        "Id",
        "MemberKey",
        "ProviderAlias",
        "ProviderKey",
        "CurrencyCode",
        "CustomStatusAlias",
        "CustomStatusAliasOrId",
        "DateFromUtc",
        "DateToUtc",
        "StartDateUtc",
        "EndDateUtc",
        "RequiredTag",
    ];

    private static readonly HashSet<string> PickerRequiredExactNames = new(StringComparer.Ordinal)
    {
        "Tag",
        "ActionKey",
    };

    [Fact]
    public void AllTriggerAndActionSettings_DeclareFieldMetadata_AndUseNativePickersForEntitiesProvidersAndDates()
    {
        var assembly = typeof(OrderCreatedTrigger).Assembly;

        var discoveredFromGenericBases = assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsClass &&
                        (typeof(ITrigger).IsAssignableFrom(t) || typeof(IAction).IsAssignableFrom(t)))
            .SelectMany(t =>
            {
                var found = new List<Type>();
                for (var cur = t.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    if (cur.IsGenericType)
                    {
                        foreach (var arg in cur.GetGenericArguments())
                        {
                            if (arg.Assembly == assembly && !arg.IsAbstract && arg.IsClass &&
                                arg.Name.EndsWith("Settings", StringComparison.Ordinal))
                            {
                                found.Add(arg);
                            }
                        }
                    }
                }

                return found;
            });

        var discoveredBySuffix = assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsClass &&
                        (t.Name.EndsWith("TriggerSettings", StringComparison.Ordinal) ||
                         t.Name.EndsWith("ActionSettings", StringComparison.Ordinal)));

        var settingsTypes = discoveredFromGenericBases
            .Concat(discoveredBySuffix)
            .Distinct()
            .OrderBy(t => t.FullName)
            .ToList();

        settingsTypes.Count.ShouldBeGreaterThanOrEqualTo(60);

        var violations = new List<string>();
        var auditedInheritedStoreIdCount = 0;

        foreach (var settingsType in settingsTypes)
        {
            // Audit both declared and inherited Merchello.Automate properties (including MerchelloTriggerSettingsBase.StoreId)
            var props = settingsType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.DeclaringType?.Assembly == assembly);
            foreach (var prop in props)
            {
                if (prop.Name == "StoreId" && prop.DeclaringType != settingsType)
                {
                    auditedInheritedStoreIdCount++;
                }
                var fieldAttr = prop.GetCustomAttribute<FieldAttribute>();
                if (fieldAttr is null)
                {
                    violations.Add($"{settingsType.Name}.{prop.Name}: missing [Field] attribute.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(fieldAttr.Label))
                {
                    violations.Add($"{settingsType.Name}.{prop.Name}: [Field] Label is empty.");
                }

                if (string.IsNullOrWhiteSpace(fieldAttr.Description))
                {
                    violations.Add($"{settingsType.Name}.{prop.Name}: [Field] Description is empty.");
                }

                // Umbraco Automate resolves ${...} only in text and text lists. On any other type it would offer nothing.
                if (fieldAttr.SupportsBindings &&
                    prop.PropertyType != typeof(string) &&
                    !typeof(IList<string>).IsAssignableFrom(prop.PropertyType))
                {
                    violations.Add($"{settingsType.Name}.{prop.Name}: SupportsBindings has no effect on {prop.PropertyType.Name}.");
                }

                var requiresPicker =
                    PickerRequiredExactNames.Contains(prop.Name) ||
                    PickerRequiredPropertySuffixes.Any(s => prop.Name.EndsWith(s, StringComparison.Ordinal));

                if (requiresPicker && string.IsNullOrWhiteSpace(fieldAttr.EditorUiAlias))
                {
                    violations.Add($"{settingsType.Name}.{prop.Name}: requires an explicit EditorUiAlias picker instead of a raw text box.");
                }

                // Check Dropdown configs for duplicate empty "" items (Umbraco CMS automatically unshifts an empty row for optional dropdowns)
                if (string.Equals(fieldAttr.EditorUiAlias, MerchelloAutomateConstants.EditorUiAliases.Dropdown, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(fieldAttr.EditorConfig))
                {
                    using var doc = JsonDocument.Parse(fieldAttr.EditorConfig);
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        if (entry.TryGetProperty("alias", out var aliasProp) &&
                            aliasProp.GetString() == "items" &&
                            entry.TryGetProperty("value", out var valueProp) &&
                            valueProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in valueProp.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.Object &&
                                    item.TryGetProperty("value", out var itemVal) &&
                                    itemVal.ValueKind == JsonValueKind.String &&
                                    string.IsNullOrEmpty(itemVal.GetString()))
                                {
                                    violations.Add($"{settingsType.Name}.{prop.Name}: Dropdown EditorConfig contains empty \"\" item; use placeholder config instead.");
                                }
                            }
                        }
                    }
                }
            }
        }

        auditedInheritedStoreIdCount.ShouldBeGreaterThan(20, "Inherited MerchelloTriggerSettingsBase.StoreId must be audited across trigger settings.");
        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void AllMerchelloPropertyEditorAliases_InAutomateAndAI_AreRegisteredInClientManifests()
    {
        var repoRoot = FindRepoRoot();
        var clientSrcDir = Path.Combine(repoRoot, "src", "Merchello", "Client", "src");
        Directory.Exists(clientSrcDir).ShouldBeTrue($"Expected client source directory at {clientSrcDir}");

        var manifestContents = Directory.GetFiles(clientSrcDir, "manifest*.ts", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .ToList();

        var automateAliases = typeof(MerchelloAutomateConstants.EditorUiAliases)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(v => v.StartsWith("Merchello.PropertyEditorUi.", StringComparison.Ordinal));

        var aiAliases = typeof(MerchelloAIConstants.EditorUiAliases)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(v => v.StartsWith("Merchello.PropertyEditorUi.", StringComparison.Ordinal));

        var allAliases = automateAliases.Concat(aiAliases).Distinct(StringComparer.Ordinal).OrderBy(x => x).ToList();
        allAliases.Count.ShouldBeGreaterThanOrEqualTo(22);

        var missing = allAliases
            .Where(alias => !manifestContents.Any(content => content.Contains($"\"{alias}\"", StringComparison.Ordinal)))
            .ToList();

        missing.ShouldBeEmpty($"Unregistered Merchello PropertyEditorUi aliases: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task OrdersApiController_FulfillmentOrderAndShipmentLookups_EnforceOrdersReadAndStoreScope()
    {
        // Verify RBAC attributes statically
        var getFulfillmentOrderMethod = typeof(OrdersApiController).GetMethod(nameof(OrdersApiController.GetFulfillmentOrder))!;
        getFulfillmentOrderMethod.GetCustomAttribute<AuthorizeAttribute>()!.Policy
            .ShouldBe(MerchelloAuthorizationPolicies.OrdersRead);

        var getShipmentMethod = typeof(OrdersApiController).GetMethod(nameof(OrdersApiController.GetShipment))!;
        getShipmentMethod.GetCustomAttribute<AuthorizeAttribute>()!.Policy
            .ShouldBe(MerchelloAuthorizationPolicies.OrdersRead);

        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();

        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-42",
            StoreId = storeA,
            CurrencyCode = "GBP"
        };
        var order = new Order
        {
            Id = orderId,
            InvoiceId = invoiceId,
            Invoice = invoice,
            StoreId = storeA,
            Status = OrderStatus.ReadyToFulfill
        };
        var shipment = new Shipment
        {
            Id = shipmentId,
            OrderId = orderId,
            Order = order,
            Carrier = "FedEx",
            TrackingNumber = "FX-123"
        };

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetOrderWithDetailsAsync(orderId, It.IsAny<CancellationToken>())).ReturnsAsync(order);
        invoiceService.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>())).ReturnsAsync(invoice);
        invoiceService.Setup(s => s.GetInvoiceIdForShipmentAsync(shipmentId, It.IsAny<CancellationToken>())).ReturnsAsync(invoiceId);

        var shipmentService = new Mock<IShipmentService>();
        shipmentService.Setup(s => s.GetShipmentByIdAsync(shipmentId, It.IsAny<CancellationToken>())).ReturnsAsync(shipment);

        var mapper = new Mock<IOrdersDtoMapper>();
        mapper.Setup(m => m.MapToFulfillmentOrderLookupAsync(order, invoice, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FulfillmentOrderLookupDto { Id = orderId, InvoiceId = invoiceId, InvoiceNumber = "INV-42" });
        mapper.Setup(m => m.MapToShipmentDetail(shipment, It.IsAny<Dictionary<Guid, string?>>()))
            .Returns(new ShipmentDetailDto { Id = shipmentId, OrderId = orderId, InvoiceNumber = "INV-42", TrackingNumber = "FX-123" });

        // Store B context must receive 404 (not leak Store A's order or shipment)
        var storeContextB = new Mock<IStoreContext>();
        storeContextB.Setup(c => c.GetScopeFilter())
            .Returns(new StoreScopeFilter(IsAllStores: false, IsDefaultStore: false, StoreId: storeB));

        var controllerB = BuildController(invoiceService.Object, shipmentService.Object, mapper.Object, storeContextB.Object);
        (await controllerB.GetFulfillmentOrder(orderId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controllerB.GetShipment(shipmentId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();

        // Store A context receives 200 OK with expected DTOs
        var storeContextA = new Mock<IStoreContext>();
        storeContextA.Setup(c => c.GetScopeFilter())
            .Returns(new StoreScopeFilter(IsAllStores: false, IsDefaultStore: false, StoreId: storeA));

        var controllerA = BuildController(invoiceService.Object, shipmentService.Object, mapper.Object, storeContextA.Object);
        var orderResult = (await controllerA.GetFulfillmentOrder(orderId, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        orderResult.Value.ShouldBeOfType<FulfillmentOrderLookupDto>().InvoiceNumber.ShouldBe("INV-42");

        var shipmentResult = (await controllerA.GetShipment(shipmentId, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        shipmentResult.Value.ShouldBeOfType<ShipmentDetailDto>().TrackingNumber.ShouldBe("FX-123");
    }

    private static OrdersApiController BuildController(
        IInvoiceService invoiceService,
        IShipmentService shipmentService,
        IOrdersDtoMapper ordersDtoMapper,
        IStoreContext storeContext) =>
        new(
            new Mock<IPaymentService>().Object,
            invoiceService,
            new Mock<IInvoiceEditService>().Object,
            new Mock<ICustomerService>().Object,
            new Mock<IFulfilmentSubmissionService>().Object,
            shipmentService,
            new Mock<IReportingService>().Object,
            new Mock<IStatementService>().Object,
            new Mock<IProductService>().Object,
            new Mock<IAddressLookupService>().Object,
            ordersDtoMapper,
            new Mock<IOrdersRequestMapper>().Object,
            new Mock<IBackOfficeSecurityAccessor>().Object,
            storeContext: storeContext);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing AGENTS.md.");
    }
}
