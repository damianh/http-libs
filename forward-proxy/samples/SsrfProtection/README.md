# SSRF-safe outbound egress with Forward Proxy

This sample demonstrates routing untrusted outbound HTTP requests (webhooks, URL previews, user-supplied callbacks) through a dedicated `DamianH.Http.ForwardProxy` egress proxy to prevent Server-Side Request Forgery (SSRF).

## Architecture

- **`SsrfProtection.App`** (`localhost:5100`) — accepts a user-supplied URL (`GET /fetch?url=...&tenant=...`) and fetches it using an `HttpClient` forced through the egress proxy via a custom `IWebProxy` whose `IsBypassed` always returns `false` (`AlwaysProxy`). Parses RFC 9209 `Proxy-Status` headers as unverified diagnostic metadata with `DamianH.Http.StructuredFieldValues` and reports `CONNECT` tunnel rejections cleanly.
- **`SsrfProtection.Proxy`** (`localhost:8080`) — `DamianH.Http.ForwardProxy` with secure-by-default SSRF rules (`BlockNonPublicAddresses = true`, ports `80` and `443` only), per-tenant `ProxyBasic` authentication, and a dynamic per-tenant host allowlist implemented with `IForwardProxyDestinationFilter`.
- **`SsrfProtection.InternalApi`** (`localhost:5101`) — simulates an internal corporate API and cloud instance metadata endpoint that is reachable directly from the host, proving the egress proxy blocks access to it.
- **`SsrfProtection.AppHost`** — Aspire 17 host wiring all three processes together with OpenTelemetry metrics (`DamianH.Http.ForwardProxy`) and traces in the Aspire dashboard.

> **Sample only:** Credentials and allowlists are in-memory demo defaults. Load credentials and tenant policies from your secret store and data store, and terminate TLS on the proxy listener when traffic crosses untrusted networks.

## Key .NET SSRF details shown

1. **Never bypass loopback (`IWebProxy.IsBypassed => false`):** `System.Net.WebProxy` bypasses loopback addresses (`127.0.0.1`, `localhost`, `[::1]`) even when `BypassProxyOnLocal = false`, letting loopback and redirect-to-loopback targets reach internal host services directly. Use a custom `IWebProxy` (like `AlwaysProxy`) whose `IsBypassed` always returns `false` and whose `GetProxy` always returns the egress proxy URI.
2. **Post-DNS IP blocking:** `DamianH.Http.ForwardProxy` resolves DNS, validates every resolved IP against `BlockNonPublicAddresses` (blocking loopback, RFC 1918 private ranges, and cloud metadata endpoints `169.254.169.254` / `fd00:ec2::254`), and connects directly to that validated IP to prevent DNS rebinding.
3. **`http://` vs. `https://` `CONNECT` error visibility:** For plain `http://` requests, `HttpClient` receives the proxy's `403` response and RFC 9209 `Proxy-Status` header directly, which `ProxyStatusParser` parses via `StructuredFieldParser.ParseList`. Because origin `Proxy-Status` headers are forwarded unchanged, treat parsed `Proxy-Status` values as unverified diagnostic metadata unless the proxy strips origin headers. For `https://` requests, `SocketsHttpHandler` throws `HttpRequestException` with `HttpRequestError.ProxyTunnelError` and does not surface `CONNECT` response headers — check the proxy's logs and metrics for the exact reason.
4. **Redirect-based SSRF:** Because `HttpClient` follows `3xx` redirects through the same proxy, a redirect from an allowed public origin to an internal or cloud-metadata address is blocked automatically on the redirect hop.

## Run with Aspire

