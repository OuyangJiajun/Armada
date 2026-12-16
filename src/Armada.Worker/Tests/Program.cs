using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Armada.Core.Harbor;
using Armada.Core.Services;
using Armada.Harbor;
using Armada.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SyslogLogging;

// Isolated smoke test. No real settings, ports, certificates, logins or model calls.
DirectoryInfo home = Directory.CreateTempSubdirectory("armada-test-lan-");
Environment.SetEnvironmentVariable("ARMADA_HARBOR_HOME", home.FullName);
using CancellationTokenSource guard = new(TimeSpan.FromSeconds(45));
CancellationToken token = guard.Token;

static X509Certificate2 NewCertificate(bool expired = false, bool mismatch = false)
{
    using RSA key = RSA.Create(2048);
    CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    SubjectAlternativeNameBuilder names = new();
    names.AddIpAddress(mismatch ? IPAddress.Parse("127.0.0.2") : IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1));
    return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
}

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

using X509Certificate2 valid = NewCertificate();
using X509Certificate2 expired = NewCertificate(expired: true);
using X509Certificate2 mismatch = NewCertificate(mismatch: true);
X509Certificate2 served = valid;
string device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
string id = "hbr_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(device)))[..20];
string machine = "Workstation 维修";
int attempts = 0;
int calls = 0;
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, options =>
    options.UseHttps(https => https.ServerCertificateSelector = (_, _) => served)));
await using WebApplication server = builder.Build();
server.UseWebSockets();
server.Run(async context =>
{
    IHeaderDictionary headers = context.Request.Headers;
    if (context.Request.Path == "/v1.0/harbor/connect")
    {
        Check(headers["x-access-key"] == device && headers["x-armada-harbor-id"] == id &&
            headers["x-armada-name"] == Uri.EscapeDataString(machine), "Incorrect upgrade headers");
        int number = Interlocked.Increment(ref attempts);
        if (number < 3)
        {
            context.Response.StatusCode = number == 1 ? 403 : 401;
            return;
        }
        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        byte[] buffer = new byte[65536];
        WebSocketReceiveResult read = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
        Check(HarborProtocol.Deserialize(Encoding.UTF8.GetString(buffer, 0, read.Count)) is HarborHandshake handshake &&
            handshake.HarborId == id && handshake.Name == machine, "Upgrade identity did not match the Harbor handshake");
        byte[] ack = Encoding.UTF8.GetBytes(HarborProtocol.Serialize(new HarborHandshakeAck
            { Accepted = true, McpBaseUrl = "http://127.0.0.1:9/mcp" }));
        await ws.SendAsync(ack, WebSocketMessageType.Text, true, token);
        try { while (ws.State == WebSocketState.Open) await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token); }
        catch (WebSocketException) { }
        return;
    }
    Interlocked.Increment(ref calls);
    Check(context.Request.Path == "/mcp" && headers["X-Armada-Device"] == device, "Bad MCP path or device header");
    Check(!headers.ContainsKey("Cookie") && !headers.ContainsKey("x-access-key"), "Unexpected forwarded header");
    if (headers["X-Token"] == "redirect")
    {
        context.Response.Redirect("/forbidden");
        return;
    }
    Check(headers["X-Token"] == "test-token" || headers.Authorization == "Bearer test-token" || headers["X-Api-Key"] == "test-token", "Lost auth header");
    if (context.Request.Method == "POST")
    {
        using StreamReader body = new(context.Request.Body);
        Check(await body.ReadToEndAsync(token) == "模型", "Wrong body");
        Check(headers["Mcp-Protocol-Version"] == "2025-03-26", "Lost MCP version");
    }
    context.Response.Headers["X-Armada-Device"] = device;
    context.Response.Headers["Mcp-Session-Id"] = "abc";
    await context.Response.WriteAsync("ok", token);
});
await server.StartAsync(token);
string url = server.Urls.Single();
HarborAppSettings settings = new()
{
    Name = machine, HarborId = id, AccessKey = device,
    ServerLinkUrl = url.Replace("https://", "wss://") + "/v1.0/harbor/connect"
};
string file = Path.Combine(home.FullName, "lan.json");
void WritePin(string fingerprint) =>
    File.WriteAllText(file, JsonSerializer.Serialize(new { BaseUrl = url, CertificateSha256 = fingerprint }));
