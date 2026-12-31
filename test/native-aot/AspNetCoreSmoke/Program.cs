using System.Net;
using System.Runtime.CompilerServices;
using DamianH.Http.ForwardedHeaders;
using DamianH.Http.ForwardProxy;

Check(!RuntimeFeature.IsDynamicCodeSupported, "Run the published Native AOT executable.");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = timeout.Token;

var originBuilder = CreateLoopbackBuilder();
originBuilder.Services.AddForwarded(options => options.Parameters = ForwardedParameters.Proto);
await using var origin = originBuilder.Build();
origin.UseForwarded();
origin.Run(context => context.Response.WriteAsync(context.Request.Scheme, context.RequestAborted));
await origin.StartAsync(ct);
var originAddress = new Uri(origin.Urls.Single());

using var directClient = new HttpClient(new SocketsHttpHandler { UseProxy = false });
using var forwarded = new HttpRequestMessage(HttpMethod.Get, originAddress);
forwarded.Headers.Add("Forwarded", "proto=https");
using var forwardedResponse = await directClient.SendAsync(forwarded, ct);
Check(forwardedResponse.StatusCode == HttpStatusCode.OK &&
      await forwardedResponse.Content.ReadAsStringAsync(ct) == "https",
    "ForwardedHeaders did not apply the forwarded scheme.");

var proxyBuilder = CreateLoopbackBuilder();
const string proxyName = "native-smoke";
proxyBuilder.Services.AddForwardProxy(options =>
{
    options.ProxyName = proxyName;
    options.AllowedHosts.Add(originAddress.Host);
    options.AllowedNetworks.Add(new IPNetwork(IPAddress.Loopback, 32));
    options.AllowedHttpPorts = new HashSet<int> { originAddress.Port };
});

await using var proxy = proxyBuilder.Build();
proxy.UseForwardProxy();
await proxy.StartAsync(ct);

using var proxyClient = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(proxy.Urls.Single()) });
using var proxyResponse = await proxyClient.GetAsync(originAddress, ct);
Check(proxyResponse.StatusCode == HttpStatusCode.OK &&
      await proxyResponse.Content.ReadAsStringAsync(ct) == "http" &&
      proxyResponse.Headers.Via.Any(entry => entry.ReceivedBy == proxyName),
    $"ForwardProxy did not forward the request to the loopback origin (status {(int)proxyResponse.StatusCode}).");

Console.WriteLine("ASP.NET Core Native AOT smoke checks passed.");

static WebApplicationBuilder CreateLoopbackBuilder()
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    return builder;
}

static void Check(bool success, string message)
{
    if (!success)
        throw new InvalidOperationException(message);
}
