---
title: HTTP cache framework compatibility
sidebarLabel: Framework compatibility
description: Supported package assets, older-target header behavior, dependency support warnings, and compatibility validation.
order: 9
section: HTTP hybrid caching
topics:
  - .NET Standard
  - .NET Framework
---

# HTTP cache framework compatibility

All six HTTP cache packages ship `net10.0`, `net11.0`, `netstandard2.0`, and `net472` assets:
the handler, ContentStore contracts, and the Azure Blob, S3, Google Cloud Storage,
and filesystem adapters. The .NET Standard build is a library asset, not an
executable runtime. The samples and benchmarks are .NET 11 applications; the YARP
conformance front-end runs on .NET 10 or .NET 11 (see below). The separate
[FileDistributedCache](/docs/file-distributed-cache/overview/) product is not
part of this target expansion.

NuGet restores target-appropriate dependencies, including support packages for
async interfaces, `TimeProvider`, memory, and diagnostics where required.
.NET Framework applications should enable automatic binding redirect generation.
Cloud adapters retain their existing SDK versions; check the SDK vendors'
support policies as well as the library target.

**Upstream dependency:** `Microsoft.Extensions.Caching.Hybrid` 10.11.1
contains .NET Standard 2.0 and .NET Framework 4.6.2 assemblies. Unlike 10.8.0,
it no longer includes `buildTransitive` targets that warn that `net472` is
unsupported and untested. Downstream compatibility coverage does not change
Microsoft's support commitment. The ContentStore contracts themselves do not
depend on HybridCache.

Use the [runtime-specific handler setup](/docs/hybrid-cache-handler/pipeline/):
`SocketsHttpHandler` on .NET 10, or `HttpClientHandler` with GZip/Deflate
decompression on Framework. Modern pooling options and `DecompressionMethods.All`
are not available on Framework. Returned content-store streams can be disposed
with `using` on all targets; for async disposal on older targets, cast to
`IAsyncDisposable`.

## Header representation

- `net10.0` and `net11.0` retain the `HttpHeaders.NonValidated` snapshot path.
- `netstandard2.0` and `net472` use supported public header enumeration,
  preserving the values and value boundaries it exposes. No reflection,
  private runtime fields, serialized-header reparsing, or comma-joining
  workaround is used.
- Older-target builds can normalize casing, whitespace, dates, ETags, and
  parsed value grouping, including duplicate parsed directives. Exact original
  header representation is not guaranteed. The `netstandard2.0` build uses this
  path **even when loaded on .NET 10**.
- Standards-compliant freshness, privacy/no-store protection, validators, Vary,
  invalidation, and streaming publication rules are intended to match.
  Malformed headers may be rejected more conservatively. For example,
  Framework does not normalize an `Expires` date ending in `UTC` to the
  required `GMT`, so the strict date parser rejects it. Without another
  freshness rule, a future malformed date does not make a response fresh.

For older-target disk-spooling platform requirements and Windows parent ACL
responsibilities, see
[temporary staging](/docs/hybrid-cache-handler/content-stores/overview/#temporary-staging).

## Compatibility validation

The dedicated compatibility suite runs the `net10.0` and `net11.0` baselines, explicitly forced
`netstandard2.0` library assets on a .NET 10 host on Windows/Linux, and `net472`
executables on Windows. It asserts `TargetFrameworkAttribute` on all six loaded
assemblies rather than assuming a modern test host selected older assets.
Tests use an in-process origin and no new live cloud credentials.

The default Microsoft HybridCache implementation and default serializers are
also exercised across independent DI containers sharing a
`MemoryDistributedCache` backend. These cases require actual L2 metadata/body
reads, including Vary, validators, header-value boundaries, Age, and
compressed/uncompressed content. They do not substitute a test HybridCache
or custom metadata serializer.

From the repository root:

```powershell
dotnet run hybrid-cache-handler/build.cs -- test-compatibility-modern  # net10.0 + net11.0
dotnet run hybrid-cache-handler/build.cs -- test-compatibility-standard
# Windows only
dotnet run hybrid-cache-handler/build.cs -- test-compatibility-framework
# All six packages: asset/dependency checks and package-only consumers
dotnet run hybrid-cache-handler/build.cs -- check-packages
```

Framework test executables target 4.7.2, but Windows runners generally have
an in-place .NET Framework 4.8 runtime. The suite reports the installed runtime;
this is not a claim that an actual 4.7.2 runtime was tested. Package checks build
all four consumer targets, run .NET 10 and .NET 11 consumers on Windows/Linux and Framework
consumers on Windows, and inspect selected compile/runtime package assets.
The .NET Standard consumer is build-only; the forced-asset test host provides
its executable behavioral coverage.

The [RFC conformance matrix](/docs/hybrid-cache-handler/conformance/) also
exercises all three implementations in default HybridCache and filesystem modes.

## Native AOT

When reflection-based JSON serialization is disabled, the handler uses a
source-generated serializer for its cache metadata. The
[Native AOT smoke tests](/docs/contributing/#native-aot-smoke-tests) read a
cached response from disk through a fresh service provider on .NET 10 and 11.
Publish can still report
[warnings from the upstream HybridCache fallback](https://github.com/dotnet/extensions/issues/5624).
The smoke tests do not validate the Azure, S3, or Google Cloud Storage providers.

## Package dependency floor

Development ContentStore prereleases can sort below the minimum version required
by the handler and adapters (`1.0.0`). In that case, the package checker repacks the identical
contract binaries at the floor in a disposable, private feed for consumer testing.
It does not rewrite original release artifacts or suppress downgrade errors.
Release ContentStore at the declared floor before releasing its consumers.