Check(await LanGateway.StartIfConfiguredAsync(settings, token) == null, "Legacy mode should not use the gateway");
using HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
async Task<HttpResponseMessage> Call(string mcp, string? header, string value, HttpMethod? method = null)
{
    using HttpRequestMessage request = new(method ?? HttpMethod.Post, mcp);
    if (header != null) request.Headers.Add(header, value);
    request.Headers.Add("X-Armada-Device", "spoof");
    request.Headers.Add("X-Access-Key", "spoof");
    request.Headers.Add("Cookie", "spoof");
    request.Headers.Add("Mcp-Protocol-Version", "2025-03-26");
    if (request.Method == HttpMethod.Post) request.Content = new StringContent("模型", Encoding.UTF8, "application/json");
    return await client.SendAsync(request, token);
}
foreach (X509Certificate2 cert in new[] { expired, mismatch, valid })
{
    served = cert;
    WritePin(cert == valid ? new string('0',64) : cert.GetCertHashString(HashAlgorithmName.SHA256));
    await using LanGateway bad = (await LanGateway.StartIfConfiguredAsync(settings, token))!;
    using HttpResponseMessage response = await Call(bad.LocalMcpUrl, "X-Token", "test-token");
    Check((int)response.StatusCode == 502 && calls == 0, "Bad MCP certificate accepted");
    using WebSocketHarborTransport transport = new(new Uri(settings.ServerLinkUrl)) { UpgradeInvoker = bad.Invoker };
    try { await transport.ConnectAsync(token); throw new Exception("Bad WSS certificate accepted"); }
    catch (WebSocketException) { Check(attempts == 0, "Bad WSS certificate reached HTTP"); }
}
Console.WriteLine("Legacy mode and WSS/HTTPS rejection of expired, mismatched and wrong-pin certificates OK");
WritePin(valid.GetCertHashString(HashAlgorithmName.SHA256));
string local;
await using (LanGateway gateway = (await LanGateway.StartIfConfiguredAsync(settings, token))!)
{
    local = gateway.LocalMcpUrl;
    using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    TaskCompletionSource<string> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    HarborLinkHost host = new(settings, new LoggingModule()) { GatewayInvoker = gateway.Invoker, LocalMcpUrl = local };
    host.OnMcp = address => { if (address != null) accepted.TrySetResult(address); };
    Task running = host.RunAsync(stop.Token);
    Check(await accepted.Task.WaitAsync(token) == local && attempts == 3, "Worker failed to reconnect after 403 / 401");
    Console.WriteLine("Authenticated upgrade headers, handshake, 403/401 retries and loopback override OK");
    Check((int)(await Call(local, null, "")).StatusCode == 401 && calls == 0, "No-auth accepted");
    Check((int)(await Call(local + "/forbidden", "X-Token", "test-token")).StatusCode == 404 && calls == 0, "Invalid path accepted");
    foreach (string header in new[] { "Authorization", "X-Token", "X-Api-Key" })
    {
        using HttpResponseMessage response = await Call(local, header, header == "Authorization" ? "Bearer test-token" : "test-token");
        Check(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync(token)) == "ok" &&
            response.Headers.GetValues("Mcp-Session-Id").Single() == "abc" && !response.Headers.Contains("X-Armada-Device"), "MCP relay mismatch");
    }
    Check((await Call(local, "X-Token", "test-token", HttpMethod.Get)).IsSuccessStatusCode, "GET failed");
    Check((await Call(local, "X-Token", "test-token", HttpMethod.Delete)).IsSuccessStatusCode, "DELETE failed");
    Check((int)(await Call(local, "X-Token", "redirect")).StatusCode == 502 && calls == 6, "Redirect followed");
    Console.WriteLine("MCP auth forwarding, session, body, method, device-header isolation and redirect checks OK");
    stop.Cancel();
    await running.WaitAsync(token);
}
try { await Call(local, "X-Token", "test-token"); throw new Exception("Listener still active"); }
catch (HttpRequestException) { Console.WriteLine("Loopback relay shutdown OK"); }
await server.StopAsync(token);
await Armada.Worker.Tests.CheckoutTests.RunAsync(home.FullName);
