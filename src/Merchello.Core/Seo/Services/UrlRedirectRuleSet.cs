using Merchello.Core.Seo.Models;

namespace Merchello.Core.Seo.Services;

/// <summary>
/// The redirects of one store slot in memory, kept up to date row by row while a CSV file is imported.
/// </summary>
internal sealed class UrlRedirectRuleSet
{
    private readonly Dictionary<(string CultureKey, string SourcePath), UrlRedirect> _redirects = [];
    private readonly Dictionary<string, HashSet<(string CultureKey, string SourcePath)>> _keysByTarget = new(StringComparer.Ordinal);

    public UrlRedirectRuleSet(IEnumerable<UrlRedirect> redirects, Func<UrlRedirect, bool> isRule)
    {
        // A redirect of the store itself wins over a legacy one without a store
        foreach (var redirect in redirects.OrderBy(r => r.StoreId.HasValue ? 1 : 0))
        {
            _redirects[(redirect.CultureKey, redirect.SourcePath)] = redirect;
        }

        foreach (var redirect in _redirects.Values.Where(isRule))
        {
            AddRule(redirect);
        }
    }

    /// <summary>Target path per culture and source path.</summary>
    public Dictionary<(string CultureKey, string SourcePath), string> Targets { get; } = [];

    /// <summary>Every culture that has, or had, a rule.</summary>
    public HashSet<string> CultureKeys { get; } = new(StringComparer.Ordinal);

    public UrlRedirect? Find(string cultureKey, string sourcePath) =>
        _redirects.GetValueOrDefault((cultureKey, sourcePath));

    public List<UrlRedirect> FindByTarget(string targetPath) =>
        _keysByTarget.TryGetValue(targetPath, out var keys) ? [.. keys.Select(key => _redirects[key])] : [];

    /// <summary>
    /// Adds a redirect, or takes over the changed target of one that is in the set.
    /// </summary>
    public void Set(UrlRedirect redirect)
    {
        RemoveRule((redirect.CultureKey, redirect.SourcePath));
        _redirects[(redirect.CultureKey, redirect.SourcePath)] = redirect;
        AddRule(redirect);
    }

    public void Remove(UrlRedirect redirect)
    {
        var key = (redirect.CultureKey, redirect.SourcePath);
        RemoveRule(key);
        _redirects.Remove(key);
    }

    private void AddRule(UrlRedirect redirect)
    {
        var key = (redirect.CultureKey, redirect.SourcePath);
        Targets[key] = redirect.TargetPath;
        CultureKeys.Add(redirect.CultureKey);
        if (!_keysByTarget.TryGetValue(redirect.TargetPath, out var keys))
        {
            _keysByTarget[redirect.TargetPath] = keys = [];
        }

        keys.Add(key);
    }

    private void RemoveRule((string CultureKey, string SourcePath) key)
    {
        if (Targets.Remove(key, out var target))
        {
            _keysByTarget[target].Remove(key);
        }
    }
}
