// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Collections.Concurrent;
using System.Net;
using SsrfProtection.App;
using SsrfProtection.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var proxyUrl = builder.Configuration["Proxy:Url"] ?? "http://localhost:8080";
var proxyPassword = builder.Configuration["Proxy:Password"] ?? "change-me";
var proxyUri = new Uri(proxyUrl, UriKind.Absolute);

builder.Services.AddSingleton(new TenantHttpClientFactory(proxyUri, proxyPassword));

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

    var client = clientFactory.GetClient(effectiveTenant);

    try
    {
        using var response = await client.GetAsync(targetUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (ProxyStatusParser.TryParse(response.Headers, out var proxyStatus) && proxyStatus.Error is not null)
        {
            logger.LogWarning(
                "Egress proxy {Proxy} blocked {Url} for {Tenant} with {StatusCode} ({ProxyError})",
                proxyStatus.Proxy,
                targetUri,
                effectiveTenant,
                (int)response.StatusCode,
                proxyStatus.Error);

            return Results.Json(
                new
                {
                    tenant = effectiveTenant,
                    url = targetUri.AbsoluteUri,
                    blockedByProxy = true,
                    statusCode = (int)response.StatusCode,
                    proxyStatus,
                },
                statusCode: (int)response.StatusCode);
        }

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

        var preview = await ReadBodyPreviewAsync(response.Content, maxBytes: 2048, cancellationToken);

        return Results.Json(new
        {
            tenant = effectiveTenant,
            url = targetUri.AbsoluteUri,
            finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri,
            blockedByProxy = false,
            statusCode = (int)response.StatusCode,
            contentType = response.Content.Headers.ContentType?.ToString(),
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
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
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

sealed class TenantHttpClientFactory(Uri proxyUri, string proxyPassword) : IDisposable
{
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public HttpClient GetClient(string tenant) =>
        _clients.GetOrAdd(tenant, CreateClient);

    private HttpClient CreateClient(string tenant)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUri)
            {
                // Critical for SSRF protection: WebProxy bypasses localhost/loopback addresses
                // when BypassProxyOnLocal is true. Keep it false so local targets still go
                // through the egress proxy and are blocked by its destination policy.
                BypassProxyOnLocal = false,
                Credentials = new NetworkCredential(tenant, proxyPassword),
            },
            // Redirects still traverse the same proxy, so a 302 from an allowed origin
            // to an internal/metadata address is blocked on the redirect hop.
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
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
