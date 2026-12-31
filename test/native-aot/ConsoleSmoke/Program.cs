using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DamianH.Http.HttpSignatures;
using DamianH.Http.HttpSignatures.Algorithms;
using DamianH.Http.HttpSignatures.Keys;
using DamianH.Http.HybridCacheHandler;
using DamianH.Http.HybridCacheHandler.ContentStore.FileSystem;
using DamianH.Http.StructuredFieldValues;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

Check(!RuntimeFeature.IsDynamicCodeSupported, "Run the published Native AOT executable.");
Check(!JsonSerializer.IsReflectionEnabledByDefault, "Cache metadata must round-trip without reflection-based JSON.");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await CheckCachesAsync(timeout.Token);
CheckStructuredFields();
CheckSignature();
Console.WriteLine("Console Native AOT smoke checks passed.");

static async Task CheckCachesAsync(CancellationToken ct)
{
    var directory = Directory.CreateTempSubdirectory("http-libs-aot-");
    try
    {
        await using var services = BuildServices(directory);

        var bytes = "cache data"u8.ToArray();
        var distributedCache = services.GetRequiredService<IDistributedCache>();
        await distributedCache.SetAsync("smoke", bytes, new DistributedCacheEntryOptions(), ct);
        var cached = await distributedCache.GetAsync("smoke", ct);
        Check(cached is not null && cached.AsSpan().SequenceEqual(bytes), "FileDistributedCache did not round-trip the bytes.");

        IHttpCacheContentStore store = services.GetRequiredService<ILargeHttpCacheContentStore>();
        using var input = new MemoryStream(bytes);
        await store.WriteAsync("smoke", input, bytes.Length, tags: null, ct);
        using var stream = await store.OpenReadAsync("smoke", ct)
            ?? throw new InvalidOperationException("The filesystem content store lost the cached body.");
        using var result = new MemoryStream();
        await stream.CopyToAsync(result, ct);
        Check(result.ToArray().AsSpan().SequenceEqual(bytes), "The filesystem content store changed the cached body.");

        var origin = new SmokeOrigin();
        var handler = services.GetRequiredService<HttpHybridCacheHandler>();
        handler.InnerHandler = origin;
        using var client = new HttpClient(handler, disposeHandler: false);
        const string url = "https://smoke.invalid/cache";
        Check(await client.GetStringAsync(url, ct) == SmokeOrigin.Body, "The first HTTP cache request returned the wrong body.");
        Check(await client.GetStringAsync(url, ct) == SmokeOrigin.Body && origin.Calls == 1,
            "The second HTTP cache request did not reuse the cached body.");

        await using var coldServices = BuildServices(directory);
        var coldOrigin = new SmokeOrigin();
        var coldHandler = coldServices.GetRequiredService<HttpHybridCacheHandler>();
        coldHandler.InnerHandler = coldOrigin;
        using var coldClient = new HttpClient(coldHandler, disposeHandler: false);
        Check(await coldClient.GetStringAsync(url, ct) == SmokeOrigin.Body && coldOrigin.Calls == 0,
            "A fresh HTTP cache did not read the response from the distributed file cache.");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

static ServiceProvider BuildServices(DirectoryInfo directory) => new ServiceCollection()
    .AddLogging()
    .AddFileDistributedCache(options => options.CacheDirectory = Path.Combine(directory.FullName, "entries"))
    .AddHttpHybridCacheFileSystemContentStore(options => options.RootDirectory = Path.Combine(directory.FullName, "bodies"))
    .AddHttpHybridCacheHandler(_ => { })
    .BuildServiceProvider();

static void CheckStructuredFields()
{
    const string wireDictionary = "count=2, enabled";
    Check(StructuredFieldSerializer.SerializeDictionary(StructuredFieldParser.ParseDictionary(wireDictionary)) == wireDictionary,
        "The structured-field dictionary wire value did not round-trip.");

    var listMapper = StructuredFieldMapper<NumberList>.List(b => b.Elements(x => x.Values));
    var list = listMapper.Parse("2, 4");
    Check(list.Values.SequenceEqual([2, 4]) && listMapper.Serialize(list) == "2, 4",
        "The mapper did not round-trip a value-type list.");

    var itemMapper = StructuredFieldMapper<Label>.Item(b => b.Value(x => x.Name));
    var dictionaryMapper = StructuredFieldMapper<InnerLists>.Dictionary(b => b
        .InnerList("nums", x => x.Numbers)
        .InnerList("labels", x => x.Labels, itemMapper));
    const string wireLists = "nums=(2 4), labels=(\"one\" \"two\")";
    var mapped = dictionaryMapper.Parse(wireLists);
    Check(mapped.Numbers is [2, 4] && mapped.Labels is [{ Name: "one" }, { Name: "two" }] &&
          dictionaryMapper.Serialize(mapped) == wireLists, "The mapper did not round-trip dictionary inner lists.");
}

static void CheckSignature()
{
    var request = new SmokeRequest();
    var key = new HmacSharedKey("aot-smoke", "synthetic native smoke fixture key"u8.ToArray());
    var algorithm = new HmacSha256SignatureAlgorithm();
    var parameters = new SignatureParameters([ComponentIdentifier.Method, ComponentIdentifier.Authority])
    {
        KeyId = key.KeyId,
    };
    var signed = new HttpMessageSigner().Sign("smoke", request, parameters, key, algorithm);
    request.Headers.Add("Signature-Input", [signed.SignatureInputHeaderValue]);
    request.Headers.Add("Signature", [signed.SignatureHeaderValue]);

    var verified = new HttpMessageVerifier().Verify("smoke", request, key.AsVerificationKey(), algorithm);
    Check(verified.IsValid, $"HTTP message signature verification failed: {verified.ErrorMessage}");
}

static void Check(bool success, string message)
{
    if (!success)
        throw new InvalidOperationException(message);
}

sealed class SmokeOrigin : HttpMessageHandler
{
    internal const string Body = "origin response";
    internal int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(Body),
            Headers = { CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) } },
        });
    }
}

sealed class NumberList
{
    public IReadOnlyList<int> Values { get; set; } = [];
}

sealed class InnerLists
{
    public IReadOnlyList<int>? Numbers { get; set; }
    public IReadOnlyList<Label>? Labels { get; set; }
}

sealed class Label
{
    public string Name { get; set; } = "";
}

sealed class SmokeRequest : IHttpMessageContext
{
    internal Dictionary<string, string[]> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsRequest => true;
    public string Method => "GET";
    public string Scheme => "https";
    public string Authority => "smoke.invalid";
    public string Path => "/";
    public string? Query => null;
    public string TargetUri => "https://smoke.invalid/";
    public string RequestTarget => Path;
    public int? StatusCode => null;
    public IHttpMessageContext? AssociatedRequest => null;
    public IReadOnlyList<string> GetHeaderValues(string fieldName) => Headers.TryGetValue(fieldName, out var values) ? values : [];
    public IReadOnlyList<string> GetTrailerValues(string fieldName) => [];
}
