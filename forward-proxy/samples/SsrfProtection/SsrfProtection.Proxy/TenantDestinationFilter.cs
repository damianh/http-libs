// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Frozen;
using DamianH.Http.ForwardProxy;

namespace SsrfProtection.Proxy;

public interface ITenantAllowlistStore
{
    bool HasTenant(string tenant);

    IReadOnlyList<string> GetAllowedHosts(string tenant);

    IReadOnlyDictionary<string, IReadOnlyList<string>> GetAll();
}

/// <summary>
/// In-memory per-tenant allowlist seeded from configuration (or sample defaults).
/// Replace with a database or distributed cache in production.
/// </summary>
public sealed class TenantAllowlistStore : ITenantAllowlistStore
{
    private readonly FrozenDictionary<string, string[]> _allowlists;

    public TenantAllowlistStore(IConfiguration configuration)
    {
        var configured = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var section = configuration.GetSection("Tenants");
        foreach (var child in section.GetChildren())
        {
            var hosts = child.GetSection("AllowedHosts").Get<string[]>();
            if (hosts is { Length: > 0 })
            {
                configured[child.Key] = NormalizePatterns(hosts);
            }
        }

        if (configured.Count == 0)
        {
            configured["tenant-a"] = NormalizePatterns(["example.com", "httpbin.org"]);
            configured["tenant-b"] = NormalizePatterns(["api.github.com", "*.github.com"]);
            configured["tenant-open"] = NormalizePatterns(["*"]);
        }

        _allowlists = configured.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public bool HasTenant(string tenant) => _allowlists.ContainsKey(tenant);

    public IReadOnlyList<string> GetAllowedHosts(string tenant) =>
        _allowlists.TryGetValue(tenant, out var hosts) ? hosts : [];

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetAll() =>
        _allowlists.ToDictionary(
            static kvp => kvp.Key,
            static kvp => (IReadOnlyList<string>)kvp.Value,
            StringComparer.OrdinalIgnoreCase);

    private static string[] NormalizePatterns(IEnumerable<string> patterns) =>
        [.. patterns
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim().TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// Enforces per-tenant destination host allowlists after proxy authentication and built-in port rules.
/// Non-public IP blocking still runs separately after DNS resolution, immediately before connecting.
/// </summary>
public sealed class TenantDestinationFilter(
    ITenantAllowlistStore store,
    ILogger<TenantDestinationFilter> logger) : IForwardProxyDestinationFilter
{
    public ValueTask<bool> IsAllowedAsync(
        HttpContext context,
        ForwardProxyDestination destination,
        CancellationToken cancellationToken)
    {
        var tenant = context.User.Identity?.Name;
        if (string.IsNullOrEmpty(tenant))
        {
            return ValueTask.FromResult(false);
        }

        var patterns = store.GetAllowedHosts(tenant);
        var allowed = patterns.Any(pattern => MatchesPattern(destination.Host, pattern));

        if (!allowed)
        {
            logger.LogInformation(
                "Tenant {Tenant} denied access to {Host}:{Port} ({Kind}); not in tenant allowlist.",
                tenant,
                destination.Host,
                destination.Port,
                destination.Kind);
        }

        return ValueTask.FromResult(allowed);
    }

    private static bool MatchesPattern(string host, string pattern)
    {
        if (pattern == "*")
        {
            return true;
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern.AsSpan(1); // includes leading '.'
            return host.Length > suffix.Length
                && host.AsSpan().EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
    }
}
