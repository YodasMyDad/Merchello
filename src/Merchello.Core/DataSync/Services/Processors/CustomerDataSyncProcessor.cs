using System.Runtime.CompilerServices;
using System.Text.Json;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class CustomerDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomerFactory customerFactory,
    CustomerAddressFactory customerAddressFactory,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<CustomerDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor, IDataSyncImportPlanner
{
    private const int BatchSize = 100;
    private const string ShopifyCustomerIdKey = "Shopify:CustomerId";
    private const string AcceptsSmsKey = "Shopify:AcceptsSmsMarketing";
    private const string AcceptsWhatsAppKey = "Shopify:AcceptsWhatsAppMarketing";
    private const string SynthesizedEmailKey = "DataSync:SynthesizedEmail";
    private const string UnclearCustomer =
        "the row has no customer ID and no email address, and it can be a customer that exists already, so it was skipped. Fill in the ID or the email address from the export.";

    public DataSyncEntityType EntityType => DataSyncEntityType.Customers;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;
        var enabledFixes = new HashSet<string>(opts.EnabledAutoFixes ?? [], StringComparer.OrdinalIgnoreCase);
        var truncateEnabled = enabledFixes.Contains(DataSyncAutoFixCodes.TruncateMaxLength);

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .ToList();

        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, ct);

        var lookups = await LoadLookupsAsync(isRestrictedStoreScope, ct);
        FindSharedIds(mappedRows, lookups, truncateEnabled);
        var rowsByCustomer = GroupByCustomer(mappedRows, lookups, opts, truncateEnabled);
        var createdIds = new HashSet<Guid>();
        // Another row of the file may belong to a customer that this import just created, who has nothing to lose
        var planForCreated = new DataSyncImportPlan { UpdateMode = DataSyncUpdateMode.PatchNonEmpty };
        var addressesCreated = 0;

        for (var batchStart = 0; batchStart < mappedRows.Count; batchStart += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = mappedRows.Skip(batchStart).Take(BatchSize).ToList();

            var batchExistingIds = new HashSet<Guid>();
            if (opts.UpdateMode != DataSyncUpdateMode.CreateOnly)
            {
                foreach (var row in batch)
                {
                    if (FindExisting(row, lookups, opts, truncateEnabled).CustomerId is { } existing)
                    {
                        batchExistingIds.Add(existing);
                    }
                }
            }

            int batchAddresses;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batchAddresses = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var localAddressesCreated = 0;
                    // Track entities created/loaded within this scope so duplicate rows in the same batch update cleanly
                    var scopeCustomersById = new Dictionary<Guid, Customer>();
                    var scopeAddresses = new Dictionary<Guid, List<CustomerAddress>>();

                    if (batchExistingIds.Count > 0)
                    {
                        var existingIdList = batchExistingIds.ToList();
                        // A customer can be erased after the file was matched. Their row is skipped then. The update
                        // changes nothing, but makes an erasure wait for this batch.
                        var batchCustomers = db.Customers.Where(c => existingIdList.Contains(c.Id) && !c.IsAnonymized);
                        await batchCustomers.ExecuteUpdateAsync(s => s.SetProperty(c => c.IsAnonymized, c => c.IsAnonymized), ct);
                        var preloadedCustomers = await batchCustomers
                            .ToListAsync(ct);
                        foreach (var c in preloadedCustomers)
                        {
                            scopeCustomersById[c.Id] = c;
                        }

                        scopeAddresses = await LoadAddressesAsync(db.CustomerAddresses, existingIdList, ct);
                    }

                    foreach (var row in batch)
                    {
                        var firstName = DataSyncHelpers.Truncate(row.Get("FirstName"), 200);
                        var lastName = DataSyncHelpers.Truncate(row.Get("LastName"), 200);
                        var rawEmail = row.Get("Email");
                        var phone = DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get("Phone")), 50);
                        var match = FindExisting(row, lookups, opts, truncateEnabled);
                        var (existingId, externalId, isErased) = match;
                        if (match.IsUnclear)
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Validation,
                                "customer_not_identified", $"Row {row.RowNumber}: {UnclearCustomer}", row.RowNumber, $"Row {row.RowNumber}", field: "Email"));
                            continue;
                        }

                        if (isErased)
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Validation,
                                "erased_customer_skipped",
                                $"Row {row.RowNumber} skipped: this customer was erased after the file was exported and is not created again.",
                                row.RowNumber, $"Row {row.RowNumber}"));
                            continue;
                        }

                        var synthesizedEmail = false;
                        if (string.IsNullOrWhiteSpace(rawEmail) && !existingId.HasValue)
                        {
                            if (opts.MissingEmailPolicy == DataSyncMissingEmailPolicy.SynthesizePlaceholder)
                            {
                                rawEmail = DataSyncHelpers.SynthesizeMissingEmail(externalId, phone, firstName, lastName, row.RowNumber);
                                synthesizedEmail = true;
                            }
                            else
                            {
                                result.ItemsSkipped++;
                                var severity = opts.MissingEmailPolicy == DataSyncMissingEmailPolicy.FlagForReview
                                    ? DataSyncIssueSeverity.Error
                                    : DataSyncIssueSeverity.Warning;
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    severity,
                                    DataSyncStage.Validation,
                                    "missing_customer_email_skipped",
                                    $"Row {row.RowNumber} skipped because customer email is blank.",
                                    row.RowNumber,
                                    externalId ?? $"Row {row.RowNumber}",
                                    field: "Email"));
                                continue;
                            }
                        }

                        var normalizedEmail = NormalizeEmail(rawEmail, truncateEnabled) ?? string.Empty;
                        if (normalizedEmail.Length > 0 && !synthesizedEmail && !DataSyncHelpers.IsValidEmail(normalizedEmail))
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Validation,
                                "invalid_customer_email",
                                $"Row {row.RowNumber} skipped: invalid customer email address.",
                                row.RowNumber,
                                externalId ?? normalizedEmail,
                                field: "Email",
                                rawValue: normalizedEmail));
                            continue;
                        }

                        var tags = ParseTags(row.Get("Tags"));
                        var notes = truncateEnabled ? DataSyncHelpers.Truncate(row.Get("Notes"), 2000) : row.Get("Notes");
                        var acceptsEmailRaw = row.GetBool("AcceptsEmailMarketing");
                        var acceptsEmail = acceptsEmailRaw ?? false;
                        var acceptsSms = row.GetBool("AcceptsSmsMarketing");
                        var acceptsWhatsApp = row.GetBool("AcceptsWhatsAppMarketing");
                        var taxExemptRaw = row.GetBool("TaxExempt");
                        var taxExempt = taxExemptRaw ?? false;
                        var taxExemptionNumber = truncateEnabled
                            ? DataSyncHelpers.Truncate(row.Get("TaxExemptionNumber"), 100)
                            : row.Get("TaxExemptionNumber");

                        Customer targetCustomer;
                        if (existingId.HasValue)
                        {
                            if (opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
                            {
                                result.ItemsSkipped++;
                                continue;
                            }

                            if (isRestrictedStoreScope &&
                                !lookups.CurrentStoreCustomerIds.Contains(existingId.Value) &&
                                lookups.OtherStoreCustomerIds.Contains(existingId.Value))
                            {
                                result.ItemsSkipped++;
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    DataSyncIssueSeverity.Error,
                                    DataSyncStage.Validation,
                                    "cross_store_customer_denied",
                                    $"Row {row.RowNumber} skipped: customer belongs to another store and cannot be modified from this store scope.",
                                    row.RowNumber,
                                    externalId ?? $"Row {row.RowNumber}",
                                    field: "Email"));
                                continue;
                            }

                            if (!scopeCustomersById.TryGetValue(existingId.Value, out var existingCustomer))
                            {
                                existingCustomer = await db.Customers.FirstOrDefaultAsync(c => c.Id == existingId.Value && !c.IsAnonymized, ct);
                                if (existingCustomer == null)
                                {
                                    result.ItemsSkipped++;
                                    continue;
                                }

                                scopeCustomersById[existingCustomer.Id] = existingCustomer;
                            }

                            targetCustomer = existingCustomer;
                            var addresses = scopeAddresses.GetValueOrDefault(targetCustomer.Id) ?? [];
                            scopeAddresses[targetCustomer.Id] = addresses;
                            var update = ReadUpdate(row, rowsByCustomer.GetValueOrDefault(targetCustomer.Id), targetCustomer, addresses, externalId,
                                createdIds.Contains(targetCustomer.Id) ? planForCreated : context.Plan);
                            if (update.TaxExempt == true && IsTaxExemptBlocked(targetCustomer, lookups, isRestrictedStoreScope))
                            {
                                update = update with { TaxExempt = null };
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    DataSyncIssueSeverity.Warning,
                                    DataSyncStage.Validation,
                                    "tax_exempt_escalation_blocked",
                                    $"Row {row.RowNumber}: TaxExempt elevation ignored in restricted store scope for a shared or member-linked customer.",
                                    row.RowNumber,
                                    externalId ?? $"Row {row.RowNumber}",
                                    field: "TaxExempt"));
                            }

                            if (update.IgnoresEmail)
                            {
                                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Validation,
                                    "customer_email_not_changed",
                                    $"Row {row.RowNumber}: the customer was found by ID, but has another email address. An import does not change the email address of an existing customer.",
                                    row.RowNumber, externalId ?? $"Row {row.RowNumber}", field: "Email"));
                            }

                            result.ItemsUpdated++;
                            update.ApplyTo(targetCustomer);
                            var (addedAddresses, incompleteAddresses) = AddCustomerAddresses(
                                db, targetCustomer, row, targetCustomer.FirstName, targetCustomer.LastName, addresses, isNewCustomer: false);
                            localAddressesCreated += addedAddresses;
                            if (incompleteAddresses > 0)
                            {
                                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                                    "customer_address_incomplete",
                                    $"Row {row.RowNumber}: the row has an address that this customer does not have, but its street, city, postcode or country is blank, so it was not added.",
                                    row.RowNumber, externalId ?? $"Row {row.RowNumber}", field: "AddressOne"));
                            }

                            if (!update.HasChanges && addedAddresses == 0)
                            {
                                continue;
                            }

                            targetCustomer.DateUpdated = DateTime.UtcNow;
                            if (update.ExtendedData.Count > 0)
                            {
                                db.Entry(targetCustomer).Property(c => c.ExtendedData).IsModified = true;
                            }

                            var updatedRecord = recordFactory.Create(context.Run.Id, "Customer", targetCustomer.Id, DataSyncRecordAction.Updated, targetCustomer.Email);
                            result.Records.Add(updatedRecord);
                            context.SharedRecords.Add(updatedRecord);
                        }
                        else
                        {
                            var extended = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                            ApplyCustomerExtendedData(extended, externalId, acceptsSms, acceptsWhatsApp, synthesizedEmail);

                            targetCustomer = customerFactory.CreateForImport(new ImportCustomerCreationParameters
                            {
                                Email = normalizedEmail,
                                FirstName = firstName,
                                LastName = lastName,
                                Phone = DataSyncHelpers.Truncate(phone, 50),
                                Notes = DataSyncHelpers.Truncate(notes, 2000),
                                TaxExempt = taxExempt,
                                TaxExemptionNumber = taxExemptionNumber,
                                AcceptsMarketing = acceptsEmail,
                                Tags = tags,
                                ExtendedData = extended
                            });

                            db.Customers.Add(targetCustomer);
                            scopeCustomersById[targetCustomer.Id] = targetCustomer;
                            lookups.EmailToCustomerId[normalizedEmail] = targetCustomer.Id;
                            lookups.CustomerIds.Add(targetCustomer.Id);
                            lookups.CurrentStoreCustomerIds.Add(targetCustomer.Id);
                            if (!string.IsNullOrWhiteSpace(externalId))
                            {
                                lookups.ExternalIdToCustomerId[externalId] = targetCustomer.Id;
                            }

                            result.ItemsCreated++;
                            var createdRecord = recordFactory.Create(context.Run.Id, "Customer", targetCustomer.Id, DataSyncRecordAction.Created, normalizedEmail);
                            result.Records.Add(createdRecord);
                            context.SharedRecords.Add(createdRecord);

                            // Persist default address + any API additional addresses cleanly with deduplication
                            createdIds.Add(targetCustomer.Id);
                            var newAddresses = scopeAddresses[targetCustomer.Id] = [];
                            localAddressesCreated += AddCustomerAddresses(db, targetCustomer, row, firstName, lastName, newAddresses, isNewCustomer: true).Created;
                        }
                    }

                    await db.SaveChangesAsync(ct);
                    return localAddressesCreated;
                });
                scope.Complete();
            }

            addressesCreated += batchAddresses;
            result.ItemsProcessed = Math.Min(batchStart + batch.Count, mappedRows.Count);

            if (context.ReportProgressAsync != null)
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = context.Run.Id,
                    EntityType = DataSyncEntityType.Customers,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Importing customers {result.ItemsProcessed}/{mappedRows.Count}",
                    ProcessedItems = result.ItemsProcessed,
                    TotalItems = mappedRows.Count,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.WarningCount,
                    ErrorCount = result.ErrorCount
                }, ct);
            }
        }

        result.SummaryMetrics["AddressesCreated"] = addressesCreated;
        logger.LogInformation("Customer import run {RunId}: created {Created}, updated {Updated}, skipped {Skipped}, addresses {Addresses}",
            context.Run.Id, result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped, addressesCreated);

        return result;
    }

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var rows = new List<Dictionary<string, string?>>();
        var itemCounter = new int[1];

        await foreach (var row in StreamExportRowsAsync(itemCounter, cancellationToken))
        {
            rows.Add((Dictionary<string, string?>)row);
        }

        return (itemCounter[0], headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var itemCounter = new int[1];

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            StreamExportRowsAsync(itemCounter, cancellationToken),
            sanitizeFormulas: true,
            cancellationToken);

        return (itemCounter[0], rowCount);
    }

    private static string[] BuildExportHeaders() =>
    [
        "Customer ID", "First Name", "Last Name", "Email", "Phone",
        "Accepts Email Marketing", "Tax Exempt", "Tags", "Note",
        "Default Address Company", "Default Address Address1", "Default Address Address2",
        "Default Address City", "Default Address Province Code", "Default Address Country Code",
        "Default Address Zip", "Default Address Phone"
    ];

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, ExportBatchSize);
        Guid? lastId = null;
        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, cancellationToken);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<Customer> customers;
            Dictionary<Guid, CustomerAddress> defaultAddresses;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (customers, defaultAddresses) = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.Customers.AsNoTracking().Where(c => !c.IsAnonymized);
                    if (isRestrictedStoreScope && storeContext != null)
                    {
                        var storeInvoiceCustomerIds = db.Invoices
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .Select(i => i.CustomerId);
                        var storeRunIds = db.DataSyncRuns
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, r => r.StoreId)
                            .Select(r => r.Id);
                        var storeImportedCustomerIds = db.DataSyncRunRecords
                            .AsNoTracking()
                            .Where(r => r.EntityKind == "Customer" &&
                                        r.Action == DataSyncRecordAction.Created &&
                                        storeRunIds.Contains(r.RunId))
                            .Select(r => r.EntityId);
                        query = query.Where(c =>
                            storeInvoiceCustomerIds.Contains(c.Id) ||
                            storeImportedCustomerIds.Contains(c.Id));
                    }

                    if (lastId.HasValue)
                    {
                        var cursor = lastId.Value;
                        query = query.Where(c => c.Id.CompareTo(cursor) > 0);
                    }

                    var batch = await query
                        .OrderBy(c => c.Id)
                        .Take(batchSize)
                        .ToListAsync(cancellationToken);

                    if (batch.Count == 0)
                    {
                        return (batch, new Dictionary<Guid, CustomerAddress>());
                    }

                    var customerIds = batch.Select(c => c.Id).ToList();
                    var addrs = await db.CustomerAddresses.AsNoTracking()
                        .Where(a => customerIds.Contains(a.CustomerId))
                        .OrderByDescending(a => a.IsDefault)
                        .ThenByDescending(a => a.DateUpdated)
                        .ThenBy(a => a.Id)
                        .ToListAsync(cancellationToken);

                    var addrMap = new Dictionary<Guid, CustomerAddress>();
                    foreach (var a in addrs)
                    {
                        addrMap.TryAdd(a.CustomerId, a);
                    }

                    return (batch, addrMap);
                });
                scope.Complete();
            }

            if (customers.Count == 0)
            {
                yield break;
            }

            foreach (var c in customers)
            {
                itemCounter[0]++;
                defaultAddresses.TryGetValue(c.Id, out var addr);
                var externalId = c.ExtendedData.TryGetValue(ShopifyCustomerIdKey, out var extObj)
                    ? extObj.UnwrapJsonElement()?.ToString()
                    : c.Id.ToString();

                yield return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Customer ID"] = externalId,
                    ["First Name"] = c.FirstName,
                    ["Last Name"] = c.LastName,
                    ["Email"] = c.Email,
                    ["Phone"] = c.Phone,
                    ["Accepts Email Marketing"] = c.AcceptsMarketing ? "yes" : "no",
                    ["Tax Exempt"] = c.TaxExempt ? "yes" : "no",
                    ["Tags"] = string.Join(", ", c.Tags),
                    ["Note"] = c.Notes,
                    ["Default Address Company"] = addr?.Company,
                    ["Default Address Address1"] = addr?.AddressOne,
                    ["Default Address Address2"] = addr?.AddressTwo,
                    ["Default Address City"] = addr?.TownCity,
                    ["Default Address Province Code"] = addr?.CountyStateCode ?? addr?.CountyState,
                    ["Default Address Country Code"] = addr?.CountryCode,
                    ["Default Address Zip"] = addr?.PostalCode,
                    ["Default Address Phone"] = addr?.Phone
                };
            }

            lastId = customers[^1].Id;
            if (customers.Count < batchSize)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Adds the addresses of a row that the customer does not have. A known customer never gets an incomplete one: a blank
    /// cell is then more likely an edited address than another one.
    /// </summary>
    private (int Created, int Incomplete) AddCustomerAddresses(
        MerchelloDbContext db,
        Customer customer,
        DataSyncMappedRow row,
        string? firstName,
        string? lastName,
        List<CustomerAddress> existingAddresses,
        bool isNewCustomer)
    {
        var (created, incomplete) = (0, 0);
        var addr1 = DataSyncHelpers.Truncate(row.Get("AddressOne"), 500);
        var addr2 = DataSyncHelpers.Truncate(row.Get("AddressTwo"), 500);
        var city = DataSyncHelpers.Truncate(row.Get("AddressCity"), 200);
        var provinceCode = DataSyncHelpers.Truncate(row.Get("AddressProvinceCode"), 20);
        var countryCode = DataSyncHelpers.Truncate(row.Get("AddressCountryCode"), 10);
        var zip = DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get("AddressPostalCode")), 20);
        var company = DataSyncHelpers.Truncate(row.Get("AddressCompany"), 200);
        var addrPhone = DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get("AddressPhone")), 50);
        var fullName = DataSyncHelpers.Truncate($"{firstName} {lastName}".Trim(), 200);

        // The addresses that the row has told about. Another one of the row is never about the same address.
        var known = new List<CustomerAddress>();
        var isOwnAddressIncomplete = false;
        if (HasAddress(row) && FindAddress(row, existingAddresses) is { } found)
        {
            known.Add(found);
        }
        else if (HasAddress(row))
        {
            if (!isNewCustomer && !IsCompleteAddress(addr1, city, zip, countryCode))
            {
                isOwnAddressIncomplete = true;
                incomplete++;
            }
            else
            {
                var entity = customerAddressFactory.Create(
                    customer.Id,
                    "Default",
                    AddressType.Both,
                    isDefault: existingAddresses.Count == 0,
                    name: string.IsNullOrWhiteSpace(fullName) ? null : fullName,
                    company: company,
                    addressOne: addr1,
                    addressTwo: addr2,
                    townCity: city,
                    countyState: provinceCode,
                    countyStateCode: provinceCode,
                    postalCode: zip,
                    country: countryCode,
                    countryCode: countryCode,
                    phone: addrPhone);

                db.CustomerAddresses.Add(entity);
                existingAddresses.Add(entity);
                known.Add(entity);
                created++;
            }
        }

        // Additional addresses from Shopify Admin GraphQL API pull (if present)
        var extraJson = row.GetRaw("AdditionalAddressesJson");
        if (!string.IsNullOrWhiteSpace(extraJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(extraJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var idx = 1;
                    // An address without a second line may be one that got its second line in the shop, so it chooses last
                    foreach (var el in doc.RootElement.EnumerateArray().OrderBy(e => string.IsNullOrWhiteSpace(GetJsonStr(e, "address2"))))
                    {
                        var a1 = DataSyncHelpers.Truncate(GetJsonStr(el, "address1"), 500);
                        var cty = DataSyncHelpers.Truncate(GetJsonStr(el, "city"), 200);
                        var zp = DataSyncHelpers.Truncate(CleanLeadingApostrophe(GetJsonStr(el, "zip")), 20);
                        var cc = DataSyncHelpers.Truncate(GetJsonStr(el, "countryCodeV2") ?? GetJsonStr(el, "countryCode"), 10);

                        if (string.IsNullOrWhiteSpace(a1) && string.IsNullOrWhiteSpace(cty))
                        {
                            continue;
                        }

                        var a2 = DataSyncHelpers.Truncate(GetJsonStr(el, "address2"), 500);
                        var hash = BuildAddressHash(a1, cty, zp, cc);
                        var sameBuilding = existingAddresses.Where(a => BuildAddressHash(a) == hash).ToList();
                        var same = sameBuilding.FirstOrDefault(a => IgnoreCaseAndSpaces(a.AddressTwo) == IgnoreCaseAndSpaces(a2)) ??
                                   (string.IsNullOrWhiteSpace(a2) ? sameBuilding.FirstOrDefault(a => !known.Contains(a)) : null);
                        if (same != null)
                        {
                            known.Add(same);
                            continue;
                        }

                        if (!isNewCustomer && !IsCompleteAddress(a1, cty, zp, cc))
                        {
                            incomplete++;
                            continue;
                        }

                        var pc = DataSyncHelpers.Truncate(GetJsonStr(el, "provinceCode"), 20);
                        var extraEntity = customerAddressFactory.Create(
                            customer.Id,
                            $"Address {++idx}",
                            AddressType.Both,
                            isDefault: false,
                            name: DataSyncHelpers.Truncate(GetJsonStr(el, "name"), 200),
                            company: DataSyncHelpers.Truncate(GetJsonStr(el, "company"), 200),
                            addressOne: a1,
                            addressTwo: a2,
                            townCity: cty,
                            countyState: pc,
                            countyStateCode: pc,
                            postalCode: zp,
                            country: cc,
                            countryCode: cc,
                            phone: DataSyncHelpers.Truncate(CleanLeadingApostrophe(GetJsonStr(el, "phone")), 50));

                        db.CustomerAddresses.Add(extraEntity);
                        existingAddresses.Add(extraEntity);
                        known.Add(extraEntity);
                        created++;
                    }
                }
            }
            catch
            {
                // Ignore malformed optional additional addresses JSON
            }
        }

        // The JSON column can hold the address that the row's own cells leave incomplete. The cells then complete it now,
        // and not only when the file is imported again.
        if (isOwnAddressIncomplete && FindAddress(row, existingAddresses) is { } own)
        {
            incomplete--;
            own.Company = company ?? own.Company;
            own.AddressTwo = addr2 ?? own.AddressTwo;
            own.CountyState = provinceCode ?? own.CountyState;
            own.CountyStateCode = provinceCode ?? own.CountyStateCode;
            own.Phone = addrPhone ?? own.Phone;
        }

        return (created, incomplete);
    }

    private static bool HasAddress(DataSyncMappedRow row) =>
        row.Get("AddressOne") != null || row.Get("AddressCity") != null || row.Get("AddressCountryCode") != null;

    private static bool IsCompleteAddress(string? street, string? city, string? postalCode, string? countryCode) =>
        !string.IsNullOrWhiteSpace(street) &&
        !string.IsNullOrWhiteSpace(city) &&
        !string.IsNullOrWhiteSpace(countryCode) &&
        (!string.IsNullOrWhiteSpace(postalCode) || CheckoutValidator.PostalCodeOptionalCountries.Contains(countryCode.Trim()));

    /// <summary>
    /// The rows of each customer that exists. A blank in one of them next to a filled cell in another does not clear.
    /// </summary>
    private static Dictionary<Guid, List<DataSyncMappedRow>> GroupByCustomer(
        IEnumerable<DataSyncMappedRow> rows,
        CustomerLookups lookups,
        DataSyncImportOptionsDto options,
        bool truncateEnabled) =>
        rows.Select(r => (Row: r, FindExisting(r, lookups, options, truncateEnabled).CustomerId))
            .Where(r => r.CustomerId.HasValue)
            .GroupBy(r => r.CustomerId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Row).ToList());

    /// <summary>
    /// Loads addresses in the order the export uses: the first one is the address an export writes.
    /// </summary>
    private static async Task<Dictionary<Guid, List<CustomerAddress>>> LoadAddressesAsync(
        IQueryable<CustomerAddress> query,
        List<Guid> customerIds,
        CancellationToken ct) =>
        (await query
            .Where(a => customerIds.Contains(a.CustomerId))
            .OrderByDescending(a => a.IsDefault)
            .ThenByDescending(a => a.DateUpdated)
            .ThenBy(a => a.Id)
            .ToListAsync(ct))
        .GroupBy(a => a.CustomerId)
        .ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>
    /// Finds the address a row describes: street, city, postcode and country agree. A blank cell or a missing column cannot
    /// disagree. Addresses can share a building, and then a filled second line decides: another flat is another address, and
    /// only the single address of a street that has no second line yet can get one. When nothing tells them apart, the row
    /// is about the default address, which is the one the columns are named after.
    /// </summary>
    private static CustomerAddress? FindAddress(DataSyncMappedRow row, IReadOnlyCollection<CustomerAddress> addresses)
    {
        var candidates = addresses.Where(a => Agrees(a, blankAgrees: true)).ToList();
        if (row.Get("AddressTwo") != null)
        {
            var isOnlyOneInStreet = addresses.Count(a => candidates.Any(c => HasSameStreet(a, c))) == 1;
            var sameSecondLine = candidates.Where(HasSameSecondLine).ToList();
            candidates = sameSecondLine.Count > 0 ? sameSecondLine
                : isOnlyOneInStreet && string.IsNullOrWhiteSpace(candidates[0].AddressTwo) ? candidates
                : [];
        }

        return candidates
            .OrderByDescending(a => Agrees(a, blankAgrees: false))
            .ThenByDescending(a => HasSameSecondLine(a) && Details(a).All(IsSameDetail))
            .ThenByDescending(a => Details(a).Count(d => row.Get(d.Field) != null && IsSameDetail(d)))
            .ThenByDescending(HasSameSecondLine)
            .FirstOrDefault();

        bool Agrees(CustomerAddress address, bool blankAgrees)
        {
            return Same("AddressOne", address.AddressOne, 500) &&
                   Same("AddressCity", address.TownCity, 200) &&
                   Same("AddressPostalCode", address.PostalCode, 20) &&
                   Same("AddressCountryCode", address.CountryCode, 10);

            bool Same(string field, string? current, int maxLength) =>
                (blankAgrees && row.Get(field) == null) || IsSameDetail((field, current, maxLength));
        }

        static bool HasSameStreet(CustomerAddress left, CustomerAddress right) =>
            IgnoreCaseAndSpaces(left.AddressOne) == IgnoreCaseAndSpaces(right.AddressOne);

        bool HasSameSecondLine(CustomerAddress address) => IsSameDetail(("AddressTwo", address.AddressTwo, 500));

        static (string Field, string? Current, int MaxLength)[] Details(CustomerAddress address) =>
        [
            ("AddressCompany", address.Company, 200),
            ("AddressPhone", address.Phone, 50),
            ("AddressProvinceCode", address.CountyStateCode ?? address.CountyState, 20)
        ];

        // A blank cell is the same as an empty value, and a missing column says nothing
        bool IsSameDetail((string Field, string? Current, int MaxLength) detail)
        {
            var cell = row.Get(detail.Field);
            cell = detail.Field is "AddressPostalCode" or "AddressPhone" ? CleanLeadingApostrophe(cell) : cell;
            return !row.HasColumn(detail.Field) ||
                   DataSyncCellComparer.SameText(IgnoreCaseAndSpaces(DataSyncHelpers.Truncate(cell, detail.MaxLength)), IgnoreCaseAndSpaces(detail.Current));
        }
    }

    private static string IgnoreCaseAndSpaces(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static string BuildAddressHash(CustomerAddress address) =>
        BuildAddressHash(address.AddressOne, address.TownCity, address.PostalCode, address.CountryCode);

    private static string BuildAddressHash(string? addr1, string? city, string? zip, string? countryCode) =>
        string.Join('|', new[] { addr1, city, zip, countryCode }.Select(v => DataSyncCellComparer.Normalize(v).ToUpperInvariant()));

    public async Task<DataSyncImportPlan> PlanImportAsync(
        PlanDataSyncImportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var plan = new DataSyncImportPlan { UpdateMode = parameters.Options.UpdateMode, WillCreateCount = 0, WillUpdateCount = 0, WillSkipCount = 0 };
        var options = parameters.Options;
        var truncateEnabled = options.EnabledAutoFixes?.Contains(DataSyncAutoFixCodes.TruncateMaxLength, StringComparer.OrdinalIgnoreCase) ?? false;
        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, cancellationToken);
        var lookups = await LoadLookupsAsync(isRestrictedStoreScope, cancellationToken);
        var rows = parameters.Document.Rows.Select(r => new DataSyncMappedRow(r, parameters.TargetToSourceMap)).ToList();
        FindSharedIds(rows, lookups, truncateEnabled);
        var rowsByCustomer = GroupByCustomer(rows, lookups, options, truncateEnabled);
        var createdEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ignoredEmails = 0;
        var incompleteAddresses = 0;
        var extraAddresses = 0;
        List<int> unclearRows = [];

        foreach (var batch in rows.Chunk(BatchSize))
        {
            var matches = batch.Select(r => (Row: r, Match: FindExisting(r, lookups, options, truncateEnabled))).ToList();
            var ids = matches.Select(m => m.Match.CustomerId).OfType<Guid>().Distinct().ToList();
            Dictionary<Guid, Customer> customers;
            Dictionary<Guid, List<CustomerAddress>> addresses;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (customers, addresses) = await scope.ExecuteWithContextAsync(async db => (
                    await db.Customers.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken),
                    await LoadAddressesAsync(db.CustomerAddresses.AsNoTracking(), ids, cancellationToken)));
                scope.Complete();
            }

            foreach (var (row, match) in matches)
            {
                if (match.CustomerId is { } id && customers.TryGetValue(id, out var customer))
                {
                    if (options.UpdateMode == DataSyncUpdateMode.CreateOnly ||
                        (isRestrictedStoreScope && !lookups.CurrentStoreCustomerIds.Contains(id) && lookups.OtherStoreCustomerIds.Contains(id)))
                    {
                        plan.WillSkipCount++;
                        continue;
                    }

                    var customerAddresses = addresses.GetValueOrDefault(id) ?? [];
                    ignoredEmails += ReadUpdate(row, rowsByCustomer.GetValueOrDefault(id), customer, customerAddresses, match.ExternalId, plan).IgnoresEmail ? 1 : 0;
                    if (HasAddress(row) && FindAddress(row, customerAddresses) == null)
                    {
                        var isComplete = IsCompleteAddress(row.Get("AddressOne"), row.Get("AddressCity"), row.Get("AddressPostalCode"), row.Get("AddressCountryCode"));
                        incompleteAddresses += isComplete ? 0 : 1;
                        extraAddresses += isComplete && customerAddresses.Count > 0 ? 1 : 0;
                    }

                    plan.WillUpdateCount++;
                }
                else if (match.IsUnclear)
                {
                    unclearRows.Add(row.RowNumber);
                    plan.WillSkipCount++;
                }
                else if (match.IsErased || (match.Email == null && options.MissingEmailPolicy != DataSyncMissingEmailPolicy.SynthesizePlaceholder))
                {
                    plan.WillSkipCount++;
                }
                else if (match.Email == null || createdEmails.Add(match.Email))
                {
                    plan.WillCreateCount++;
                }
                else if (options.UpdateMode == DataSyncUpdateMode.CreateOnly)
                {
                    plan.WillSkipCount++;
                }
                else
                {
                    plan.WillUpdateCount++;
                }
            }
        }

        if (unclearRows.Count > 0)
        {
            plan.AddWarning($"{unclearRows.Count} row(s) will be skipped (row {string.Join(", ", unclearRows.Take(10))}): {UnclearCustomer}");
        }

        if (ignoredEmails > 0)
        {
            plan.AddWarning($"{ignoredEmails} customer(s) were found by ID and have another email address in the file. An import does not change the email address of an existing customer.");
        }

        if (extraAddresses > 0)
        {
            plan.AddWarning($"{extraAddresses} row(s) have an address that the customer does not have, for example another second address line. It will be added next to the existing addresses, which do not change.");
        }

        if (incompleteAddresses > 0)
        {
            plan.AddWarning($"{incompleteAddresses} row(s) have an address that the customer does not have, but its street, city, postcode or country is blank. It will not be added.");
        }

        return plan;
    }

    private static string? NormalizeEmail(string? rawEmail, bool truncateEnabled)
    {
        var email = rawEmail?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(email) ? null : truncateEnabled ? DataSyncHelpers.Truncate(email, 254) : email;
    }

    /// <summary>
    /// Finds the customer a row belongs to. Exports write our own ID for customers that never came from Shopify, so that
    /// ID is recognised and is not mistaken for a Shopify customer ID.
    /// </summary>
    private static CustomerMatch FindExisting(DataSyncMappedRow row, CustomerLookups lookups, DataSyncImportOptionsDto options, bool truncateEnabled)
    {
        var externalId = CleanLeadingApostrophe(row.Get("ExternalId"));
        externalId = externalId != null && lookups.SharedIds.Contains(externalId) ? null : externalId;
        var email = NormalizeEmail(row.Get("Email"), truncateEnabled);
        if (externalId != null && lookups.ExternalIdToCustomerId.TryGetValue(externalId, out var byExternalId))
        {
            return new CustomerMatch(byExternalId, externalId, false, email);
        }

        if (Guid.TryParse(externalId, out var ownId))
        {
            if (lookups.ErasedCustomerIds.Contains(ownId))
            {
                return new CustomerMatch(null, null, true, email);
            }

            if (lookups.CustomerIds.Contains(ownId))
            {
                return new CustomerMatch(ownId, null, false, email);
            }
        }

        if (email == null && options.MissingEmailPolicy == DataSyncMissingEmailPolicy.SynthesizePlaceholder)
        {
            email = DataSyncHelpers.SynthesizeMissingEmail(
                externalId, CleanLeadingApostrophe(row.Get("Phone")), row.Get("FirstName"), row.Get("LastName"), row.RowNumber);
        }

        var found = email != null && lookups.EmailToCustomerId.TryGetValue(email, out var byEmail) ? byEmail : (Guid?)null;
        return new CustomerMatch(found, externalId, false, email) { IsUnclear = found == null && IsUnclear(row, lookups) };
    }

    /// <summary>
    /// Finds IDs that the shop does not know and that the file gives to rows with different email addresses, one of which
    /// belongs to a customer. Such an ID says nothing: if a new customer got it, the next import would take the rows of the
    /// existing customer for that new one.
    /// </summary>
    private static void FindSharedIds(IEnumerable<DataSyncMappedRow> rows, CustomerLookups lookups, bool truncateEnabled)
    {
        var emailsById = rows
            .Select(r => (Id: CleanLeadingApostrophe(r.Get("ExternalId")), Email: NormalizeEmail(r.Get("Email"), truncateEnabled)))
            .Where(r => r.Id != null && r.Email != null && !lookups.ExternalIdToCustomerId.ContainsKey(r.Id) &&
                        !(Guid.TryParse(r.Id, out var ownId) && (lookups.CustomerIds.Contains(ownId) || lookups.ErasedCustomerIds.Contains(ownId))))
            .GroupBy(r => r.Id!, r => r.Email!, StringComparer.OrdinalIgnoreCase);
        lookups.SharedIds.UnionWith(emailsById
            .Where(g => g.Distinct().Skip(1).Any() && g.Any(lookups.EmailToCustomerId.ContainsKey))
            .Select(g => g.Key));
    }

    /// <summary>
    /// True when the cells that name a customer were emptied, and the other cells fit a customer that exists or say nothing.
    /// Adding a customer for such a row would make a second record of the same person.
    /// </summary>
    private static bool IsUnclear(DataSyncMappedRow row, CustomerLookups lookups)
    {
        if (!row.IsBlank("ExternalId") || !row.IsBlank("Email"))
        {
            return false;
        }

        var name = PersonName(row.Get("FirstName"), row.Get("LastName"));
        var phone = PhoneDigits(row.Get("Phone"));
        return (name.Length == 0 && phone.Length == 0) || lookups.Names.Contains(name) || lookups.Phones.Contains(phone);
    }

    private static string PersonName(string? firstName, string? lastName) => IgnoreCaseAndSpaces(DataSyncCellComparer.Normalize($"{firstName} {lastName}"));

    private static string PhoneDigits(string? phone) => string.Concat((phone ?? string.Empty).Where(char.IsAsciiDigit));

    private static bool IsTaxExemptBlocked(Customer customer, CustomerLookups lookups, bool isRestrictedStoreScope) =>
        isRestrictedStoreScope && (lookups.OtherStoreCustomerIds.Contains(customer.Id) || customer.MemberKey.HasValue);

    /// <summary>
    /// Works out what one row changes on an existing customer. The preview and the import both use this.
    /// </summary>
    private static CustomerRowUpdate ReadUpdate(
        DataSyncMappedRow row,
        IReadOnlyCollection<DataSyncMappedRow>? rowsOfCustomer,
        Customer customer,
        List<CustomerAddress> addresses,
        string? externalId,
        DataSyncImportPlan plan)
    {
        var changes = new DataSyncRowChanges(row, plan, customer.Id, rowsOfCustomer);
        var extendedData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        // A GUID is the ID of another Merchello site, which must not replace a Shopify customer ID
        ApplyCustomerExtendedData(
            extendedData,
            Guid.TryParse(externalId, out _) || changes.IsContradicted("ExternalId") ? null : externalId,
            changes.IsContradicted("AcceptsSmsMarketing", r => r.GetBool("AcceptsSmsMarketing")) ? null : row.GetBool("AcceptsSmsMarketing"),
            changes.IsContradicted("AcceptsWhatsAppMarketing", r => r.GetBool("AcceptsWhatsAppMarketing")) ? null : row.GetBool("AcceptsWhatsAppMarketing"),
            false);
        foreach (var (key, value) in extendedData.ToList())
        {
            if (customer.ExtendedData.TryGetValue(key, out var current) &&
                string.Equals(current.UnwrapJsonElement()?.ToString(), value.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                extendedData.Remove(key);
            }
        }

        var email = row.Get("Email");
        return new CustomerRowUpdate
        {
            FirstName = ReadName("FirstName", customer.FirstName),
            LastName = ReadName("LastName", customer.LastName),
            Phone = changes.Text("Phone", customer.Phone, 50, CleanLeadingApostrophe),
            Notes = changes.Text("Notes", customer.Notes, 2000),
            TaxExemptionNumber = changes.Text("TaxExemptionNumber", customer.TaxExemptionNumber, 100),
            TaxExempt = changes.Flag("TaxExempt", customer.TaxExempt).Value,
            AcceptsMarketing = changes.Flag("AcceptsEmailMarketing", customer.AcceptsMarketing).Value,
            Tags = ReadTags(),
            Address = ReadAddress(),
            ExtendedData = extendedData,
            IgnoresEmail = email != null && !string.Equals(email, customer.Email, StringComparison.OrdinalIgnoreCase)
        };

        // A blank never removes a name
        DataSyncCellChange<string> ReadName(string field, string? current) =>
            row.Get(field) == null ? default : changes.Text(field, current, 200);

        List<string>? ReadTags()
        {
            var change = changes.Text("Tags", string.Join(", ", customer.Tags));
            if (change.Kind == DataSyncCellChangeKind.Keep)
            {
                return null;
            }

            if (change.IsClear)
            {
                return [];
            }

            // A tag may contain the separator, so tags the customer already has are recognised as a whole
            var text = change.Value!;
            List<string> tags = [];
            foreach (var tag in customer.Tags.Where(t => t.Contains(',') && text.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                tags.Add(tag);
                text = text.Replace(tag, string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            tags = [.. tags, .. ParseTags(text)];
            // A tag that the file does not list is only removed in a full import, after confirmation
            if (customer.Tags.Except(tags, StringComparer.OrdinalIgnoreCase).Any() &&
                !changes.TryClear("Tags", string.Join(", ", customer.Tags)))
            {
                tags = [.. customer.Tags, .. tags];
            }

            tags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return tags.SequenceEqual(customer.Tags, StringComparer.Ordinal) ? null : tags;
        }

        // A row with another street, city, postcode or country describes another address, which is added to the list.
        // An address is never removed by an import.
        CustomerAddressUpdate? ReadAddress()
        {
            if (!row.HasColumn("AddressOne") && !row.HasColumn("AddressCity") && !row.HasColumn("AddressPostalCode"))
            {
                return null;
            }

            if (FindAddress(row, addresses) is not { } address)
            {
                return null;
            }

            var rowsOfAddress = rowsOfCustomer is { Count: > 1 } ? rowsOfCustomer.Where(r => FindAddress(r, addresses) == address).ToList() : null;
            var addressChanges = new DataSyncRowChanges(row, plan, address.Id, rowsOfAddress);
            var update = new CustomerAddressUpdate(
                address,
                addressChanges.Text("AddressCompany", address.Company, 200),
                addressChanges.Text("AddressTwo", address.AddressTwo, 500),
                addressChanges.Text("AddressProvinceCode", address.CountyStateCode ?? address.CountyState, 20),
                addressChanges.Text("AddressPhone", address.Phone, 50, CleanLeadingApostrophe));
            return update.HasChanges ? update : null;
        }
    }

    /// <summary>
    /// Preloads the indexes that find an existing customer (by our own ID, by Shopify customer ID and by email).
    /// </summary>
    private async Task<CustomerLookups> LoadLookupsAsync(bool isRestrictedStoreScope, CancellationToken ct)
    {
        Dictionary<string, Guid> emailToCustomerId;
        Dictionary<string, Guid> externalIdToCustomerId;
        HashSet<Guid> currentStoreCustomerIds;
        HashSet<Guid> otherStoreCustomerIds;
        HashSet<Guid> customerIds = [];
        HashSet<Guid> erasedCustomerIds = [];
        HashSet<string> names = [];
        HashSet<string> phones = [];

        using (var preloadScope = efCoreScopeProvider.CreateScope())
        {
            (emailToCustomerId, externalIdToCustomerId, currentStoreCustomerIds, otherStoreCustomerIds) = await preloadScope.ExecuteWithContextAsync(async db =>
            {
                var existing = await db.Customers.AsNoTracking()
                    .Select(c => new { c.Id, c.Email, c.FirstName, c.LastName, c.Phone, c.ExtendedData, c.IsAnonymized })
                    .ToListAsync(ct);

                var byEmail = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                var byExtId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

                foreach (var c in existing)
                {
                    if (c.IsAnonymized)
                    {
                        erasedCustomerIds.Add(c.Id);
                        continue;
                    }

                    customerIds.Add(c.Id);
                    names.Add(PersonName(c.FirstName, c.LastName));
                    phones.Add(PhoneDigits(c.Phone));
                    if (!string.IsNullOrWhiteSpace(c.Email))
                    {
                        byEmail.TryAdd(c.Email.Trim(), c.Id);
                    }

                    if (c.ExtendedData.TryGetValue(ShopifyCustomerIdKey, out var extObj))
                    {
                        var extStr = extObj.UnwrapJsonElement()?.ToString();
                        if (!string.IsNullOrWhiteSpace(extStr))
                        {
                            byExtId.TryAdd(extStr.Trim(), c.Id);
                        }
                    }
                }

                var inCurrentStore = new HashSet<Guid>();
                var inOtherStore = new HashSet<Guid>();
                if (isRestrictedStoreScope && storeContext != null)
                {
                    var scopeFilter = storeContext.GetScopeFilter();
                    var invoicePairs = await db.Invoices.AsNoTracking()
                        .Select(i => new { i.CustomerId, i.StoreId })
                        .Distinct()
                        .ToListAsync(ct);
                    foreach (var pair in invoicePairs)
                    {
                        if (pair.StoreId.MatchesStoreScope(scopeFilter))
                        {
                            inCurrentStore.Add(pair.CustomerId);
                        }
                        else
                        {
                            inOtherStore.Add(pair.CustomerId);
                        }
                    }

                    var runStorePairs = await (
                        from rec in db.DataSyncRunRecords.AsNoTracking()
                        join run in db.DataSyncRuns.AsNoTracking() on rec.RunId equals run.Id
                        where rec.EntityKind == "Customer" && rec.Action == DataSyncRecordAction.Created
                        select new { rec.EntityId, run.StoreId })
                        .Distinct()
                        .ToListAsync(ct);
                    foreach (var pair in runStorePairs)
                    {
                        if (pair.StoreId.MatchesStoreScope(scopeFilter))
                        {
                            inCurrentStore.Add(pair.EntityId);
                        }
                        else
                        {
                            inOtherStore.Add(pair.EntityId);
                        }
                    }
                }

                return (byEmail, byExtId, inCurrentStore, inOtherStore);
            });
            preloadScope.Complete();
        }

        names.Remove(string.Empty);
        phones.Remove(string.Empty);
        return new CustomerLookups(emailToCustomerId, externalIdToCustomerId, customerIds, erasedCustomerIds, currentStoreCustomerIds, otherStoreCustomerIds, names, phones);
    }

    private static void ApplyCustomerExtendedData(
        Dictionary<string, object> extendedData,
        string? externalId,
        bool? acceptsSms,
        bool? acceptsWhatsApp,
        bool synthesizedEmail)
    {
        if (!string.IsNullOrWhiteSpace(externalId))
        {
            extendedData[ShopifyCustomerIdKey] = externalId;
        }

        if (acceptsSms.HasValue)
        {
            extendedData[AcceptsSmsKey] = acceptsSms.Value;
        }

        if (acceptsWhatsApp.HasValue)
        {
            extendedData[AcceptsWhatsAppKey] = acceptsWhatsApp.Value;
        }

        if (synthesizedEmail)
        {
            extendedData[SynthesizedEmailKey] = true;
        }
    }

    private sealed record CustomerLookups(
        Dictionary<string, Guid> EmailToCustomerId,
        Dictionary<string, Guid> ExternalIdToCustomerId,
        HashSet<Guid> CustomerIds,
        HashSet<Guid> ErasedCustomerIds,
        HashSet<Guid> CurrentStoreCustomerIds,
        HashSet<Guid> OtherStoreCustomerIds,
        HashSet<string> Names,
        HashSet<string> Phones)
    {
        public HashSet<string> SharedIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record CustomerMatch(Guid? CustomerId, string? ExternalId, bool IsErased, string? Email)
    {
        public bool IsUnclear { get; init; }

        public void Deconstruct(out Guid? customerId, out string? externalId, out bool isErased) =>
            (customerId, externalId, isErased) = (CustomerId, ExternalId, IsErased);
    }

    private sealed record CustomerAddressUpdate(
        CustomerAddress Address,
        DataSyncCellChange<string> Company,
        DataSyncCellChange<string> AddressTwo,
        DataSyncCellChange<string> Province,
        DataSyncCellChange<string> Phone)
    {
        public bool HasChanges => Company.IsChange || AddressTwo.IsChange || Province.IsChange || Phone.IsChange;

        public void Apply()
        {
            Address.Company = Company.Or(Address.Company);
            Address.AddressTwo = AddressTwo.Or(Address.AddressTwo);
            Address.Phone = Phone.Or(Address.Phone);
            if (Province.IsChange)
            {
                Address.CountyState = Province.Value;
                Address.CountyStateCode = Province.Value;
            }

            Address.DateUpdated = DateTime.UtcNow;
        }
    }

    private sealed record CustomerRowUpdate
    {
        public DataSyncCellChange<string> FirstName { get; init; }
        public DataSyncCellChange<string> LastName { get; init; }
        public DataSyncCellChange<string> Phone { get; init; }
        public DataSyncCellChange<string> Notes { get; init; }
        public DataSyncCellChange<string> TaxExemptionNumber { get; init; }
        public bool? TaxExempt { get; init; }
        public bool? AcceptsMarketing { get; init; }
        public List<string>? Tags { get; init; }
        public CustomerAddressUpdate? Address { get; init; }
        public required Dictionary<string, object> ExtendedData { get; init; }
        public bool IgnoresEmail { get; init; }

        public bool HasChanges =>
            FirstName.IsChange || LastName.IsChange || Phone.IsChange || Notes.IsChange || TaxExemptionNumber.IsChange ||
            TaxExempt.HasValue || AcceptsMarketing.HasValue || Tags != null || Address != null || ExtendedData.Count > 0;

        public void ApplyTo(Customer customer)
        {
            customer.FirstName = FirstName.Or(customer.FirstName);
            customer.LastName = LastName.Or(customer.LastName);
            customer.Phone = Phone.Or(customer.Phone);
            customer.Notes = Notes.Or(customer.Notes);
            customer.TaxExemptionNumber = TaxExemptionNumber.Or(customer.TaxExemptionNumber);
            customer.TaxExempt = TaxExempt ?? customer.TaxExempt;
            if (AcceptsMarketing is { } acceptsMarketing)
            {
                customer.AcceptsMarketing = acceptsMarketing;
                customer.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow;
                customer.MarketingConsentSource = Constants.MarketingConsentSources.Import;
                customer.MarketingOptInLevel = acceptsMarketing ? MarketingOptInLevel.SingleOptIn : MarketingOptInLevel.Unknown;
            }

            if (Tags != null)
            {
                customer.SetTags(Tags);
            }

            foreach (var (key, value) in ExtendedData)
            {
                customer.ExtendedData[key] = value;
            }

            Address?.Apply();
        }
    }

    private static List<string> ParseTags(string? rawTags) =>
        string.IsNullOrWhiteSpace(rawTags)
            ? []
            : rawTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static string? CleanLeadingApostrophe(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length >= 2 && value[0] == '\''
            ? value[1..].Trim()
            : value;

    private static string? GetJsonStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;
}