The sample requires the .NET 11 SDK and Aspire 17. Install the [Aspire CLI](https://aspire.dev/get-started/install-cli/), or let `dotnet run` resolve the matching CLI through `dnx`.

```shell
dotnet run --project forward-proxy/samples/SsrfProtection/SsrfProtection.AppHost
```

Enter a demo password when prompted for `proxy-password` (for example `change-me`). The Aspire dashboard shows HTTP traces and `DamianH.Http.ForwardProxy` metrics (`forward_proxy.requests` tagged with `allowed` and `denied`).

## Run the apps standalone

Terminal 1 — simulated internal service:

```shell
ASPNETCORE_URLS=http://localhost:5101 \
dotnet run --project forward-proxy/samples/SsrfProtection/SsrfProtection.InternalApi
```

Terminal 2 — SSRF-hardened egress proxy:

```shell
Proxy__Port=8080 \
Proxy__Password=change-me \
dotnet run --project forward-proxy/samples/SsrfProtection/SsrfProtection.Proxy
```

Terminal 3 — caller app:

```shell
ASPNETCORE_URLS=http://localhost:5100 \
Proxy__Url=http://localhost:8080 \
Proxy__Password=change-me \
dotnet run --project forward-proxy/samples/SsrfProtection/SsrfProtection.App
```

## Walkthrough

### 1. Confirm the internal service is reachable directly on the host

```shell
curl http://localhost:5101/secrets
```

Returns `200 OK` with simulated internal data.

### 2. Blocked by port policy (`http_request_denied`)

```shell
curl -i "http://localhost:5100/fetch?url=http://127.0.0.1:5101/secrets"
```

Returns `403 Forbidden` with parsed `Proxy-Status` `error: "http_request_denied"` (`proxyStatusVerified: false`) because port `5101` is not in `AllowedHttpPorts` (`{ 80 }`).

### 3. Blocked by cloud metadata IP rule (`destination_ip_prohibited`)

```shell
curl -i "http://localhost:5100/fetch?url=http://169.254.169.254/latest/meta-data/"
```

Returns `403 Forbidden` with `Proxy-Status` `error: "destination_ip_prohibited"` before any network connection is attempted.

### 4. Blocked after DNS resolution (`destination_ip_prohibited`)

Using `tenant-open` (whose host filter is `*`, representing an arbitrary webhook or URL-preview caller):

```shell
curl -i "http://localhost:5100/fetch?tenant=tenant-open&url=http://localhost/"
```

Even though `localhost` passes the host allowlist, `AlwaysProxy` (`IsBypassed => false`) sends it to the proxy, which resolves `localhost` to loopback (`127.0.0.1` / `::1`) and rejects it with `403 Forbidden` and `Proxy-Status` `error: "destination_ip_prohibited"`.

### 5. Per-tenant dynamic allowlist (`IForwardProxyDestinationFilter`)

Inspect configured demo tenants (`tenant-a` allows `example.com` and `httpbin.org`; `tenant-b` allows `api.github.com` and `*.github.com`; `tenant-open` allows `*`):

```shell
curl http://localhost:8080/tenants
```

Allowed for `tenant-a`, denied for `tenant-b`:

```shell
curl "http://localhost:5100/fetch?tenant=tenant-a&url=http://example.com/"
curl -i "http://localhost:5100/fetch?tenant=tenant-b&url=http://example.com/"
```

Allowed for `tenant-b` (HTTPS `CONNECT`), denied for `tenant-a`:

```shell
curl "http://localhost:5100/fetch?tenant=tenant-b&url=https://api.github.com/"
curl -i "http://localhost:5100/fetch?tenant=tenant-a&url=https://api.github.com/"
```

### 6. Redirect-based SSRF blocked automatically

`tenant-a` is allowed to reach `httpbin.org`, which responds with a `302` redirect to the AWS metadata IP. `HttpClient` follows the redirect through the proxy, and the proxy blocks the second hop:

```shell
curl -i "http://localhost:5100/fetch?tenant=tenant-a&url=http://httpbin.org/redirect-to?url=http://169.254.169.254/latest/meta-data/"
```

Returns `403 Forbidden` with parsed `Proxy-Status` `error: "destination_ip_prohibited"` (`proxyStatusVerified: false`).

## Further reading

- [Destination policy](https://damianh.github.io/http-libs/docs/forward-proxy/destination-policy/)
- [Deployment safety](https://damianh.github.io/http-libs/docs/forward-proxy/deployment-safety/)
- [Errors and diagnostics](https://damianh.github.io/http-libs/docs/forward-proxy/diagnostics/)
