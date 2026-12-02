// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using SsrfProtection.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var app = builder.Build();

app.MapGet("/secrets", () => Results.Json(new
{
    service = "internal-api",
    warning = "Internal service data — reachable directly on the host, must be blocked by the egress proxy.",
    databaseConnection = "Server=internal-db.corp.local;Database=billing;User Id=demo;Password=not-a-real-secret",
}));

app.MapGet("/latest/meta-data/iam/security-credentials", () => Results.Json(new
{
    service = "simulated-instance-metadata",
    warning = "Simulated cloud metadata endpoint — must never be reachable through the egress proxy.",
    role = "demo-workload-role",
    accessKeyId = "DEMO_ACCESS_KEY_NOT_REAL",
}));

app.MapDefaultHealthChecks();
app.Run();
