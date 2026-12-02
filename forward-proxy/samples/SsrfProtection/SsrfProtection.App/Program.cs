// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using SsrfProtection.App;
using SsrfProtection.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var proxyUrl = builder.Configuration["Proxy:Url"] ?? "http://localhost:8080";
var proxyPassword = builder.Configuration["Proxy:Password"] ?? "change-me";
var proxyUri = new Uri(proxyUrl, UriKind.Absolute);
var tenantsSection = builder.Configuration.GetSection("Tenants");
var allowedTenants = tenantsSection.Exists()
    ? tenantsSection.Get<string[]>() ?? []
    : ["tenant-a", "tenant-b", "tenant-open"];

var fetchTimeout = TimeSpan.FromSeconds(15);

builder.Services.AddSingleton(new TenantHttpClientFactory(proxyUri, proxyPassword, allowedTenants));

var app = builder.Build();

app.MapGet("/fetch", async (
    string? url,
    string? tenant,
    TenantHttpClientFactory clientFactory,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var effectiveTenant = string.IsNullOrWhiteSpace(tenant) ? "tenant-a" : tenant.Trim();

    if (string.IsNullOrWhiteSpace(url)
        || !Uri.TryCreate(url, UriKind.Absolute, out var targetUri)
        || (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
    {
        return Results.BadRequest(new
        {
            error = "Provide an absolute http:// or https:// URL via the 'url' query parameter.",
        });
    }

    if (!clientFactory.TryGetClient(effectiveTenant, out var client))
    {
        return Results.BadRequest(new
        {
            error = $"Unknown tenant '{effectiveTenant}'.",
            allowedTenants = clientFactory.AllowedTenants,
        });
    }

    // One deadline governs both receiving headers and reading the preview body, because
    // HttpClient.Timeout stops once ResponseHeadersRead completes.
    using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadlineCts.CancelAfter(fetchTimeout);

    try
    {
        using var response = await client.GetAsync(
            targetUri,
            HttpCompletionOption.ResponseHeadersRead,
            deadlineCts.Token);

        // Proxy-Status is forwarded unchanged from origins on http:// responses, so treat it
        // as unverified diagnostic metadata unless the proxy establishes its provenance.
        ProxyStatusParser.TryParse(response.Headers, out var proxyStatus);

        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            return Results.Json(
                new
                {
                    tenant = effectiveTenant,
                    url = targetUri.AbsoluteUri,
                    blockedByProxy = true,
                    statusCode = (int)response.StatusCode,
                    reason = "Egress proxy rejected tenant credentials (407 Proxy Authentication Required).",
                },
                statusCode: (int)response.StatusCode);
        }

        if (!response.IsSuccessStatusCode && proxyStatus?.Error is not null)
        {
            logger.LogInformation(
                "Response {StatusCode} for {Url} (tenant {Tenant}) included unverified Proxy-Status {Proxy} ({ProxyError})",
                (int)response.StatusCode,
                targetUri,
                effectiveTenant,
                proxyStatus.Proxy,
                proxyStatus.Error);

            return Results.Json(
                new
                {
                    tenant = effectiveTenant,
                    url = targetUri.AbsoluteUri,
                    statusCode = (int)response.StatusCode,
                    proxyStatusVerified = false,
                    proxyStatus,
                },
                statusCode: (int)response.StatusCode);
        }

        var preview = await ReadBodyPreviewAsync(response.Content, maxBytes: 2048, deadlineCts.Token);

        return Results.Json(new
        {
            tenant = effectiveTenant,
            url = targetUri.AbsoluteUri,
            finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri,
            blockedByProxy = false,
            statusCode = (int)response.StatusCode,
            contentType = response.Content.Headers.ContentType?.ToString(),
            proxyStatusVerified = false,
            proxyStatus,
            bodyPreview = preview,
        });
    }
    catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ProxyTunnelError)
    {
        var statusCode = (int)(ex.StatusCode ?? HttpStatusCode.BadGateway);
        logger.LogWarning(
            ex,
            "Egress proxy rejected HTTPS CONNECT tunnel to {Url} for {Tenant} ({StatusCode})",
            targetUri,
            effectiveTenant,
            statusCode);

        return Results.Json(
            new
            {
                tenant = effectiveTenant,
                url = targetUri.AbsoluteUri,
                blockedByProxy = true,
                statusCode,
                reason = "HTTPS CONNECT tunnel rejected by egress proxy. SocketsHttpHandler does not surface CONNECT Proxy-Status headers; inspect proxy logs or metrics for the exact error.",
                detail = ex.Message,
            },
            statusCode: statusCode);
    }
    catch (HttpRequestException ex)
    {
        return Results.Json(
            new
            {
                tenant = effectiveTenant,
                url = targetUri.AbsoluteUri,
                blockedByProxy = false,
                statusCode = (int)(ex.StatusCode ?? HttpStatusCode.BadGateway),
                reason = ex.HttpRequestError.ToString(),
                detail = ex.Message,
            },
            statusCode: StatusCodes.Status502BadGateway);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(
            new
            {
                tenant = effectiveTenant,
                url = targetUri.AbsoluteUri,
                blockedByProxy = false,
                statusCode = StatusCodes.Status504GatewayTimeout,
                reason = "Request timed out.",
            },
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
});

app.MapDefaultHealthChecks();
app.Run();

static async Task<string> ReadBodyPreviewAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
{
    await using var stream = await content.ReadAsStreamAsync(cancellationToken);
    var buffer = new byte[maxBytes];
    var totalRead = 0;

    while (totalRead < buffer.Length)
    {
        var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
        if (read == 0)
        {
            break;
        }

        totalRead += read;
    }

    var text = System.Text.Encoding.UTF8.GetString(buffer, 0, totalRead);
    return totalRead == maxBytes ? text + "..." : text;
}

/// <summary>
/// An <see cref="IWebProxy"/> that never bypasses any destination, including loopback addresses.
/// <see cref="WebProxy"/> bypasses loopback even when <see cref="WebProxy.BypassProxyOnLocal"/> is <see langword="false"/>.
/// </summary>
sealed class AlwaysProxy(Uri proxyUri, ICredentials? credentials = null) : IWebProxy
{
    public ICredentials? Credentials { get; set; } = credentials;

    public Uri GetProxy(Uri destination) => proxyUri;

    public bool IsBypassed(Uri host) => false;
}

sealed class TenantHttpClientFactory : IDisposable
{
    private readonly Uri _proxyUri;
    private readonly string _proxyPassword;
    private readonly FrozenSet<string> _allowedTenants;
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public TenantHttpClientFactory(Uri proxyUri, string proxyPassword, IEnumerable<string> allowedTenants)
    {
        _proxyUri = proxyUri;
        _proxyPassword = proxyPassword;
        _allowedTenants = allowedTenants
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim())
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<string> AllowedTenants => _allowedTenants;

    public bool TryGetClient(string tenant, [NotNullWhen(true)] out HttpClient? client)
    {
        if (!_allowedTenants.Contains(tenant))
        {
            client = null;
            return false;
        }

        client = _clients.GetOrAdd(tenant, CreateClient);
        return true;
    }

    private HttpClient CreateClient(string tenant)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            // Stateless untrusted fetches must not persist or replay origin cookies across callers.
            UseCookies = false,
            // Critical for SSRF protection: WebProxy bypasses loopback addresses even when
            // BypassProxyOnLocal is false. AlwaysProxy ensures every target (including
            // loopback and redirect destinations) traverses the egress proxy.
            Proxy = new AlwaysProxy(_proxyUri, new NetworkCredential(tenant, _proxyPassword)),
            // Redirects still traverse the same proxy, so a 302 from an allowed origin
            // to an internal/metadata address is blocked on the redirect hop.
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            // Governed by the linked per-request deadline CancellationTokenSource so headers
            // and body reads share a single overall timeout.
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SsrfProtectionSample/1.0");
        return client;
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }
}
