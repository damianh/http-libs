// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

var builder = DistributedApplication.CreateBuilder(args);

var proxyPassword = builder.AddParameter("proxy-password", secret: true);

var internalApi = builder.AddDotnetProject("internal-api", @"..\SsrfProtection.InternalApi\SsrfProtection.InternalApi.csproj")
    .WithHttpEndpoint(port: 5101, name: "http", isProxied: false)
    .WithHttpHealthCheck("/healthz", endpointName: "http");

var proxy = builder.AddDotnetProject("proxy", @"..\SsrfProtection.Proxy\SsrfProtection.Proxy.csproj")
    .WithHttpEndpoint(port: 8080, name: "proxy", isProxied: false)
    .WithEnvironment("Proxy__Port", "8080")
    .WithEnvironment("Proxy__Password", proxyPassword)
    .WithHttpHealthCheck("/healthz", endpointName: "proxy");

builder.AddDotnetProject("app", @"..\SsrfProtection.App\SsrfProtection.App.csproj")
    .WithHttpEndpoint(port: 5100, name: "http", isProxied: false)
    .WithReference(proxy.GetEndpoint("proxy"))
    .WaitFor(proxy)
    .WaitFor(internalApi)
    .WithEnvironment("Proxy__Url", proxy.GetEndpoint("proxy"))
    .WithEnvironment("Proxy__Password", proxyPassword)
    .WithHttpHealthCheck("/healthz", endpointName: "http");

builder.Build().Run();
