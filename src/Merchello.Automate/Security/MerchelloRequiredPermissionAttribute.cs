namespace Merchello.Automate.Security;

/// <summary>
/// Declares the Merchello granular permission verb(s) (<see cref="Merchello.Core.Authorization.MerchelloPermissions"/>)
/// and optional financial-mutation opt-in required for a Merchello Umbraco Automate trigger or action.
/// Enforced at runtime by <see cref="MerchelloAutomateAuthorizationMiddleware"/> and
/// <see cref="MerchelloTriggerDispatchAuthorizer"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class MerchelloRequiredPermissionAttribute : Attribute
{
    public MerchelloRequiredPermissionAttribute(params string[] permissions)
    {
        Permissions = permissions ?? [];
    }

    /// <summary>
    /// All listed <c>Merchello.*</c> permission verbs are required on the Workspace's Service Account.
    /// Leave empty only for dynamic dispatch actions (such as <c>InvokeMerchelloAction</c>) that enforce
    /// the target action's own permission at runtime.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; }

    /// <summary>
    /// When <see langword="true"/>, the host must also explicitly enable
    /// <c>Merchello:Automate:AllowFinancialMutations</c> in configuration before the action may execute.
    /// </summary>
    public bool RequiresFinancialMutation { get; set; }
}
