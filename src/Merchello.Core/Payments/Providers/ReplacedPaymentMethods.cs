using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers;

/// <summary>
/// Carries the merchant's settings of methods that no longer exist over to the method that replaced them
/// (<see cref="PaymentMethodDefinition.ReplacesAliases"/>), so that an upgrade never takes a payment option out of checkout.
/// </summary>
internal static class ReplacedPaymentMethods
{
    /// <summary>
    /// The settings as they count now, without the entries of replaced methods. If the merchant did not offer the
    /// remaining method but did offer a replaced one, it takes over all settings of the first of those in the merchant's
    /// own order. Otherwise only its own settings count.
    /// </summary>
    internal static List<PaymentMethodSetting> Fold(List<PaymentMethodSetting> settings, IEnumerable<PaymentMethodDefinition> definitions)
    {
        foreach (var definition in definitions.Where(d => d.ReplacesAliases.Count > 0))
        {
            var replaced = settings
                .Where(s => definition.ReplacesAliases.Contains(s.MethodAlias, StringComparer.OrdinalIgnoreCase))
                .OrderBy(s => s.SortOrder)
                .ToList();
            settings = settings.Except(replaced).ToList();

            var own = settings.FirstOrDefault(s => string.Equals(s.MethodAlias, definition.Alias, StringComparison.OrdinalIgnoreCase));
            var isOffered = own == null || (own.IsEnabled && (own.ShowInCheckout ?? definition.ShowInCheckoutByDefault));
            if (!isOffered && replaced.FirstOrDefault(s => s is { IsEnabled: true, ShowInCheckout: true }) is { } offered)
            {
                settings.Remove(own!);
                offered.Id = own!.Id;
                offered.MethodAlias = definition.Alias;
                settings.Add(offered);
            }
        }

        return settings;
    }

    /// <summary>
    /// Changes a setting that was loaded, not the stored one.
    /// </summary>
    internal static void Apply(PaymentProviderSetting? setting, IEnumerable<PaymentMethodDefinition> definitions)
    {
        var replacing = definitions.Where(d => d.ReplacesAliases.Count > 0).ToList();
        if (setting != null && replacing.Count > 0)
        {
            setting.SetMethodSettings(Fold(setting.MethodSettings, replacing));
        }
    }
}
