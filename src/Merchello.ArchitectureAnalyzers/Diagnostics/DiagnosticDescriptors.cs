using Microsoft.CodeAnalysis;

namespace Merchello.ArchitectureAnalyzers.Diagnostics;

internal static class DiagnosticDescriptors
{
    private const string CategoryArchitecture = "Architecture";

    public static readonly DiagnosticDescriptor NoDbContextInControllers = new(
        id: DiagnosticIds.NoDbContextInControllers,
        title: "Controllers must not use DbContext directly",
        messageFormat: "Controller '{0}' uses DbContext type '{1}'. Use a service instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Controllers should remain thin and avoid direct DbContext usage.");

    public static readonly DiagnosticDescriptor NoEfCoreCallsInControllers = new(
        id: DiagnosticIds.NoEfCoreCallsInControllers,
        title: "Controllers must not execute EF Core operations",
        messageFormat: "Controller '{0}' calls EF Core API '{1}'. Move query logic to a service.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "EF Core operations should be performed in services only.");

    public static readonly DiagnosticDescriptor EntityCreationViaFactory = new(
        id: DiagnosticIds.EntityCreationViaFactory,
        title: "Domain entities must be created via factories",
        messageFormat: "Type '{0}' should be created via a factory, not with 'new'",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Domain object creation should be centralized in factory classes.");

    public static readonly DiagnosticDescriptor NoBeginTransactionInsideScope = new(
        id: DiagnosticIds.NoBeginTransactionInsideScope,
        title: "Do not begin explicit transactions inside ExecuteWithContextAsync",
        messageFormat: "Call to '{0}' is inside ExecuteWithContextAsync. EFCoreScope already manages transactions.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Nested transactions inside EFCoreScope execution cause runtime failures.");

    public static readonly DiagnosticDescriptor ConstructorInjectionOnly = new(
        id: DiagnosticIds.ConstructorInjectionOnly,
        title: "Use constructor injection for dependencies",
        messageFormat: "Type '{0}' has public settable dependency property '{1}'. Use constructor injection.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Setter/property injection should not be used in services and controllers.");

    public static readonly DiagnosticDescriptor NoAutoMapper = new(
        id: DiagnosticIds.NoAutoMapper,
        title: "AutoMapper usage is forbidden",
        messageFormat: "AutoMapper usage detected: '{0}'. Use explicit mapping methods.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Merchello architecture requires explicit mapping, not AutoMapper.");

    public static readonly DiagnosticDescriptor CrudResultForMutations = new(
        id: DiagnosticIds.CrudResultForMutations,
        title: "Mutation service methods should return CrudResult<T>",
        messageFormat: "Method '{0}' appears to mutate state but does not return CrudResult<T>",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Mutation operations should return CrudResult<T> for consistent failure handling.");

    public static readonly DiagnosticDescriptor CancellationTokenOnAsyncServiceMethods = new(
        id: DiagnosticIds.CancellationTokenOnAsyncServiceMethods,
        title: "Public async service methods should accept CancellationToken",
        messageFormat: "Method '{0}' is async and public but has no CancellationToken parameter",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Public async service APIs should support cancellation.");

    public static readonly DiagnosticDescriptor RoroParameterModel = new(
        id: DiagnosticIds.RoroParameterModel,
        title: "Service methods should use parameter models (RORO)",
        messageFormat: "Method '{0}' has {1} scalar parameters. Prefer a parameter model.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Service APIs should favor request/parameter objects over long scalar parameter lists.");

    public static readonly DiagnosticDescriptor NoQueryableMinMaxProjection = new(
        id: DiagnosticIds.NoQueryableMinMaxProjection,
        title: "Do not use Min/Max inside IQueryable Select projection",
        messageFormat: "Invocation '{0}' inside IQueryable Select projection is not SQLite-safe. Aggregate in memory.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "SQLite provider cannot translate this pattern reliably.");

    public static readonly DiagnosticDescriptor RequireUnwrapJsonElement = new(
        id: DiagnosticIds.RequireUnwrapJsonElement,
        title: "Dictionary object values must be unwrapped before Convert.*",
        messageFormat: "Call to '{0}' should unwrap JsonElement first (e.g., .UnwrapJsonElement())",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "System.Text.Json dictionary object values may be JsonElement and require unwrapping.");

    public static readonly DiagnosticDescriptor ShippingTaxSingleSourceOfTruth = new(
        id: DiagnosticIds.ShippingTaxSingleSourceOfTruth,
        title: "Shipping tax logic must use provider/service entry points",
        messageFormat: "Potential hardcoded shipping tax calculation in '{0}'. Use tax provider manager and proportional tax service.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Shipping tax calculations must flow through centralized provider and tax calculation services.");

    public static readonly DiagnosticDescriptor OnePublicTypePerFile = new(
        id: DiagnosticIds.OnePublicTypePerFile,
        title: "Only one public type per file in domain folders",
        messageFormat: "File contains {0} public types but should contain only one. Type '{1}' should be in its own file.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Each public class, record, enum, and interface should be in its own file in Dtos, Models, Parameters, Interfaces, and Services folders.");

    public static readonly DiagnosticDescriptor NoBusinessLogicInControllers = new(
        id: DiagnosticIds.NoBusinessLogicInControllers,
        title: "Controllers must not contain business logic",
        messageFormat: "Controller '{0}' contains LINQ aggregation '{1}'. Move business logic to a service.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Controllers should be thin HTTP orchestration only. Business logic belongs in services.");

    public static readonly DiagnosticDescriptor CentralizedCalculationSourceOfTruth = new(
        id: DiagnosticIds.CentralizedCalculationSourceOfTruth,
        title: "Key calculations must use designated service methods",
        messageFormat: "'{0}' appears to duplicate centralized calculation logic. Use the designated service method instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Business calculations must be centralized in designated services to prevent duplication and inconsistency.");

    public static readonly DiagnosticDescriptor MultiCurrencyDirectionGuard = new(
        id: DiagnosticIds.MultiCurrencyDirectionGuard,
        title: "Multi-currency conversion direction must be correct",
        messageFormat: "Potential wrong currency conversion direction in '{0}'. A display rate multiplies store amounts, a pricing rate divides them. Name the rate and the result after their currency so the direction is clear.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A pricing rate (presentment to store) divides store amounts and multiplies presentment amounts. A display rate (store to presentment) does the opposite. Mixing directions causes financial bugs.");

    public static readonly DiagnosticDescriptor NotificationHandlerFaultTolerance = new(
        id: DiagnosticIds.NotificationHandlerFaultTolerance,
        title: "Notification handlers should be fault-tolerant",
        messageFormat: "Handler '{0}' does not wrap '{1}' body in a fault-tolerant try/catch. Unhandled exceptions break the notification pipeline.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "After-event notification handlers should catch and log exceptions to prevent pipeline failures.");

    public static readonly DiagnosticDescriptor NoDirectInventoryMutation = new(
        id: DiagnosticIds.NoDirectInventoryMutation,
        title: "Stock mutations must go through InventoryService",
        messageFormat: "Direct mutation of '{0}' detected outside InventoryService. Use InventoryService methods instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Stock and ReservedStock must only be modified through InventoryService to maintain consistency.");

    public static readonly DiagnosticDescriptor DigitalProductExtendedDataOnly = new(
        id: DiagnosticIds.DigitalProductExtendedDataOnly,
        title: "Digital product settings must use ExtendedData",
        messageFormat: "Property '{0}' on '{1}' appears to be a digital product setting. Use ExtendedData constant keys instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Digital product settings should be stored in ExtendedData to avoid model bloat and unnecessary migrations.");

    public static readonly DiagnosticDescriptor NotificationHandlerPriorityRange = new(
        id: DiagnosticIds.NotificationHandlerPriorityRange,
        title: "Notification handler priority should be in expected range",
        messageFormat: "Handler '{0}' has priority {1} which may not match its purpose. Expected range for {2}: {3}.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "Notification handler priorities should follow documented ranges for correct execution ordering.");

    public static readonly DiagnosticDescriptor TaxGroupIdPreservation = new(
        id: DiagnosticIds.TaxGroupIdPreservation,
        title: "TaxGroupId must be preserved through line item chain",
        messageFormat: "Line item creation in '{0}' may not preserve TaxGroupId. Ensure TaxGroupId is set for tax provider compatibility.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "TaxGroupId must flow from ProductRoot through line items to invoice for external tax provider support.");

    public static readonly DiagnosticDescriptor NoFixedCostOnDynamicShippingProvider = new(
        id: DiagnosticIds.NoFixedCostOnDynamicShippingProvider,
        title: "Dynamic shipping providers cannot have fixed costs",
        messageFormat: "Shipping configuration sets Cost alongside a dynamic provider key '{0}'. Dynamic providers fetch rates from carrier APIs.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "External/dynamic shipping providers (UsesLiveRates=true) must not have fixed costs. Use flat-rate provider for fixed pricing.");

    public static readonly DiagnosticDescriptor ShippingSelectionKeyContract = new(
        id: DiagnosticIds.ShippingSelectionKeyContract,
        title: "Shipping selection keys must follow the documented format",
        messageFormat: "Selection key '{0}' does not match expected format 'so:id' or 'dyn:provider:serviceCode'",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Shipping selection keys must follow the stable contract: 'so:{guid}' for flat-rate or 'dyn:{provider}:{serviceCode}' for dynamic.");

    public static readonly DiagnosticDescriptor NoNestedInventoryMutationInScope = new(
        id: DiagnosticIds.NoNestedInventoryMutationInScope,
        title: "Do not invoke InventoryService stock mutations inside ExecuteWithContextAsync",
        messageFormat: "Call to 'IInventoryService.{0}' is inside ExecuteWithContextAsync. Mutate stock outside the outer EF Core scope to prevent nested-scope deadlocks and leaked reservations.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "InventoryService manages its own EFCoreScope and database locks. Invoking stock mutations inside an outer ExecuteWithContextAsync lambda causes SQLite lock contention and breaks rollback boundaries.");

    public static readonly DiagnosticDescriptor RequireSplitQueryForMultipleCollectionIncludes = new(
        id: DiagnosticIds.RequireSplitQueryForMultipleCollectionIncludes,
        title: "Use AsSplitQuery when including multiple collection navigations",
        messageFormat: "Query includes {0} collection navigations without calling AsSplitQuery(). Add AsSplitQuery() to prevent Cartesian product explosion.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Including two or more collection navigations in a single SQL query produces a Cartesian product. Add .AsSplitQuery() to the query chain.");

    public static readonly DiagnosticDescriptor NoSyncStoreSettingsInAsyncContext = new(
        id: DiagnosticIds.NoSyncStoreSettingsInAsyncContext,
        title: "Do not call synchronous store settings getters in async contexts",
        messageFormat: "Call to 'IMerchelloStoreSettingsService.{0}()' in an async context or ExecuteWithContextAsync risks sync-over-async deadlocks. Use GetRuntimeSettingsAsync() instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Synchronous store settings accessors block the calling thread with sync-over-async waits. Always await GetRuntimeSettingsAsync() inside async methods and EF Core scope lambdas.");

    public static readonly DiagnosticDescriptor NoInMemoryPagingAfterToListAsync = new(
        id: DiagnosticIds.NoInMemoryPagingAfterToListAsync,
        title: "Do not page core entity sets in memory after ToListAsync",
        messageFormat: "Method '{0}' performs in-memory Skip/Take paging after ToListAsync() on core entity set '{1}'. Push filtering, sorting, and paging into SQL.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Materializing entire core entity tables (Invoices, Products, RootProducts, Customers, Orders) via ToListAsync() before Skip/Take causes unbounded memory growth.");

    public static readonly DiagnosticDescriptor NoMultipleExecuteWithContextOnSameScope = new(
        id: DiagnosticIds.NoMultipleExecuteWithContextOnSameScope,
        title: "Do not call ExecuteWithContextAsync multiple times on the same EFCoreScope",
        messageFormat: "EFCoreScope '{0}' invokes ExecuteWithContextAsync more than once. Combine queries into a single ExecuteWithContextAsync call or use separate braced scopes.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Calling ExecuteWithContextAsync multiple times on the same EFCoreScope across I/O or nested scopes causes SQLite deferred transaction lock escalation ('SQLite Error 5: database is locked') and stale DbContext tracking.");

    public static readonly DiagnosticDescriptor NoAwaitAfterEfCoreScopeComplete = new(
        id: DiagnosticIds.NoAwaitAfterEfCoreScopeComplete,
        title: "Do not await asynchronous work after EFCoreScope.Complete() while the scope is still undisposed",
        messageFormat: "Asynchronous 'await' runs after '{0}.Complete()' while the EFCoreScope is still open. Close the scope in a braced 'using (var {0} = ...)' block before awaiting notifications, cache invalidation, I/O, or nested services.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Umbraco EFCoreScope.Complete() only marks the scope completed; commit, DbContext pool return, and SQLite write-lock release happen in Dispose(). Awaiting while an undisposed scope remains open keeps transactions and locks active and can deadlock.");

    public static readonly DiagnosticDescriptor NoExecutionContextSuppressFlowWithStoreContext = new(
        id: DiagnosticIds.NoExecutionContextSuppressFlowWithStoreContext,
        title: "Restore IStoreContext when scheduling background work under ExecutionContext.SuppressFlow()",
        messageFormat: "ExecutionContext.SuppressFlow() in '{0}' suppresses AsyncLocal IStoreContext state without establishing a store scope inside the scheduled delegate. Capture the active store and call IStoreContext.BeginScope(...) inside the worker.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "ExecutionContext.SuppressFlow() strips AsyncLocal values including IStoreContext. Background tasks scheduled from store-aware types must explicitly re-establish store scope via BeginScope.");

    public static readonly DiagnosticDescriptor RequireStoreScopeOnProviderManagerCallForEntity = new(
        id: DiagnosticIds.RequireStoreScopeOnProviderManagerCallForEntity,
        title: "Establish entity store scope before resolving providers for an Invoice or Order",
        messageFormat: "Method '{0}' resolves provider '{1}' while operating on an Invoice/Order without binding store scope. Call BeginScope/BeginResolvedStoreScope for the entity's StoreId first.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Provider managers partition configurations and credentials by IStoreContext. Resolving providers for an entity loaded under AllStoresScope or an async handler without binding the entity's StoreId risks using the wrong store's credentials.");

    public static readonly DiagnosticDescriptor NoFailOpenNullServiceAuthorization = new(
        id: DiagnosticIds.NoFailOpenNullServiceAuthorization,
        title: "Authorization and permission checks must fail closed when a dependency is null",
        messageFormat: "Authorization/permission check in '{0}' returns 'true' when '{1}' is null. Fail closed (return false) when security dependencies are unavailable.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Returning true when a permission, authorization, or ownership dependency is null creates a fail-open security bypass.");

    public static readonly DiagnosticDescriptor RequireStoreIdQueryFilterOrScope = new(
        id: DiagnosticIds.RequireStoreIdQueryFilterOrScope,
        title: "Queries on store-scoped DbSets must apply store scoping",
        messageFormat: "Query on store-scoped DbSet '{0}' in '{1}' does not apply ApplyStoreScope, MatchesStoreScope, or an explicit StoreId filter",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Store-aware services and controllers querying store-scoped DbSets must filter or verify StoreId to prevent cross-store data leaks.");

    public static readonly DiagnosticDescriptor NoAsyncMethodReturningStoreScope = new(
        id: DiagnosticIds.NoAsyncMethodReturningStoreScope,
        title: "Do not mutate AsyncLocal store scope inside an async method returning IDisposable",
        messageFormat: "Async method '{0}' calls '{1}' while returning a Task/ValueTask of IDisposable. AsyncLocal mutations revert when an async state machine returns; split resolution from synchronous BeginResolvedStoreScope or accept an async callback.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "In .NET, AsyncLocal<T> writes inside an async method do not flow back to the caller when the async state machine completes. Never return an IStoreContext scope lease from an async method.");

    public static readonly DiagnosticDescriptor NoRootRelativeUriAgainstBaseUri = new(
        id: DiagnosticIds.NoRootRelativeUriAgainstBaseUri,
        title: "Do not pass a root-relative path starting with '/' to new Uri(baseUri, relativeUri)",
        messageFormat: "new Uri(baseUri, {0}) strips any store path prefix (e.g. '/uk') from baseUri per RFC 3986. Use StoreRoutingHelper.CombineWebsiteUrl or trim leading slashes against a trailing-slash base URI.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "RFC 3986 URI resolution discards the base URI path when the relative URI starts with '/'. Path-prefix multi-stores break checkout, payment-link, recovery, and MCP links when root-relative paths are passed to new Uri(baseUri, relative).");

    public static readonly DiagnosticDescriptor NoUnboundedCompositeKeyAssignment = new(
        id: DiagnosticIds.NoUnboundedCompositeKeyAssignment,
        title: "Do not assign unbounded composite interpolated strings to fixed-length key columns",
        messageFormat: "Assignment to '{0}' uses an unbounded composite interpolated string that can exceed SQL Server nvarchar max length. Hash or bound the key via a deterministic SHA-256/length-bounding helper.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "SQLite ignores HasMaxLength(N), masking SQL Server truncation crashes (SqlException 2628) when unbounded interpolated strings with multiple GUIDs or external IDs are assigned to IdempotencyKey/WebhookEventId/MessageId.");

    public static readonly DiagnosticDescriptor NoDirectAsyncCallUnderSuppressFlow = new(
        id: DiagnosticIds.NoDirectAsyncCallUnderSuppressFlow,
        title: "Wrap async work in Task.Run or Timer under ExecutionContext.SuppressFlow()",
        messageFormat: "Direct async call '{0}' inside ExecutionContext.SuppressFlow() is incompatible with .NET 11 runtime async. Wrap background work in Task.Run(...), ThreadPool.QueueUserWorkItem(...), or Timer.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Under .NET 11 runtime async, invoking an async method directly under ExecutionContext.SuppressFlow() breaks flow restoration. Always wrap with Task.Run or Timer.");

    public static readonly DiagnosticDescriptor NoTaskWhenAllOverDbTouchingServices = new(
        id: DiagnosticIds.NoTaskWhenAllOverDbTouchingServices,
        title: "Do not run Task.WhenAll over DB-touching services or EFCoreScope calls",
        messageFormat: "Task.WhenAll in '{0}' executes DB-touching operation '{1}' concurrently, risking AsyncLocal EFCoreScope corruption and SQLite lock contention. Run sequentially or isolate workers under ExecutionContext.SuppressFlow() + Task.Run.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Umbraco EFCoreScope uses AsyncLocal ambient scopes. Concurrent Task.WhenAll execution over DB-touching services corrupts ambient scope state.");

    public static readonly DiagnosticDescriptor NoDirectHttpClientWithoutSafeHandler = new(
        id: DiagnosticIds.NoDirectHttpClientWithoutSafeHandler,
        title: "Do not instantiate bare HttpClient in Merchello services, providers, or adapters",
        messageFormat: "The HttpClient in '{0}' bypasses IHttpClientFactory pooling or UrlSecurityValidator SSRF protections. Inject IHttpClientFactory and ask it for a client by the name under which its hardened handler is registered, or pass UrlSecurityValidator.CreateSafeSocketsHttpHandler().",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Instantiating parameterless HttpClient leaks sockets and bypasses SSRF / DNS-rebinding protections for outbound merchant URL requests. The default client of IHttpClientFactory (CreateClient without a name) has the standard handler, which follows redirects and uses the proxy of the machine.");

    public static readonly DiagnosticDescriptor NoIsMultiStoreActiveSecurityGate = new(
        id: DiagnosticIds.NoIsMultiStoreActiveSecurityGate,
        title: "Do not gate multi-store tenant isolation filters on IStoreContext.IsMultiStoreActive",
        messageFormat: "Method '{0}' branches on IsMultiStoreActive near store-isolation logic. IsMultiStoreActive defaults to false outside HTTP middleware (background jobs/webhooks); query IMerchelloMultiStoreService or ApplyStoreScope unconditionally instead.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "IStoreContext.IsMultiStoreActive is an HTTP middleware hint that defaults to false in background jobs, webhooks, and programmatic scopes. Never use it to bypass tenant isolation.");

    public static readonly DiagnosticDescriptor RequireWriteScopeForEfCoreMutations = new(
        id: DiagnosticIds.RequireWriteScopeForEfCoreMutations,
        title: "Use ExecuteWriteWithContextAsync for EFCoreScope mutations",
        messageFormat: "EFCoreScope mutation in '{0}' uses ExecuteWithContextAsync without SQLite write promotion. Use ExecuteWriteWithContextAsync() so SQLite deferred transactions cannot hit 30s SQLITE_BUSY_SNAPSHOT lock timeouts.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Umbraco wraps SQLite connections with BEGIN DEFERRED. Mutating inside ExecuteWithContextAsync without promoting the transaction before the first SELECT causes 30-second SQLITE_BUSY_SNAPSHOT lock timeouts under WAL concurrency.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor RequireGlobalResourceAuthOnGlobalMutations = new(
        id: DiagnosticIds.RequireGlobalResourceAuthOnGlobalMutations,
        title: "Global resource mutations must verify GlobalResourceAuthorizationHelper",
        messageFormat: "Mutating backoffice action '{0}' on '{1}' changes {2}, which every store shares, without asking GlobalResourceAuthorizationHelper (CanMutateGlobalResourceAsync / IsAdministrator / RequiresGlobal*Authorization)",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Backoffice endpoints mutating global cross-store resources (providers, tax groups, filters, search providers, upgrades) must enforce GlobalResourceAuthorizationHelper checks so store-restricted users cannot mutate shared configuration.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor RequireSafeSocketsHttpHandlerProperties = new(
        id: DiagnosticIds.RequireSafeSocketsHttpHandlerProperties,
        title: "SocketsHttpHandler must explicitly configure pooling, proxy bypass, and redirect handling",
        messageFormat: "Direct 'new SocketsHttpHandler' in '{0}' is missing required hardening property '{1}'. Set PooledConnectionLifetime, UseProxy = false, and AllowAutoRedirect = false (or use UrlSecurityValidator.CreateSafeSocketsHttpHandler).",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Unconfigured SocketsHttpHandler instances inherit default system proxies (bypassing ConnectCallback SSRF validation), follow redirects across trust boundaries, or hold stale pooled DNS connections.");

    public static readonly DiagnosticDescriptor RequireConcurrencyTokenAutoRotation = new(
        id: DiagnosticIds.RequireConcurrencyTokenAutoRotation,
        title: "Entities with IsConcurrencyToken must auto-rotate in MerchelloDbContext.UpdateConcurrencyTokens",
        messageFormat: "Entity '{0}' configures IsConcurrencyToken() in '{1}' but is not handled in MerchelloDbContext.UpdateConcurrencyTokens()",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Every EF Core entity declaring IsConcurrencyToken() must have its token automatically rotated in MerchelloDbContext.UpdateConcurrencyTokens() on Added/Modified saves so optimistic concurrency works reliably on both SQLite and SQL Server.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor NoFailOpenControllerSecurityGuard = new(
        id: DiagnosticIds.NoFailOpenControllerSecurityGuard,
        title: "Security guards in controllers and services must fail closed when dependencies are null",
        messageFormat: "Security guard in '{0}' skips rejection when '{1}' is null (fail-open). Fail closed when security, RBAC, store-scope, CSRF, or host-environment dependencies are unavailable.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Checking 'if (securityService != null && !securityService.IsAllowed()) return Forbid();' silently bypasses authorization if the dependency is omitted or null. Always fail closed with 'if (securityService == null || !...)'.");

    public static readonly DiagnosticDescriptor RequireStorefrontCsrfOnMutatingAction = new(
        id: DiagnosticIds.RequireStorefrontCsrfOnMutatingAction,
        title: "Mutating storefront actions must enforce CSRF validation",
        messageFormat: "Mutating storefront action '{0}' does not invoke StorefrontCsrfValidator.ValidateAsync or antiforgery validation",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Cookie-authenticated and simple-POST-eligible storefront mutation actions must enforce StorefrontCsrfValidator.ValidateAsync or ASP.NET Core antiforgery validation.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor RequireProvidersManageOnProviderTestEndpoints = new(
        id: DiagnosticIds.RequireProvidersManageOnProviderTestEndpoints,
        title: "Provider and protocol test endpoints must require ProvidersManage policy",
        messageFormat: "Test endpoint '{0}' (route '{1}') must declare [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "All backoffice provider and UCP test endpoints (including GET routes under '/test/' or '-test/') must require the ProvidersManage policy rather than read-only or OR-composed settings policies.");

    public static readonly DiagnosticDescriptor NoOptionsFallbackForStoreSettings = new(
        id: DiagnosticIds.NoOptionsFallbackForStoreSettings,
        title: "A failed store settings read must not be replaced by settings from appsettings",
        messageFormat: "'{0}' {1}. Let the error through; the settings service already uses the last settings that could be read.",
        category: CategoryArchitecture,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The merchant's settings live in the database. Going on with appsettings after a failed read can charge the wrong currency or tax. Call GetRuntimeSettingsAsync without catching its error, or GetCachedOrReadRuntimeSettings in code that cannot be async.");
}
