// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Security.Cryptography;
using System.Text;
using DamianH.Http.ForwardProxy;
using DamianH.Http.ForwardProxy.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SsrfProtection.Proxy;
using SsrfProtection.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var port = builder.Configuration.GetValue("Proxy:Port", 8080);

builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(port, listen =>
{
    listen.Protocols = HttpProtocols.Http1;
    listen.UseForwardProxy();
}));

// Demo credentials only. Load per-tenant credentials or tokens from a secret store in production.
var proxyPasswordBytes = Encoding.UTF8.GetBytes(builder.Configuration["Proxy:Password"] ?? "change-me");
var allowlistStore = new TenantAllowlistStore(builder.Configuration);

builder.Services.AddSingleton<ITenantAllowlistStore>(allowlistStore);
builder.Services.AddSingleton<IForwardProxyDestinationFilter, TenantDestinationFilter>();

builder.Services
    .AddAuthentication()
    .AddProxyBasic(options =>
    {
        options.Realm = "ssrf-egress-proxy";
        options.ValidateCredentials = (_, user, password) =>
        {
            var tenantExists = allowlistStore.HasTenant(user);
            var passwordMatches = CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(password),
                proxyPasswordBytes);

            // Non-short-circuiting & so the password comparison always runs.
            return ValueTask.FromResult(tenantExists & passwordMatches);
        };
    });

var proxyPolicy = new AuthorizationPolicyBuilder(ProxyBasicDefaults.AuthenticationScheme)
    .RequireAuthenticatedUser()
    .Build();

builder.Services.AddForwardProxy(options =>
{
    options.ProxyName = "ssrf-egress-proxy";
    options.AuthorizationPolicy = proxyPolicy;

    // Secure SSRF defaults (shown explicitly for clarity):
    // - BlockNonPublicAddresses = true  (blocks loopback, RFC 1918, cloud metadata 169.254.169.254 / fd00:ec2::254 after DNS)
    // - AllowedHttpPorts = { 80 }       (blocks internal services on non-standard ports)
    // - AllowedConnectPorts = { 443 }   (blocks tunnelling to SSH, databases, etc.)
    // - AddProxyStatusHeader = true     (returns RFC 9209 Proxy-Status error codes to callers)
});

var app = builder.Build();

app.UseForwardProxy();
app.MapGet("/tenants", (ITenantAllowlistStore store) => Results.Json(store.GetAll()));
app.MapDefaultHealthChecks();

app.Run();
